using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace TorrentBot.Plugins.Downloads.Downloaders;

/// <summary>
/// Downloads public media URLs through the yt-dlp and FFmpeg command line tools.
/// The process is intentionally isolated behind IDownloader so torrent jobs keep
/// using the existing qBittorrent integration.
/// </summary>
public sealed partial class MediaDownloader : IDownloader, IDisposable
{
    private readonly ConcurrentDictionary<string, MediaEntry> _downloads = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _userGates = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _downloadGate;
    private readonly string _ytDlpPath;
    private readonly string _ffmpegPath;
    private readonly string _outputRoot;
    private readonly string _tempRoot;
    private readonly string _cookiesDirectory;
    private readonly string? _configuredCookiesFile;
    private readonly int _maxDurationSeconds;
    private readonly int _maxConcurrency;
    private readonly int _maxPerUser;
    private readonly int _timeoutSeconds;
    private readonly bool _enabled;

    public MediaDownloader(
        string? ytDlpPath = null,
        string? ffmpegPath = null,
        string? outputRoot = null,
        string? tempRoot = null,
        int? maxDurationSeconds = null,
        int? maxConcurrency = null,
        int? maxPerUser = null,
        int? timeoutSeconds = null,
        bool? enabled = null,
        string? transcriberPath = null,
        bool? transcriptionEnabled = null,
        int? transcriptionTimeoutSeconds = null,
        string? summarizerPath = null)
    {
        _ytDlpPath = ytDlpPath ?? Environment.GetEnvironmentVariable("YTDLP_PATH") ?? "yt-dlp";
        _ffmpegPath = ffmpegPath ?? Environment.GetEnvironmentVariable("FFMPEG_PATH") ?? "ffmpeg";
        _outputRoot = outputRoot ?? Environment.GetEnvironmentVariable("MEDIA_LIBRARY_PATH") ?? "/media";
        _tempRoot = tempRoot ?? Environment.GetEnvironmentVariable("MEDIA_DOWNLOAD_TEMP_DIR") ?? "/downloads/incomplete/media";
        _cookiesDirectory = Environment.GetEnvironmentVariable("YTDLP_COOKIES_DIR")
            ?? Path.Combine(AppContext.BaseDirectory, "cookies");
        _configuredCookiesFile = Environment.GetEnvironmentVariable("YTDLP_COOKIES_FILE");
        if (maxDurationSeconds.HasValue)
        {
            _maxDurationSeconds = maxDurationSeconds.Value;
        }
        else if (int.TryParse(Environment.GetEnvironmentVariable("MEDIA_DOWNLOAD_MAX_DURATION_SECONDS"), out var configured))
        {
            _maxDurationSeconds = configured;
        }
        else
        {
            _maxDurationSeconds = 14_400;
        }

        _maxConcurrency = ReadPositiveSetting(maxConcurrency, "MEDIA_DOWNLOAD_MAX_CONCURRENCY", 4);
        _maxPerUser = ReadPositiveSetting(maxPerUser, "MEDIA_DOWNLOAD_MAX_PER_USER", 2);
        _timeoutSeconds = ReadPositiveSetting(timeoutSeconds, "MEDIA_DOWNLOAD_TIMEOUT_SECONDS", 1_200);
        _enabled = ReadBooleanSetting(enabled, "MEDIA_DOWNLOAD_ENABLED", true);
        _downloadGate = new SemaphoreSlim(_maxConcurrency, _maxConcurrency);
        _transcription = TranscriptionSettings.FromEnvironment(transcriberPath, transcriptionEnabled, transcriptionTimeoutSeconds);
        _transcriptionGate = new SemaphoreSlim(_transcription.MaxConcurrency, _transcription.MaxConcurrency);
        _summary = SummarySettings.FromEnvironment(summarizerPath);
    }

    public string Type => "media";
    public string DisplayName => "Media URL (yt-dlp + FFmpeg)";

    public Task<DownloadSearchResults> SearchAsync(DownloadSearchRequest request, CancellationToken ct = default) =>
        Task.FromResult(new DownloadSearchResults([]));

    public async Task<DownloadTicket> StartAsync(DownloadStartRequest request, CancellationToken ct = default)
    {
        if (!_enabled)
        {
            throw new InvalidOperationException("Pobieranie mediów jest wyłączone konfiguracją MEDIA_DOWNLOAD_ENABLED=false.");
        }

        var url = ValidateUrl(request.Url);
        var format = ParseFormat(request.MediaFormat);
        var quality = ParseQuality(format, request.MediaQuality);
        var subtitles = ParseSubtitles(request.MediaSubtitles);
        var storyboard = format == "storyboard" ? ParseStoryboardOptions(request) : null;
        var cookieFile = ResolveCookiesFile(url);
        LogProbe(url, $"starting cookies={(cookieFile is null ? "none" : CookieStem(url))}");
        MediaProbe probe;
        try
        {
            probe = await ProbeAsync(url, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            var hint = IsFacebookUrl(url) && cookieFile is null
                ? " Facebook/Instagram zwykle wymagają cookies z zalogowanej sesji; dodaj cookies/facebook.txt w katalogu projektu."
                : string.Empty;
            LogProbe(url, $"failed: {exception.Message}{hint}");
            throw;
        }
        var clip = ParseClip(request.MediaClipStart, request.MediaClipEnd, probe.DurationSeconds);

        // yt-dlp reports a Twitch VOD whose broadcast is still running as live.
        // Its recorded part can still be transcribed from a playlist snapshot.
        var recordingInProgress = probe.IsLive && format == "subtitles" && IsTwitchVodUrl(url) && _transcription.IsAvailable;
        if (probe.IsLive && !recordingInProgress)
        {
            throw new InvalidOperationException(IsTwitchVodUrl(url)
                ? "Ta transmisja na Twitchu wciąż trwa; dla trwającego VOD-a można teraz pobrać tylko napisy (srt)."
                : "Transmisje na żywo nie są obsługiwane.");
        }

        // The limit guards the work actually done, so a short clip of a long VOD is allowed.
        var processedSeconds = clip is null ? probe.DurationSeconds : ClipLength(clip).TotalSeconds;
        if (processedSeconds is null || processedSeconds > _maxDurationSeconds)
        {
            throw new InvalidOperationException($"Materiał musi mieć znany czas trwania, a pobierany fragment nie może przekraczać {FormatHours(_maxDurationSeconds)}; użyj clip <start> <koniec>, aby wybrać krótszy zakres.");
        }

        var id = $"media-{Guid.NewGuid():N}";
        var entry = new MediaEntry(
            id,
            probe.Title,
            url,
            format,
            quality,
            clip,
            subtitles,
            storyboard,
            request.OwnerUserId ?? "unknown",
            "probing",
            0,
            0,
            0,
            null,
            new CancellationTokenSource())
        {
            RecordingInProgress = recordingInProgress
        };
        _downloads[id] = entry;
        Update(id, e => e with { Status = "queued" });

        _ = Task.Run(() => DownloadAsync(entry, probe), CancellationToken.None);
        return new DownloadTicket(id, Type, probe.Title);
    }

    public Task<DownloadStatus> GetStatusAsync(string downloadId, CancellationToken ct = default)
    {
        if (!_downloads.TryGetValue(downloadId, out var entry))
        {
            throw new KeyNotFoundException($"Media download '{downloadId}' was not found.");
        }

        return Task.FromResult(new DownloadStatus(
            entry.Id,
            Type,
            entry.Name,
            entry.Status,
            entry.Progress,
            entry.SizeBytes,
            entry.DownloadedBytes,
            Category: entry.Format,
            EtaSeconds: null));
    }

    public Task PauseAsync(string downloadId, CancellationToken ct = default) =>
        Task.FromException(new NotSupportedException("Pauza pobierania mediów nie jest obsługiwana."));

    public Task ResumeAsync(string downloadId, CancellationToken ct = default) =>
        Task.FromException(new NotSupportedException("Wznowienie pobierania mediów nie jest obsługiwane."));

    public Task CancelAsync(string downloadId, CancellationToken ct = default)
    {
        if (_downloads.TryRemove(downloadId, out var entry))
        {
            entry.Cancellation.Cancel();
            TryKill(entry.Process);
            TryDelete(entry.TempDirectory);
        }

        return Task.CompletedTask;
    }

    public Task<int> CancelAllAsync(CancellationToken ct = default)
    {
        var active = _downloads.Values
            .Where(entry => entry.Status is not ("completed" or "failed" or "cancelled"))
            .Select(entry => entry.Id)
            .ToList();

        foreach (var id in active)
        {
            ct.ThrowIfCancellationRequested();
            CancelAsync(id, ct).GetAwaiter().GetResult();
        }

        return Task.FromResult(active.Count);
    }

    internal int ClearHistory()
    {
        var historical = _downloads
            .Where(pair => pair.Value.Status is "completed" or "failed" or "cancelled")
            .Select(pair => pair.Key)
            .ToList();
        foreach (var id in historical)
            _downloads.TryRemove(id, out _);
        return historical.Count;
    }

    internal IReadOnlyList<string> GetActiveTemporaryDirectories() =>
        _downloads.Values
            .Where(entry => entry.Status is not ("completed" or "failed" or "cancelled")
                && !string.IsNullOrWhiteSpace(entry.TempDirectory))
            .Select(entry => Path.GetFullPath(entry.TempDirectory!))
            .ToList();

    internal IReadOnlyList<Dictionary<string, object?>> GetSnapshotRows() =>
        _downloads.Values.Select(entry => new Dictionary<string, object?>
        {
            ["id"] = entry.Id,
            ["name"] = entry.Name,
            ["provider"] = Type,
            ["status"] = entry.Status,
            ["progress"] = entry.Progress,
            ["size"] = entry.SizeBytes,
            ["downloaded"] = entry.DownloadedBytes,
            ["category"] = entry.Format,
            ["error"] = entry.Error,
            ["outputPath"] = entry.OutputPath,
            ["summaryPath"] = entry.SummaryPath,
            ["summaryError"] = entry.SummaryError,
            ["url"] = entry.Url
        }).ToList();

    private async Task DownloadAsync(MediaEntry entry, MediaProbe probe)
    {
        var userGate = _userGates.GetOrAdd(entry.OwnerUserId, _ => new SemaphoreSlim(_maxPerUser, _maxPerUser));
        var globalAcquired = false;
        var userAcquired = false;
        try
        {
            await _downloadGate.WaitAsync(entry.Cancellation.Token).ConfigureAwait(false);
            globalAcquired = true;
            await userGate.WaitAsync(entry.Cancellation.Token).ConfigureAwait(false);
            userAcquired = true;
            await DownloadCoreAsync(entry, probe).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (entry.Cancellation.IsCancellationRequested)
            {
                Log(entry, "cancelled");
                Update(entry.Id, e => e with { Status = "cancelled" });
            }
            else
            {
                var message = $"Pobieranie przekroczyło limit {_timeoutSeconds} s.";
                Log(entry, message);
                Update(entry.Id, e => e with { Status = "failed", Error = message });
            }
        }
        catch (Exception exception)
        {
            Log(entry, $"failed: {exception.Message}");
            Update(entry.Id, e => e with { Status = "failed", Error = exception.Message });
        }
        finally
        {
            if (userAcquired) userGate.Release();
            if (globalAcquired) _downloadGate.Release();
            TryDelete(entry.TempDirectory);
            entry.Process?.Dispose();
        }
    }

    private async Task DownloadCoreAsync(MediaEntry entry, MediaProbe probe)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(entry.Cancellation.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(_timeoutSeconds));
        var processToken = timeout.Token;
        Log(entry, $"starting provider=media format={entry.Format} quality={entry.Quality}");
            Directory.CreateDirectory(_tempRoot);
            entry.TempDirectory = Path.Combine(_tempRoot, entry.Id);
            Directory.CreateDirectory(entry.TempDirectory);
            Update(entry.Id, e => e with { Status = "downloading" });

            // A running broadcast has no captions yet, and yt-dlp would start
            // recording it from the live edge, so go straight to transcription.
            if (!entry.RecordingInProgress)
            {
                var outputTemplate = Path.Combine(entry.TempDirectory, $"{probe.Id}.%(ext)s");
                var arguments = BuildDownloadArguments(entry, outputTemplate);
                var process = StartProcess(_ytDlpPath, arguments, entry.TempDirectory);
                entry.Process = process;

                var processOutput = await ReadProcessAsync(process, entry, processToken).ConfigureAwait(false);
                if (timeout.IsCancellationRequested && !entry.Cancellation.IsCancellationRequested)
                {
                    throw new OperationCanceledException(processToken);
                }
                if (process.ExitCode != 0 || entry.Cancellation.IsCancellationRequested)
                {
                    var error = Tail(string.IsNullOrWhiteSpace(processOutput.Error)
                        ? processOutput.StandardOutput
                        : processOutput.Error);
                    var message = string.IsNullOrWhiteSpace(error) ? $"yt-dlp zakończył się kodem {process.ExitCode}." : error;
                    Log(entry, $"yt-dlp failed exit={process.ExitCode}: {message}");
                    Update(entry.Id, e => e with { Error = message });
                    Update(entry.Id, e => e with { Status = entry.Cancellation.IsCancellationRequested ? "cancelled" : "failed" });
                    return;
                }
            }

            if (entry.Subtitles is not null && !HasSubtitleFiles(entry.TempDirectory))
            {
                await TranscribeMissingSubtitlesAsync(entry, probe, timeout).ConfigureAwait(false);
            }

            Update(entry.Id, e => e with { Status = "converting", Progress = 0.95 });
            string? clipSubtitle = null;
            if (entry.Clip is not null && entry.Subtitles is not null)
            {
                TryParseTimestamp(entry.Clip.Start, out var clipStart);
                TryParseTimestamp(entry.Clip.End, out var clipEnd);
                clipSubtitle = ClipSubtitles.Prepare(entry.TempDirectory, entry.Subtitles.Languages, clipStart, clipEnd);
            }

            SummaryOutcome? summary = null;
            if (entry.Subtitles?.Summary == true)
            {
                summary = await SummarizeSubtitlesAsync(entry, probe, SummarySource(entry.TempDirectory, clipSubtitle), timeout).ConfigureAwait(false);
                Update(entry.Id, e => e with { Status = "converting", Progress = 0.97 });
            }

            if (entry.Format.Equals("subtitles", StringComparison.OrdinalIgnoreCase))
            {
                var subtitleDestination = MoveSubtitles(entry, probe, null);
                var subtitleSize = new FileInfo(subtitleDestination).Length;
                var subtitleSummary = PlaceSummary(summary, subtitleDestination);
                Update(entry.Id, e => e with
                {
                    SummaryPath = subtitleSummary,
                    SummaryError = summary?.Error,
                    Status = "completed",
                    Progress = 1,
                    SizeBytes = subtitleSize,
                    DownloadedBytes = subtitleSize,
                    OutputPath = subtitleDestination,
                    Process = null
                });
                Log(entry, $"completed format=subtitles path={subtitleDestination} size={subtitleSize}");
                return;
            }

            var source = FindCompletedFile(entry.TempDirectory, probe.Id, entry.Format);
            if (source is null)
            {
                throw new InvalidOperationException("yt-dlp nie utworzył pliku wynikowego.");
            }

            if (entry.Format.Equals("storyboard", StringComparison.OrdinalIgnoreCase))
            {
                var storyboardOptions = entry.Storyboard
                    ?? throw new InvalidOperationException("Brak konfiguracji storyboardu.");
                var start = TimeSpan.Zero;
                var duration = TimeSpan.FromSeconds(probe.DurationSeconds!.Value);
                if (entry.Clip is not null)
                {
                    TryParseTimestamp(entry.Clip.Start, out start);
                    TryParseTimestamp(entry.Clip.End, out var end);
                    duration = end - start;
                }

                var subtitlePath = clipSubtitle;
                if (entry.Subtitles is not null && subtitlePath is null)
                {
                    subtitlePath = Directory.EnumerateFiles(entry.TempDirectory, "*.srt", SearchOption.TopDirectoryOnly)
                        .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                        .FirstOrDefault();
                    if (subtitlePath is null)
                    {
                        throw new InvalidOperationException("Nie znaleziono napisów w wybranym języku.");
                    }
                }

                Update(entry.Id, e => e with { Status = "generating-storyboard", Progress = 0.96 });
                var storyboardDestinationDirectory = Path.Combine(_outputRoot, "storyboards", "Online");
                var clipSuffix = entry.Clip is null
                    ? string.Empty
                    : $" [{entry.Clip.Start.Replace(':', '-')}-{entry.Clip.End.Replace(':', '-')}]";
                var baseName = $"{SanitizeFileName(probe.Title)} [{probe.Id}] [{entry.Quality}]{clipSuffix} storyboard";
                var storyboardResult = await StoryboardGenerator.GenerateAsync(
                    _ffmpegPath,
                    source,
                    Path.Combine(entry.TempDirectory, "storyboard-work"),
                    storyboardDestinationDirectory,
                    baseName,
                    duration,
                    start,
                    storyboardOptions,
                    subtitlePath,
                    processToken).ConfigureAwait(false);
                var storyboardSize = new FileInfo(storyboardResult.ArtifactPath).Length;
                var storyboardSummary = PlaceSummary(summary, storyboardResult.ArtifactPath);
                Update(entry.Id, e => e with
                {
                    SummaryPath = storyboardSummary,
                    SummaryError = summary?.Error,
                    Status = "completed",
                    Progress = 1,
                    SizeBytes = storyboardSize,
                    DownloadedBytes = storyboardSize,
                    OutputPath = storyboardResult.ArtifactPath,
                    Process = null
                });
                Log(entry, $"completed format=storyboard frames={storyboardResult.FrameCount} pages={storyboardResult.PageCount} interval={storyboardResult.Interval} path={storyboardResult.ArtifactPath} size={storyboardSize}");
                return;
            }

            if (entry.Format.Equals("mp4", StringComparison.OrdinalIgnoreCase))
            {
                await EnsureVideoHasAudioAsync(source, processToken).ConfigureAwait(false);
                if (clipSubtitle is not null)
                {
                    await BurnClipSubtitlesAsync(entry, source, clipSubtitle, processToken).ConfigureAwait(false);
                    await EnsureVideoHasAudioAsync(source, processToken).ConfigureAwait(false);
                }
            }

            var destinationDirectory = entry.Format.Equals("mp3", StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(_outputRoot, "music", "Online")
                : Path.Combine(_outputRoot, "movies", "Online");
            Directory.CreateDirectory(destinationDirectory);
            var extension = entry.Format.Equals("mp3", StringComparison.OrdinalIgnoreCase) ? "mp3" : "mp4";
            var destination = NextAvailablePath(destinationDirectory, SanitizeFileName(probe.Title), probe.Id, entry.Quality, extension, entry.Clip);
            File.Move(source, destination);
            if (entry.Subtitles is not null)
            {
                MoveSubtitles(entry, probe, destination);
            }
            var size = new FileInfo(destination).Length;
            var mediaSummary = PlaceSummary(summary, destination);
            Update(entry.Id, e => e with
            {
                SummaryPath = mediaSummary,
                SummaryError = summary?.Error,
                Status = "completed",
                Progress = 1,
                SizeBytes = size,
                DownloadedBytes = size,
                OutputPath = destination,
                Process = null
            });
            Log(entry, $"completed format={entry.Format} path={destination} size={size}");
    }

    private async Task<MediaProbe> ProbeAsync(string url, CancellationToken ct)
    {
        var arguments = new List<string>();
        AddProviderArguments(arguments, url);
        AddCookieArguments(arguments, url);
        arguments.AddRange(["--dump-single-json", "--no-playlist", "--skip-download", url]);
        using var process = StartProcess(_ytDlpPath, arguments, Directory.GetCurrentDirectory());
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(_timeoutSeconds));
        using var cancellation = timeout.Token.Register(() => TryKill(process));
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            throw new TimeoutException($"Odczyt materiału przekroczył limit {_timeoutSeconds} s.");
        }
        var output = await outputTask.ConfigureAwait(false);
        var error = await errorTask.ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(error) ? "Nie udało się odczytać materiału." : Tail(error));
        }

        using var json = JsonDocument.Parse(output);
        var root = json.RootElement;
        var title = root.TryGetProperty("title", out var titleValue) ? titleValue.GetString() : null;
        var id = root.TryGetProperty("id", out var idValue) ? idValue.GetString() : null;
        var duration = root.TryGetProperty("duration", out var durationValue) && durationValue.ValueKind == JsonValueKind.Number
            ? durationValue.GetDouble()
            : (double?)null;
        var live = root.TryGetProperty("is_live", out var liveValue) && liveValue.ValueKind == JsonValueKind.True;
        var type = root.TryGetProperty("_type", out var typeValue) ? typeValue.GetString() : null;
        if (string.Equals(type, "playlist", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Playlisty nie są obsługiwane — podaj bezpośredni link do materiału.");
        }

        return new MediaProbe(id ?? Guid.NewGuid().ToString("N"), title ?? "media", duration, live);
    }

    private async Task<ProcessOutput> ReadProcessAsync(Process process, MediaEntry entry, CancellationToken processToken)
    {
        using var cancellation = processToken.Register(() => TryKill(process));
        var stdoutTask = ReadStreamAsync(process.StandardOutput, entry);
        var stderrTask = ReadStreamAsync(process.StandardError, entry);
        var waitTask = process.WaitForExitAsync(processToken);
        await Task.WhenAll(stdoutTask, stderrTask, waitTask).ConfigureAwait(false);

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        return new ProcessOutput(stdout, stderr);
    }

    private async Task<string> ReadStreamAsync(StreamReader reader, MediaEntry entry)
    {
        var output = new StringBuilder();
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            output.AppendLine(line);
            if (line.Contains('%'))
            {
                var percent = line.Split('%')[0].Split(' ').LastOrDefault();
                if (double.TryParse(percent, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value))
                    Update(entry.Id, e => e with { Progress = Math.Clamp(value / 100, 0, 0.95) });
            }
            if (line.Contains("ERROR", StringComparison.OrdinalIgnoreCase) || line.Contains("WARNING", StringComparison.OrdinalIgnoreCase))
                Log(entry, line.Trim());
        }
        return output.ToString();
    }

    private string[] BuildDownloadArguments(MediaEntry entry, string outputTemplate)
    {
        var args = new List<string>
        {
            "--no-playlist", "--newline", "--ffmpeg-location", _ffmpegPath
        };
        AddProviderArguments(args, entry.Url);
        AddCookieArguments(args, entry.Url);
        if (entry.Clip is not null)
        {
            args.AddRange(["--download-sections", $"*{entry.Clip.Start}-{entry.Clip.End}", "--force-keyframes-at-cuts"]);
        }
        if (entry.Subtitles is not null)
        {
            args.AddRange(["--write-subs", "--sub-langs", entry.Subtitles.Languages, "--convert-subs", "srt"]);
            if (entry.Subtitles.IncludeAuto)
            {
                args.Add("--write-auto-subs");
            }
        }

        if (entry.Format.Equals("subtitles", StringComparison.OrdinalIgnoreCase))
        {
            args.Add("--skip-download");
        }
        else if (entry.Format.Equals("mp3", StringComparison.OrdinalIgnoreCase))
        {
            args.AddRange(["-x", "--audio-format", "mp3", "--audio-quality", $"{entry.Quality}K"]);
        }
        else if (entry.Format.Equals("storyboard", StringComparison.OrdinalIgnoreCase))
        {
            var qualityLimit = entry.Quality == "best" ? string.Empty : $"[height<={entry.Quality}]";
            var formatSelector = IsTikTokUrl(entry.Url)
                ? entry.Quality == "best" ? "b" : $"b[width<={entry.Quality}]/b[height<={entry.Quality}]/b"
                : IsFacebookUrl(entry.Url)
                    ? "hd/sd/b"
                    : $"bv*{qualityLimit}/b{qualityLimit}/b";
            args.AddRange(["-f", formatSelector, "--merge-output-format", "mp4"]);
        }
        else
        {
            var formatSelector = IsTikTokUrl(entry.Url)
                ? $"b[width<={entry.Quality}]/b[height<={entry.Quality}]/b"
                : IsFacebookUrl(entry.Url)
                    ? "hd/sd/b"
                    : $"bv*[height<={entry.Quality}]+ba/b[height<={entry.Quality}]";
            args.AddRange(["-f", formatSelector, "--merge-output-format", "mp4"]);
        }

        args.AddRange(["-o", outputTemplate, entry.Url]);
        return args.ToArray();
    }

    private static void AddProviderArguments(List<string> args, string url)
    {
        if (IsYoutubeUrl(url))
            args.AddRange([
                "--remote-components", "ejs:github"
            ]);
    }

    private void AddCookieArguments(List<string> args, string url)
    {
        var cookiesFile = ResolveCookiesFile(url);
        if (cookiesFile is not null)
            args.AddRange(["--cookies", cookiesFile]);
    }

    private string? ResolveCookiesFile(string url)
    {
        var stem = CookieStem(url);
        var configured = _configuredCookiesFile;
        if (!string.IsNullOrWhiteSpace(configured)
            && File.Exists(configured)
            && (stem is "facebook" or "instagram"
                || Path.GetFileNameWithoutExtension(configured).Equals(stem, StringComparison.OrdinalIgnoreCase)
                || Path.GetFileNameWithoutExtension(configured).Equals("all", StringComparison.OrdinalIgnoreCase)))
        {
            return configured;
        }

        var providerFile = Path.Combine(_cookiesDirectory, $"{stem}.txt");
        return File.Exists(providerFile) ? providerFile : null;
    }

    private static string CookieStem(string url) =>
        IsFacebookUrl(url) ? "facebook" :
        IsInstagramUrl(url) ? "instagram" :
        IsTikTokUrl(url) ? "tiktok" :
        IsYoutubeUrl(url) ? "youtube" :
        IsDailymotionUrl(url) ? "dailymotion" :
        IsVimeoUrl(url) ? "vimeo" : "media";

    private static bool IsYoutubeUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Host.Equals("youtube.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("youtu.be", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".youtube.com", StringComparison.OrdinalIgnoreCase));

    private static string Tail(string value)
    {
        var compact = value.Trim();
        return compact.Length <= 1200 ? compact : compact[^1200..];
    }

    private static void Log(MediaEntry entry, string message) =>
        Console.Error.WriteLine($"media-download id={entry.Id} host={GetHost(entry.Url)} {message}");

    private static void LogProbe(string url, string message) =>
        Console.Error.WriteLine($"media-probe host={GetHost(url)} {message}");

    private static string GetHost(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : "unknown";

    private static bool IsTikTokUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Host.Equals("tiktok.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".tiktok.com", StringComparison.OrdinalIgnoreCase));

    private static bool IsFacebookUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Host.Equals("facebook.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".facebook.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("fb.watch", StringComparison.OrdinalIgnoreCase));

    private static bool IsInstagramUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Host.Equals("instagram.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".instagram.com", StringComparison.OrdinalIgnoreCase));

    private static bool IsDailymotionUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Host.Equals("dailymotion.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".dailymotion.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("dai.ly", StringComparison.OrdinalIgnoreCase));

    private static bool IsVimeoUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Host.Equals("vimeo.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".vimeo.com", StringComparison.OrdinalIgnoreCase));

    private static Process StartProcess(string fileName, IEnumerable<string> arguments, string workingDirectory)
    {
        var info = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        var process = Process.Start(info) ?? throw new InvalidOperationException($"Nie można uruchomić {fileName}.");
        return process;
    }

    private static string ValidateUrl(string? raw)
    {
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || !string.IsNullOrWhiteSpace(uri.UserInfo)
            || !MediaUrlPolicy.IsPublicHttpUrl(uri.ToString()))
        {
            throw new ArgumentException("Podaj publiczny URL HTTP(S) bez danych logowania; obsługiwane są extractory yt-dlp.", nameof(raw));
        }

        return uri.ToString();
    }

    private static string ParseFormat(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "mp3" => "mp3",
        "mp4" or null or "" => "mp4",
        "srt" or "subtitles" or "subs" => "subtitles",
        "storyboard" or "snapshots" or "contact-sheet" or "contactsheet" => "storyboard",
        _ => throw new ArgumentException("Format musi być mp3, mp4, subtitles albo storyboard.", nameof(value))
    };

    private static string ParseQuality(string format, string? value)
    {
        if (format == "subtitles")
        {
            return "srt";
        }
        if (format == "storyboard" && string.Equals(value?.Trim(), "best", StringComparison.OrdinalIgnoreCase))
        {
            return "best";
        }
        var quality = string.IsNullOrWhiteSpace(value) ? (format == "mp3" ? "192" : "720") : value.Trim().TrimEnd('k', 'K', 'p', 'P');
        var valid = format == "mp3" ? new[] { "128", "192", "320" } : new[] { "360", "480", "720", "1080" };
        return valid.Contains(quality, StringComparer.Ordinal) ? quality : throw new ArgumentException("Nieobsługiwana jakość.", nameof(value));
    }

    private static SubtitleOptions? ParseSubtitles(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var values = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(value => value.ToLowerInvariant())
            .ToArray();
        var includeAuto = values.Contains("auto", StringComparer.Ordinal);
        var fast = values.Contains("fast", StringComparer.Ordinal);
        var summary = values.Contains("summary", StringComparer.Ordinal);
        var best = values.Contains("best", StringComparer.Ordinal);
        var languages = values.Where(value => value is not "auto" and not "all" and not "fast" and not "summary" and not "best").ToArray();
        if (languages.Any(language => !System.Text.RegularExpressions.Regex.IsMatch(language, "^[a-z]{2,3}(?:-[a-z]+)?$")))
        {
            throw new ArgumentException("Języki napisów muszą mieć format en, pl lub de.");
        }

        // "best" outranks "fast": the slower, more accurate model was asked for.
        return new SubtitleOptions(languages.Length == 0 ? "all" : string.Join(',', languages), includeAuto, fast && !best, summary, best);
    }

    private static StoryboardOptions ParseStoryboardOptions(DownloadStartRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.StoryboardEvery) && request.StoryboardCount.HasValue)
        {
            throw new ArgumentException("Storyboard przyjmuje every= albo count=, ale nie oba jednocześnie.");
        }

        TimeSpan? every = null;
        if (!string.IsNullOrWhiteSpace(request.StoryboardEvery))
        {
            every = ParseInterval(request.StoryboardEvery);
        }
        if (request.StoryboardCount is <= 0)
        {
            throw new ArgumentException("count musi być dodatnią liczbą klatek.");
        }

        var width = request.StoryboardWidth ?? 320;
        if (width is < 120 or > 1920)
        {
            throw new ArgumentException("width musi mieścić się w zakresie 120–1920.");
        }
        var columns = request.StoryboardColumns ?? 4;
        if (columns is < 1 or > 10)
        {
            throw new ArgumentException("cols musi mieścić się w zakresie 1–10.");
        }
        var output = request.StoryboardOutput?.Trim().ToLowerInvariant() ?? "sheet";
        if (output is not ("sheet" or "zip" or "both"))
        {
            throw new ArgumentException("output musi być sheet, zip albo both.");
        }
        // PNG plus Telegram document delivery preserves the generated pixels.
        // Sending a JPEG through the photo endpoint may trigger another lossy
        // recompression by Telegram.
        var imageFormat = request.StoryboardImageFormat?.Trim().ToLowerInvariant() ?? "png";
        if (imageFormat == "jpeg") imageFormat = "jpg";
        if (imageFormat is not ("jpg" or "png" or "webp"))
        {
            throw new ArgumentException("Format obrazu musi być jpg, png albo webp.");
        }
        var imageQuality = request.StoryboardImageQuality ?? 85;
        if (imageQuality is < 1 or > 100)
        {
            throw new ArgumentException("image_quality musi mieścić się w zakresie 1–100.");
        }

        return new StoryboardOptions(
            every,
            request.StoryboardCount,
            width,
            columns,
            output,
            imageFormat,
            imageQuality,
            request.StoryboardTimestamps ?? true);
    }

    private static TimeSpan ParseInterval(string raw)
    {
        var value = raw.Trim().ToLowerInvariant();
        if (TryParseTimestamp(value, out var timestamp) && timestamp > TimeSpan.Zero)
        {
            return timestamp;
        }
        var match = System.Text.RegularExpressions.Regex.Match(value, @"^(?<number>\d+(?:\.\d+)?)(?<unit>ms|s|m|h)$");
        if (!match.Success
            || !double.TryParse(match.Groups["number"].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number)
            || number <= 0)
        {
            throw new ArgumentException("every musi mieć format np. 5s, 30s, 2m lub 00:15.");
        }
        return match.Groups["unit"].Value switch
        {
            "ms" => TimeSpan.FromMilliseconds(number),
            "s" => TimeSpan.FromSeconds(number),
            "m" => TimeSpan.FromMinutes(number),
            "h" => TimeSpan.FromHours(number),
            _ => throw new ArgumentException("Nieobsługiwany interwał storyboardu.")
        };
    }

    private MediaClip? ParseClip(string? rawStart, string? rawEnd, double? durationSeconds)
    {
        if (string.IsNullOrWhiteSpace(rawStart) && string.IsNullOrWhiteSpace(rawEnd))
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(rawStart) || string.IsNullOrWhiteSpace(rawEnd)
            || !TryParseTimestamp(rawStart, out var start)
            || !TryParseTimestamp(rawEnd, out var end)
            || end <= start)
        {
            throw new ArgumentException("Fragment wymaga poprawnego zakresu, np. clip 00:22 00:33.");
        }

        if (durationSeconds is null || end > TimeSpan.FromSeconds(durationSeconds.Value))
        {
            throw new ArgumentException("Koniec fragmentu wykracza poza długość materiału.");
        }

        return new MediaClip(FormatTimestamp(start), FormatTimestamp(end));
    }

    private static bool TryParseTimestamp(string value, out TimeSpan timestamp)
    {
        timestamp = default;
        var fields = value.Trim().Split(':');
        if (fields.Length is < 1 or > 3 || fields.Any(field => !int.TryParse(field, out _)))
        {
            return false;
        }

        var values = fields.Select(value => int.Parse(value, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        var seconds = values[^1];
        var minutes = values.Length >= 2 ? values[^2] : 0;
        var hours = values.Length == 3 ? values[0] : 0;
        if (seconds is < 0 or >= 60 || minutes is < 0 or >= 60 || hours < 0)
        {
            return false;
        }

        timestamp = new TimeSpan(hours, minutes, seconds);
        return true;
    }

    private static string FormatTimestamp(TimeSpan value) =>
        value.TotalHours >= 1
            ? value.ToString(@"hh\:mm\:ss", System.Globalization.CultureInfo.InvariantCulture)
            : value.ToString(@"mm\:ss", System.Globalization.CultureInfo.InvariantCulture);

    public void Dispose()
    {
        _downloadGate.Dispose();
        _transcriptionGate.Dispose();
        foreach (var gate in _userGates.Values)
        {
            gate.Dispose();
        }
    }

    private void Update(string id, Func<MediaEntry, MediaEntry> updater)
    {
        if (_downloads.TryGetValue(id, out var current))
        {
            _downloads[id] = updater(current);
        }
    }

    private static int ReadPositiveSetting(int? explicitValue, string variable, int fallback)
    {
        var value = explicitValue
            ?? (int.TryParse(Environment.GetEnvironmentVariable(variable), out var configured) ? configured : fallback);
        return value > 0 ? value : fallback;
    }

    private static bool ReadBooleanSetting(bool? explicitValue, string variable, bool fallback)
    {
        if (explicitValue.HasValue)
        {
            return explicitValue.Value;
        }

        return bool.TryParse(Environment.GetEnvironmentVariable(variable), out var configured)
            ? configured
            : fallback;
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sanitized = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(sanitized) ? "media" : sanitized[..Math.Min(sanitized.Length, 120)];
    }

    private static string NextAvailablePath(string directory, string title, string id, string quality, string extension, MediaClip? clip)
    {
        var clipSuffix = clip is null ? string.Empty : $" [clip {clip.Start.Replace(':', '-')}-{clip.End.Replace(':', '-')}]";
        var baseName = $"{title} [{id}] [{quality}]{clipSuffix}";
        var path = Path.Combine(directory, $"{baseName}.{extension}");
        var index = 2;
        while (File.Exists(path))
        {
            path = Path.Combine(directory, $"{baseName} ({index++}).{extension}");
        }

        return path;
    }

    private string MoveSubtitles(MediaEntry entry, MediaProbe probe, string? mediaDestination)
    {
        var subtitles = Directory.EnumerateFiles(entry.TempDirectory!)
            .Where(path => path.EndsWith(".srt", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (subtitles.Count == 0)
        {
            throw new InvalidOperationException("Nie znaleziono napisów w wybranych językach.");
        }

        var destinationDirectory = mediaDestination is null
            ? Path.Combine(_outputRoot, "subtitles", "Online")
            : Path.GetDirectoryName(mediaDestination)!;
        Directory.CreateDirectory(destinationDirectory);
        var baseName = mediaDestination is null
            ? Path.Combine(destinationDirectory, $"{SanitizeFileName(probe.Title)} [{probe.Id}]")
            : Path.Combine(destinationDirectory, Path.GetFileNameWithoutExtension(mediaDestination));
        string? firstDestination = null;
        foreach (var subtitle in subtitles)
        {
            var language = Path.GetFileNameWithoutExtension(subtitle).Split('.').LastOrDefault();
            var destination = NextAvailableSubtitlePath(baseName, language ?? "sub");
            File.Move(subtitle, destination);
            firstDestination ??= destination;
        }

        return firstDestination!;
    }

    private static string NextAvailableSubtitlePath(string baseName, string language)
    {
        var path = $"{baseName}.{language}.srt";
        var index = 2;
        while (File.Exists(path))
        {
            path = $"{baseName}.{language} ({index++}).srt";
        }

        return path;
    }

    private static string? FindCompletedFile(string directory, string mediaId, string format)
    {
        var expected = Path.Combine(directory, $"{mediaId}.{format}");
        if (File.Exists(expected))
        {
            return expected;
        }

        var extensions = format.Equals("mp3", StringComparison.OrdinalIgnoreCase)
            ? new[] { ".mp3" }
            : new[] { ".mp4", ".mkv", ".webm", ".mov", ".avi" };
        return Directory.EnumerateFiles(directory)
            .Where(path => extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)
                && !path.EndsWith(".part", StringComparison.OrdinalIgnoreCase)
                && !path.EndsWith(".ytdl", StringComparison.OrdinalIgnoreCase)
                && !path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                && !System.Text.RegularExpressions.Regex.IsMatch(
                    Path.GetFileNameWithoutExtension(path),
                    @"\.f\d+$",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
    }

    private async Task EnsureVideoHasAudioAsync(string path, CancellationToken ct)
    {
        var ffprobePath = Path.Combine(Path.GetDirectoryName(_ffmpegPath) ?? "/usr/bin", "ffprobe");
        using var process = StartProcess(ffprobePath,
            ["-v", "error", "-show_entries", "stream=codec_type", "-of", "csv=p=0", path],
            Path.GetDirectoryName(path) ?? Directory.GetCurrentDirectory());
        var output = await process.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
        var error = await process.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"Nie można zweryfikować pliku MP4: {error.Trim()}");
        }

        var streams = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (!streams.Contains("video", StringComparer.OrdinalIgnoreCase) || !streams.Contains("audio", StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Wynikowy MP4 nie zawiera jednocześnie obrazu i dźwięku.");
        }
    }

    private async Task BurnClipSubtitlesAsync(MediaEntry entry, string videoPath, string subtitlePath, CancellationToken ct)
    {
        var renderDirectory = Path.Combine(entry.TempDirectory!, "subtitle-render");
        Directory.CreateDirectory(renderDirectory);
        File.Copy(subtitlePath, Path.Combine(renderDirectory, "clip.srt"));
        var renderedPath = Path.Combine(renderDirectory, "rendered.mp4");
        const string subtitleFilter = "subtitles=clip.srt:force_style='FontName=Arial,FontSize=16,PrimaryColour=&H00FFFFFF,OutlineColour=&H80000000,BorderStyle=1,Outline=2,Shadow=1,Alignment=2,MarginV=22'";

        entry.Process?.Dispose();
        using var process = StartProcess(_ffmpegPath,
            ["-y", "-hide_banner", "-loglevel", "error", "-i", videoPath,
                "-vf", subtitleFilter, "-c:v", "libx264", "-preset", "veryfast", "-crf", "20",
                "-pix_fmt", "yuv420p", "-c:a", "copy", "-movflags", "+faststart", renderedPath],
            renderDirectory);
        entry.Process = process;
        Log(entry, "burning subtitles into MP4");
        var result = await ReadProcessAsync(process, entry, ct).ConfigureAwait(false);
        if (process.ExitCode != 0 || !File.Exists(renderedPath) || new FileInfo(renderedPath).Length == 0)
        {
            throw new InvalidOperationException($"Nie udało się wypalić napisów w MP4: {Tail(result.Error)}");
        }

        File.Move(renderedPath, videoPath, overwrite: true);
        entry.Process = null;
    }

    private static void TryKill(Process? process)
    {
        try { if (process is { HasExited: false }) process.Kill(entireProcessTree: true); } catch { }
    }

    private static void TryDelete(string? directory)
    {
        try { if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory)) Directory.Delete(directory, true); } catch { }
    }

    private sealed record MediaProbe(string Id, string Title, double? DurationSeconds, bool IsLive);
    private sealed record ProcessOutput(string StandardOutput, string Error);
    private sealed record MediaClip(string Start, string End);
    /// <param name="Fast">Transcribe with the faster, less accurate model when the source has no captions.</param>
    /// <param name="Summary">Also write a text summary of the subtitles with an OpenCode model.</param>
    /// <param name="Best">Transcribe with the most accurate configured model (MEDIA_TRANSCRIBE_BEST_MODEL), several times slower.</param>
    private sealed record SubtitleOptions(string Languages, bool IncludeAuto, bool Fast = false, bool Summary = false, bool Best = false);

    private sealed record MediaEntry
    {
        public MediaEntry(string id, string name, string url, string format, string quality, MediaClip? clip, SubtitleOptions? subtitles, StoryboardOptions? storyboard, string ownerUserId, string status,
            double progress, long sizeBytes, long downloadedBytes, string? outputPath, CancellationTokenSource cancellation)
        {
            Id = id;
            Name = name;
            Url = url;
            Format = format;
            Quality = quality;
            Clip = clip;
            Subtitles = subtitles;
            Storyboard = storyboard;
            OwnerUserId = ownerUserId;
            Status = status;
            Progress = progress;
            SizeBytes = sizeBytes;
            DownloadedBytes = downloadedBytes;
            OutputPath = outputPath;
            Cancellation = cancellation;
        }

        public string Id { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public string Url { get; init; } = string.Empty;
        public string Format { get; init; } = string.Empty;
        public string Quality { get; init; } = string.Empty;
        public MediaClip? Clip { get; init; }
        public SubtitleOptions? Subtitles { get; init; }
        public StoryboardOptions? Storyboard { get; init; }
        public string OwnerUserId { get; init; } = "unknown";
        public string Status { get; set; }
        public double Progress { get; set; }
        public long SizeBytes { get; set; }
        public long DownloadedBytes { get; set; }
        public string? Error { get; set; }
        public string? OutputPath { get; set; }
        /// <summary>Text summary delivered after the file, when one was requested and made.</summary>
        public string? SummaryPath { get; set; }
        /// <summary>Why a requested summary is missing.</summary>
        public string? SummaryError { get; set; }
        public CancellationTokenSource Cancellation { get; }
        /// <summary>A Twitch VOD whose broadcast is still running; only its recorded part is read.</summary>
        public bool RecordingInProgress { get; init; }
        public Process? Process { get; set; }
        public string? TempDirectory { get; set; }
    }
}
