using System.Globalization;
using System.Net;

namespace TorrentBot.Plugins.Downloads.Downloaders;

/// <summary>One media segment of an HLS playlist, placed on the source timeline.</summary>
internal sealed record HlsSegment(Uri Uri, double StartSeconds, double DurationSeconds)
{
    public double EndSeconds => StartSeconds + DurationSeconds;
}

/// <summary>
/// A parsed HLS media playlist. <see cref="UnsupportedReason"/> is set for
/// features the plain segment concatenation cannot reproduce (encryption,
/// byte ranges, master playlists); callers then fall back to yt-dlp.
/// </summary>
internal sealed record HlsMediaPlaylist(
    IReadOnlyList<HlsSegment> Segments,
    Uri? InitializationSegment,
    bool HasEndList,
    string? UnsupportedReason)
{
    public static HlsMediaPlaylist Parse(string text, Uri playlistUri)
    {
        var segments = new List<HlsSegment>();
        Uri? initialization = null;
        var hasEndList = false;
        double? pendingDuration = null;
        var position = 0d;
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith("#EXT-X-STREAM-INF", StringComparison.Ordinal))
            {
                return Unsupported("master playlist");
            }
            if (line.StartsWith("#EXT-X-BYTERANGE", StringComparison.Ordinal))
            {
                return Unsupported("byte-range segments");
            }
            if (line.StartsWith("#EXT-X-KEY:", StringComparison.Ordinal)
                && !line.Contains("METHOD=NONE", StringComparison.Ordinal))
            {
                return Unsupported("encrypted segments");
            }
            if (line.StartsWith("#EXT-X-MAP:", StringComparison.Ordinal))
            {
                if (line.Contains("BYTERANGE=", StringComparison.Ordinal))
                {
                    return Unsupported("byte-range initialization segment");
                }
                var uri = Attribute(line, "URI");
                if (uri is null || initialization is not null)
                {
                    return Unsupported("multiple initialization segments");
                }
                initialization = new Uri(playlistUri, uri);
                continue;
            }
            if (line.StartsWith("#EXTINF:", StringComparison.Ordinal))
            {
                var value = line["#EXTINF:".Length..].Split(',')[0];
                if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var duration) || duration < 0)
                {
                    return Unsupported("invalid segment duration");
                }
                pendingDuration = duration;
                continue;
            }
            if (line.StartsWith("#EXT-X-ENDLIST", StringComparison.Ordinal))
            {
                hasEndList = true;
                continue;
            }
            if (line.StartsWith('#'))
            {
                continue;
            }
            if (pendingDuration is null)
            {
                return Unsupported("segment without #EXTINF");
            }

            segments.Add(new HlsSegment(new Uri(playlistUri, line), position, pendingDuration.Value));
            position += pendingDuration.Value;
            pendingDuration = null;
        }

        return segments.Count == 0
            ? Unsupported("no segments")
            : new HlsMediaPlaylist(segments, initialization, hasEndList, null);

        HlsMediaPlaylist Unsupported(string reason) => new([], null, false, reason);
    }

    /// <summary>Segments that overlap [start, end); the whole playlist when no range is given.</summary>
    public IReadOnlyList<HlsSegment> Select(TimeSpan? start, TimeSpan? end)
    {
        var from = start?.TotalSeconds ?? 0;
        var to = end?.TotalSeconds ?? double.PositiveInfinity;
        return Segments.Where(segment => segment.EndSeconds > from && segment.StartSeconds < to).ToList();
    }

    private static string? Attribute(string line, string name)
    {
        var marker = name + "=\"";
        var start = line.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0)
        {
            return null;
        }
        start += marker.Length;
        var end = line.IndexOf('"', start);
        return end < 0 ? null : line[start..end];
    }
}

internal sealed record HlsDownloadResult(string Path, double StartSeconds, int SegmentCount);

/// <summary>
/// Downloads the segments of an audio HLS playlist in parallel and joins them
/// into one file. FFmpeg and yt-dlp read HLS segment by segment, which took
/// ~10 minutes for a 4-hour Twitch VOD; 16 parallel requests took ~30 seconds.
/// Reading a snapshot of the playlist also works for a VOD whose broadcast is
/// still running, where yt-dlp would record from the live edge instead.
/// </summary>
internal sealed class HlsAudioDownloader
{
    private const int MaxSegments = 50_000;
    private static readonly HttpClient SharedClient = CreateClient();
    private readonly HttpClient _client;
    private readonly int _concurrency;

    public HlsAudioDownloader(int concurrency, HttpClient? client = null)
    {
        _concurrency = Math.Clamp(concurrency, 1, 64);
        _client = client ?? SharedClient;
    }

    public async Task<HlsMediaPlaylist> ReadPlaylistAsync(Uri playlistUri, CancellationToken ct)
    {
        EnsurePublic(playlistUri);
        var text = await _client.GetStringAsync(playlistUri, ct).ConfigureAwait(false);
        return HlsMediaPlaylist.Parse(text, playlistUri);
    }

    /// <summary>
    /// Downloads the segments that overlap the requested range. The result's
    /// StartSeconds is where the joined file begins on the source timeline.
    /// </summary>
    public async Task<HlsDownloadResult> DownloadAsync(
        HlsMediaPlaylist playlist,
        TimeSpan? start,
        TimeSpan? end,
        string workDirectory,
        Action<double>? progress,
        CancellationToken ct)
    {
        if (playlist.UnsupportedReason is not null)
        {
            throw new NotSupportedException($"HLS: {playlist.UnsupportedReason}.");
        }

        var segments = playlist.Select(start, end);
        if (segments.Count == 0)
        {
            throw new InvalidOperationException("Wybrany zakres nie obejmuje żadnego segmentu nagrania.");
        }
        if (segments.Count > MaxSegments)
        {
            throw new InvalidOperationException($"Playlista ma zbyt wiele segmentów ({segments.Count}).");
        }
        foreach (var segment in segments)
        {
            EnsurePublic(segment.Uri);
        }
        if (playlist.InitializationSegment is not null)
        {
            EnsurePublic(playlist.InitializationSegment);
        }

        Directory.CreateDirectory(workDirectory);
        var parts = Path.Combine(workDirectory, "segments");
        Directory.CreateDirectory(parts);
        var completed = 0;
        await Parallel.ForEachAsync(
            Enumerable.Range(0, segments.Count),
            new ParallelOptions { MaxDegreeOfParallelism = _concurrency, CancellationToken = ct },
            async (index, token) =>
            {
                await DownloadToFileAsync(segments[index].Uri, PartPath(parts, index), token).ConfigureAwait(false);
                progress?.Invoke((double)Interlocked.Increment(ref completed) / segments.Count);
            }).ConfigureAwait(false);

        var extension = playlist.InitializationSegment is null ? ".ts" : ".mp4";
        var output = Path.Combine(workDirectory, "audio" + extension);
        await using (var joined = File.Create(output))
        {
            if (playlist.InitializationSegment is not null)
            {
                var initialization = Path.Combine(parts, "init");
                await DownloadToFileAsync(playlist.InitializationSegment, initialization, ct).ConfigureAwait(false);
                await AppendAsync(joined, initialization, ct).ConfigureAwait(false);
            }
            for (var index = 0; index < segments.Count; index++)
            {
                await AppendAsync(joined, PartPath(parts, index), ct).ConfigureAwait(false);
            }
        }
        Directory.Delete(parts, recursive: true);
        return new HlsDownloadResult(output, segments[0].StartSeconds, segments.Count);
    }

    private async Task DownloadToFileAsync(Uri uri, string path, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var response = await _client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var target = File.Create(path);
                await source.CopyToAsync(target, ct).ConfigureAwait(false);
                return;
            }
            catch (Exception exception) when (attempt < 4 && !ct.IsCancellationRequested
                && exception is HttpRequestException or IOException or TaskCanceledException)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500 * attempt), ct).ConfigureAwait(false);
            }
        }
    }

    private static async Task AppendAsync(Stream target, string path, CancellationToken ct)
    {
        await using var source = File.OpenRead(path);
        await source.CopyToAsync(target, ct).ConfigureAwait(false);
    }

    private static string PartPath(string directory, int index) =>
        Path.Combine(directory, index.ToString("D6", CultureInfo.InvariantCulture));

    private static void EnsurePublic(Uri uri)
    {
        if (!MediaUrlPolicy.IsPublicHttpUrl(uri.ToString()))
        {
            throw new InvalidOperationException("Playlista HLS wskazuje na niepubliczny adres.");
        }
    }

    private static HttpClient CreateClient()
    {
        // Redirects stay off: a public playlist must not bounce segment
        // requests to a private address that EnsurePublic never saw.
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            MaxConnectionsPerServer = 64
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (X11; Linux x86_64)");
        return client;
    }
}
