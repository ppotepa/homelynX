using System.Diagnostics;
using System.Globalization;

namespace TorrentBot.Plugins.Downloads.Downloaders;

/// <summary>
/// Optional text summary of the subtitles, written by an OpenCode model. A
/// failed summary never fails the download: the subtitles are still delivered
/// and the user is told why the summary is missing.
/// </summary>
public sealed partial class MediaDownloader
{
    private const int SummarizerEmptyExitCode = 3;
    private const int SummarizerRefusedExitCode = 5;

    private readonly SummarySettings _summary;

    private sealed record SummaryOutcome(string? Path, string? Error);

    private async Task<SummaryOutcome> SummarizeSubtitlesAsync(
        MediaEntry entry, MediaProbe probe, string? subtitlePath, CancellationTokenSource downloadTimeout)
    {
        if (!_summary.IsAvailable)
        {
            Log(entry, "summary requested but the summarizer is unavailable");
            return new SummaryOutcome(null, "Streszczenie jest niedostępne: brak skryptu streszczającego albo MEDIA_SUMMARY_ENABLED=false.");
        }
        if (subtitlePath is null || !File.Exists(subtitlePath))
        {
            return new SummaryOutcome(null, "Nie ma napisów, z których można zrobić streszczenie.");
        }

        downloadTimeout.CancelAfter(Timeout.InfiniteTimeSpan);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(entry.Cancellation.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(_summary.TimeoutSeconds));
        var output = Path.Combine(entry.TempDirectory!, "summary.txt");
        var (clipStart, _) = ClipRange(entry.Clip);
        var arguments = new List<string>
        {
            "--input", subtitlePath,
            "--output", output,
            "--language", _summary.Language,
            "--model", _summary.Model,
            "--offset", (clipStart?.TotalSeconds ?? 0).ToString("0.###", CultureInfo.InvariantCulture),
            "--title", probe.Title
        };
        if (!string.IsNullOrWhiteSpace(_summary.OpenCodePath))
        {
            arguments.AddRange(["--opencode", _summary.OpenCodePath]);
        }
        if (!string.IsNullOrWhiteSpace(_summary.StateDirectory))
        {
            arguments.AddRange(["--state-dir", _summary.StateDirectory]);
        }
        if (_summary.ChunkCharacters > 0)
        {
            arguments.AddRange(["--chunk-chars", _summary.ChunkCharacters.ToString(CultureInfo.InvariantCulture)]);
        }

        Update(entry.Id, e => e with { Status = "summarizing", Progress = 0.96 });
        Log(entry, $"summarizing model={_summary.Model} language={_summary.Language}");
        var stopwatch = Stopwatch.StartNew();
        int exitCode;
        string error;
        try
        {
            var process = StartProcess(_summary.Path, arguments, entry.TempDirectory!);
            entry.Process = process;
            using (timeout.Token.Register(() => TryKill(process)))
            {
                var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
                var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
                try
                {
                    await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                }
                finally
                {
                    TryKill(process);
                }
                await stdoutTask.ConfigureAwait(false);
                error = await stderrTask.ConfigureAwait(false);
                exitCode = process.ExitCode;
            }
            entry.Process = null;
            process.Dispose();
        }
        catch (OperationCanceledException) when (!entry.Cancellation.IsCancellationRequested)
        {
            entry.Process = null;
            downloadTimeout.CancelAfter(TimeSpan.FromSeconds(_timeoutSeconds));
            Log(entry, $"summary timed out after {_summary.TimeoutSeconds}s");
            return new SummaryOutcome(null, $"Streszczenie przekroczyło limit {_summary.TimeoutSeconds} s.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            entry.Process = null;
            downloadTimeout.CancelAfter(TimeSpan.FromSeconds(_timeoutSeconds));
            Log(entry, $"summary failed to start: {exception.Message}");
            return new SummaryOutcome(null, $"Nie udało się uruchomić streszczenia: {exception.Message}");
        }

        entry.Cancellation.Token.ThrowIfCancellationRequested();
        downloadTimeout.CancelAfter(TimeSpan.FromSeconds(_timeoutSeconds));
        var reason = Tail(StripPythonWarnings(error));
        Log(entry, $"summary exit={exitCode} took={stopwatch.Elapsed.TotalSeconds:0.#}s{(exitCode == 0 ? string.Empty : $": {reason}")}");
        return exitCode switch
        {
            0 when File.Exists(output) => new SummaryOutcome(output, null),
            SummarizerEmptyExitCode => new SummaryOutcome(null, "Napisy nie zawierają tekstu, więc nie ma czego streszczać."),
            SummarizerRefusedExitCode => new SummaryOutcome(null, $"Model streszczenia odmówił ({reason}). Sprawdź MEDIA_SUMMARY_MODEL albo podłącz dostawcę w OpenCode."),
            _ => new SummaryOutcome(null, $"Streszczenie nie powiodło się: {reason}")
        };
    }

    /// <summary>The subtitle track a summary is made from: the clip-aligned one, else English, else the first.</summary>
    private static string? SummarySource(string directory, string? clipSubtitle)
    {
        if (clipSubtitle is not null)
        {
            return clipSubtitle;
        }
        var files = Directory.EnumerateFiles(directory, "*.srt", SearchOption.TopDirectoryOnly)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return files.FirstOrDefault(path => path.EndsWith(".en.srt", StringComparison.OrdinalIgnoreCase)) ?? files.FirstOrDefault();
    }

    /// <summary>Moves a finished summary next to the delivered file, as "&lt;name&gt;.summary.txt".</summary>
    private static string? PlaceSummary(SummaryOutcome? summary, string deliveredPath)
    {
        if (summary?.Path is null)
        {
            return null;
        }
        var directory = Path.GetDirectoryName(deliveredPath)!;
        var stem = Path.GetFileNameWithoutExtension(deliveredPath);
        var destination = Path.Combine(directory, $"{stem}.summary.txt");
        var index = 2;
        while (File.Exists(destination))
        {
            destination = Path.Combine(directory, $"{stem}.summary ({index++}).txt");
        }
        File.Move(summary.Path, destination);
        return destination;
    }

    private sealed record SummarySettings(
        string Path,
        bool Enabled,
        int TimeoutSeconds,
        string Model,
        string Language,
        string? OpenCodePath,
        string? StateDirectory,
        int ChunkCharacters)
    {
        public bool IsAvailable => Enabled && File.Exists(Path);

        public static SummarySettings FromEnvironment(string? path) => new(
            path ?? Environment.GetEnvironmentVariable("MEDIA_SUMMARIZER_PATH") ?? "/usr/local/bin/homelynx-summarize",
            ReadBooleanSetting(null, "MEDIA_SUMMARY_ENABLED", true),
            ReadPositiveSetting(null, "MEDIA_SUMMARY_TIMEOUT_SECONDS", 1_800),
            Text("MEDIA_SUMMARY_MODEL") ?? "opencode/big-pickle",
            Text("MEDIA_SUMMARY_LANGUAGE") ?? "pl",
            Text("MEDIA_SUMMARY_OPENCODE_PATH"),
            Text("MEDIA_SUMMARY_STATE_DIR"),
            int.TryParse(Environment.GetEnvironmentVariable("MEDIA_SUMMARY_CHUNK_CHARS"), out var chunk) && chunk > 0 ? chunk : 0);

        private static string? Text(string variable) =>
            Environment.GetEnvironmentVariable(variable) is { Length: > 0 } value ? value.Trim() : null;
    }
}
