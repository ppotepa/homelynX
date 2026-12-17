using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace TorrentBot.Plugins.Downloads.Downloaders;

/// <summary>
/// Speech-to-text fallback: when a subtitle request finds no captions (Twitch
/// VODs never have any), the audio is transcribed with Whisper into an SRT on
/// the source timeline, so the existing clip alignment, burning and delivery
/// steps work unchanged.
/// </summary>
public sealed partial class MediaDownloader
{
    private const int TranscriberNoSpeechExitCode = 3;
    private const int TranscriberLanguageMismatchExitCode = 4;
    private static readonly Regex TwitchVodPath = new(@"^/(?:videos/\d+|[^/]+/v(?:ideo)?/\d+)/?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly TranscriptionSettings _transcription;
    // Whisper already uses every core, so parallel transcriptions only thrash.
    private readonly SemaphoreSlim _transcriptionGate;

    private async Task TranscribeMissingSubtitlesAsync(MediaEntry entry, MediaProbe probe, CancellationTokenSource downloadTimeout)
    {
        if (!_transcription.IsAvailable)
        {
            Log(entry, "no captions found and transcription is unavailable");
            return;
        }

        // Transcribing hours of audio outlasts the download limit, so it runs
        // under its own limit and the download limit restarts afterwards.
        downloadTimeout.CancelAfter(Timeout.InfiniteTimeSpan);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(entry.Cancellation.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(_transcription.TimeoutSeconds));
        var gateAcquired = false;
        try
        {
            Update(entry.Id, e => e with { Status = "waiting-transcriber" });
            await _transcriptionGate.WaitAsync(timeout.Token).ConfigureAwait(false);
            gateAcquired = true;

            var workDirectory = Path.Combine(entry.TempDirectory!, "transcription");
            Directory.CreateDirectory(workDirectory);
            var (audioPath, offsetSeconds) = await GetTranscriptionAudioAsync(entry, probe, workDirectory, timeout.Token).ConfigureAwait(false);
            await RunTranscriberAsync(entry, probe, audioPath, offsetSeconds, workDirectory, timeout.Token).ConfigureAwait(false);
            TryDelete(workDirectory);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !entry.Cancellation.IsCancellationRequested)
        {
            throw new TimeoutException($"Transkrypcja przekroczyła limit {_transcription.TimeoutSeconds} s.");
        }
        finally
        {
            if (gateAcquired)
            {
                _transcriptionGate.Release();
            }
        }

        entry.Cancellation.Token.ThrowIfCancellationRequested();
        downloadTimeout.CancelAfter(TimeSpan.FromSeconds(_timeoutSeconds));
    }

    /// <summary>
    /// Returns an audio file and the source time at which it starts. A media
    /// file yt-dlp already downloaded is reused; otherwise only the audio, and
    /// only the requested clip of it, is fetched.
    /// </summary>
    private async Task<(string Path, double OffsetSeconds)> GetTranscriptionAudioAsync(
        MediaEntry entry, MediaProbe probe, string workDirectory, CancellationToken ct)
    {
        var (clipStart, clipEnd) = ClipRange(entry.Clip);
        if (!entry.Format.Equals("subtitles", StringComparison.OrdinalIgnoreCase))
        {
            var downloaded = FindCompletedFile(entry.TempDirectory!, probe.Id, entry.Format);
            if (downloaded is not null)
            {
                return (downloaded, clipStart?.TotalSeconds ?? 0);
            }
        }

        Update(entry.Id, e => e with { Status = "downloading-audio", Progress = 0 });
        var source = await ResolveAudioSourceAsync(entry, ct).ConfigureAwait(false);
        if (source.Protocol.StartsWith("m3u8", StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(source.Url, UriKind.Absolute, out var playlistUri))
        {
            var downloader = new HlsAudioDownloader(_transcription.HlsConcurrency);
            var playlist = await downloader.ReadPlaylistAsync(playlistUri, ct).ConfigureAwait(false);
            if (playlist.UnsupportedReason is null)
            {
                var stopwatch = Stopwatch.StartNew();
                var result = await downloader.DownloadAsync(
                    playlist,
                    clipStart,
                    clipEnd,
                    workDirectory,
                    fraction => Update(entry.Id, e => e with { Progress = Math.Round(fraction * 0.2, 3) }),
                    ct).ConfigureAwait(false);
                Log(entry, $"hls audio segments={result.SegmentCount} start={result.StartSeconds:0.###}s took={stopwatch.Elapsed.TotalSeconds:0.#}s");
                return (result.Path, result.StartSeconds);
            }

            Log(entry, $"hls fallback to yt-dlp: {playlist.UnsupportedReason}");
        }

        if (entry.RecordingInProgress)
        {
            throw new InvalidOperationException("Trwającej transmisji nie da się odczytać jako playlisty HLS; spróbuj ponownie po jej zakończeniu.");
        }

        return (await DownloadAudioWithYtDlpAsync(entry, workDirectory, ct).ConfigureAwait(false), clipStart?.TotalSeconds ?? 0);
    }

    private async Task<(string Protocol, string Url)> ResolveAudioSourceAsync(MediaEntry entry, CancellationToken ct)
    {
        var arguments = new List<string> { "--no-playlist", "--no-warnings" };
        AddProviderArguments(arguments, entry.Url);
        AddCookieArguments(arguments, entry.Url);
        arguments.AddRange(["-f", "ba/b", "--print", "%(protocol)s %(url)s", entry.Url]);
        using var process = StartProcess(_ytDlpPath, arguments, entry.TempDirectory!);
        using var cancellation = ct.Register(() => TryKill(process));
        var outputTask = process.StandardOutput.ReadToEndAsync(ct);
        var errorTask = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        var output = await outputTask.ConfigureAwait(false);
        var error = await errorTask.ConfigureAwait(false);
        var line = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        var separator = line?.IndexOf(' ') ?? -1;
        if (process.ExitCode != 0 || line is null || separator <= 0)
        {
            Log(entry, $"audio source not resolved exit={process.ExitCode}: {Tail(error)}");
            return (string.Empty, string.Empty);
        }

        return (line[..separator], line[(separator + 1)..]);
    }

    private async Task<string> DownloadAudioWithYtDlpAsync(MediaEntry entry, string workDirectory, CancellationToken ct)
    {
        var arguments = new List<string> { "--no-playlist", "--newline", "--ffmpeg-location", _ffmpegPath };
        AddProviderArguments(arguments, entry.Url);
        AddCookieArguments(arguments, entry.Url);
        if (entry.Clip is not null)
        {
            arguments.AddRange(["--download-sections", $"*{entry.Clip.Start}-{entry.Clip.End}"]);
        }
        arguments.AddRange(["-f", "ba/b", "-o", Path.Combine(workDirectory, "audio.%(ext)s"), entry.Url]);

        var process = StartProcess(_ytDlpPath, arguments, workDirectory);
        entry.Process = process;
        var output = await ReadProcessAsync(process, entry, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"Nie udało się pobrać dźwięku do transkrypcji: {Tail(output.Error)}");
        }

        return Directory.EnumerateFiles(workDirectory, "audio.*")
            .Where(path => !path.EndsWith(".part", StringComparison.OrdinalIgnoreCase)
                && !path.EndsWith(".ytdl", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault()
            ?? throw new InvalidOperationException("yt-dlp nie utworzył pliku dźwięku do transkrypcji.");
    }

    private async Task RunTranscriberAsync(
        MediaEntry entry, MediaProbe probe, string audioPath, double offsetSeconds, string workDirectory, CancellationToken ct)
    {
        var subtitles = entry.Subtitles!;
        var output = Path.Combine(workDirectory, "transcript.srt");
        var arguments = new List<string>
        {
            "--input", audioPath,
            "--output", output,
            "--offset", offsetSeconds.ToString("0.###", CultureInfo.InvariantCulture),
            "--languages", subtitles.Languages,
            "--model", subtitles.Best ? _transcription.BestModel : _transcription.Model,
            "--fast-model", _transcription.FastModel,
            "--english-model", subtitles.Best ? string.Empty : _transcription.EnglishModel,
            "--ffmpeg", _ffmpegPath
        };
        if (!string.IsNullOrWhiteSpace(_transcription.ModelDirectory))
        {
            arguments.AddRange(["--model-dir", _transcription.ModelDirectory]);
        }
        if (_transcription.Threads > 0)
        {
            arguments.AddRange(["--threads", _transcription.Threads.ToString(CultureInfo.InvariantCulture)]);
        }
        if (subtitles.Fast)
        {
            arguments.Add("--fast");
        }
        if (!_transcription.StylePrompt)
        {
            arguments.Add("--no-style-prompt");
        }

        Update(entry.Id, e => e with { Status = "transcribing", Progress = 0.2 });
        Log(entry, $"transcribing offset={offsetSeconds:0.###}s languages={subtitles.Languages} fast={subtitles.Fast} best={subtitles.Best}");
        var stopwatch = Stopwatch.StartNew();
        var process = StartProcess(_transcription.Path, arguments, workDirectory);
        entry.Process = process;
        using var cancellation = ct.Register(() => TryKill(process));
        string? language = null;
        var stdoutTask = Task.Run(async () =>
        {
            while (await process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length >= 2 && fields[0] == "progress"
                    && double.TryParse(fields[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var fraction))
                {
                    Update(entry.Id, e => e with { Progress = Math.Round(0.2 + Math.Clamp(fraction, 0, 1) * 0.75, 3) });
                }
                else if (fields.Length >= 2 && fields[0] == "language")
                {
                    language = fields[1];
                    Log(entry, $"transcriber {line}");
                }
                else if (fields.Length >= 1 && fields[0] is "speech" or "done" or "timing")
                {
                    Log(entry, $"transcriber {line}");
                }
            }
        }, CancellationToken.None);
        var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            TryKill(process);
        }
        await stdoutTask.ConfigureAwait(false);
        var error = await stderrTask.ConfigureAwait(false);
        var exitCode = process.ExitCode;
        entry.Process = null;
        process.Dispose();

        var scope = entry.Clip is null ? "materiale" : "wybranym fragmencie";
        switch (exitCode)
        {
            case 0 when File.Exists(output) && language is not null:
                break;
            case TranscriberNoSpeechExitCode:
                throw new InvalidOperationException($"W {scope} nie wykryto mowy, więc nie ma z czego zrobić napisów.");
            case TranscriberLanguageMismatchExitCode:
                throw new InvalidOperationException($"Mowa w {scope} jest w języku '{language}', a zażądano napisów: {subtitles.Languages}. Podaj srt {language} albo srt all.");
            default:
                throw new InvalidOperationException($"Transkrypcja nie powiodła się: {Tail(StripPythonWarnings(error))}");
        }

        var destination = Path.Combine(entry.TempDirectory!, $"{probe.Id}.{language}.srt");
        File.Move(output, destination, overwrite: true);
        Log(entry, $"transcribed language={language} took={stopwatch.Elapsed.TotalSeconds:0.#}s");
    }

    private static bool HasSubtitleFiles(string directory) =>
        Directory.EnumerateFiles(directory, "*.srt", SearchOption.TopDirectoryOnly).Any();

    internal static bool IsTwitchVodUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Host.Equals("twitch.tv", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".twitch.tv", StringComparison.OrdinalIgnoreCase))
        && TwitchVodPath.IsMatch(uri.AbsolutePath);

    private static (TimeSpan? Start, TimeSpan? End) ClipRange(MediaClip? clip)
    {
        if (clip is null || !TryParseTimestamp(clip.Start, out var start) || !TryParseTimestamp(clip.End, out var end))
        {
            return (null, null);
        }
        return (start, end);
    }

    private static TimeSpan ClipLength(MediaClip clip)
    {
        var (start, end) = ClipRange(clip);
        return start is null || end is null ? TimeSpan.Zero : end.Value - start.Value;
    }

    private static string FormatHours(int seconds) =>
        seconds % 3600 == 0
            ? $"{seconds / 3600} h"
            : TimeSpan.FromSeconds(seconds).ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture);

    private static string StripPythonWarnings(string error) =>
        string.Join('\n', error.Split('\n').Where(line =>
            !line.Contains("HF_TOKEN", StringComparison.Ordinal)
            && !line.Contains("Warning:", StringComparison.Ordinal)));

    private sealed record TranscriptionSettings(
        string Path,
        bool Enabled,
        int TimeoutSeconds,
        string Model,
        string FastModel,
        string EnglishModel,
        string BestModel,
        string? ModelDirectory,
        int Threads,
        bool StylePrompt,
        int HlsConcurrency,
        int MaxConcurrency)
    {
        public bool IsAvailable => Enabled && File.Exists(Path);

        public static TranscriptionSettings FromEnvironment(string? path, bool? enabled, int? timeoutSeconds) => new(
            path ?? Environment.GetEnvironmentVariable("MEDIA_TRANSCRIBER_PATH") ?? "/usr/local/bin/homelynx-transcribe",
            ReadBooleanSetting(enabled, "MEDIA_TRANSCRIBE_ENABLED", true),
            ReadPositiveSetting(timeoutSeconds, "MEDIA_TRANSCRIBE_TIMEOUT_SECONDS", 7_200),
            Text("MEDIA_TRANSCRIBE_MODEL") ?? "small",
            Text("MEDIA_TRANSCRIBE_FAST_MODEL") ?? "base.en",
            // Empty keeps MEDIA_TRANSCRIBE_MODEL for English as well.
            Environment.GetEnvironmentVariable("MEDIA_TRANSCRIBE_ENGLISH_MODEL")?.Trim() ?? "base.en",
            Text("MEDIA_TRANSCRIBE_BEST_MODEL") ?? "large-v3-turbo",
            Text("MEDIA_TRANSCRIBE_MODEL_DIR"),
            int.TryParse(Environment.GetEnvironmentVariable("MEDIA_TRANSCRIBE_THREADS"), out var threads) && threads > 0 ? threads : 0,
            ReadBooleanSetting(null, "MEDIA_TRANSCRIBE_STYLE_PROMPT", true),
            ReadPositiveSetting(null, "MEDIA_HLS_CONCURRENCY", 16),
            ReadPositiveSetting(null, "MEDIA_TRANSCRIBE_MAX_CONCURRENCY", 1));

        private static string? Text(string variable) =>
            Environment.GetEnvironmentVariable(variable) is { Length: > 0 } value ? value.Trim() : null;
    }
}
