using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;

namespace TorrentBot.Plugins.Downloads.Downloaders;

internal sealed record StoryboardOptions(
    TimeSpan? Every,
    int? Count,
    int Width,
    int Columns,
    string Output,
    string ImageFormat,
    int ImageQuality,
    bool Timestamps);

internal sealed record StoryboardResult(string ArtifactPath, int FrameCount, int PageCount, TimeSpan Interval);

internal static class StoryboardGenerator
{
    private const int RowsPerPage = 6;

    public static async Task<StoryboardResult> GenerateAsync(
        string ffmpegPath,
        string sourcePath,
        string workDirectory,
        string destinationDirectory,
        string baseName,
        TimeSpan duration,
        TimeSpan timelineOffset,
        StoryboardOptions options,
        string? subtitlePath,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(workDirectory);
        Directory.CreateDirectory(destinationDirectory);
        var framesDirectory = Path.Combine(workDirectory, "frames");
        Directory.CreateDirectory(framesDirectory);

        var interval = options.Every ?? (options.Count is { } count
            ? TimeSpan.FromSeconds(Math.Max(0.04, duration.TotalSeconds / count))
            : DefaultInterval(duration));
        var requestedFrames = options.Count
            ?? Math.Max(1, (int)Math.Ceiling(duration.TotalSeconds / interval.TotalSeconds));

        string? localSubtitles = null;
        if (!string.IsNullOrWhiteSpace(subtitlePath) && File.Exists(subtitlePath))
        {
            localSubtitles = Path.Combine(framesDirectory, "captions.srt");
            File.Copy(subtitlePath, localSubtitles, overwrite: true);
        }

        var framePattern = Path.Combine(framesDirectory, $"frame-%06d.{options.ImageFormat}");
        var filters = new List<string>();
        if (localSubtitles is not null)
        {
            filters.Add("subtitles=captions.srt:force_style='FontName=DejaVu Sans,FontSize=18,PrimaryColour=&H00FFFFFF,OutlineColour=&H80000000,BorderStyle=1,Outline=2,Shadow=1,Alignment=2,MarginV=24'");
        }
        filters.Add($"fps=1/{interval.TotalSeconds.ToString("0.######", CultureInfo.InvariantCulture)}");
        filters.Add($"scale={options.Width}:-2:flags=lanczos");
        if (options.Timestamps)
        {
            var offset = timelineOffset.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture);
            filters.Add("drawtext=font='DejaVu Sans':fontcolor=white:fontsize=18:box=1:boxcolor=black@0.65:boxborderw=6:x=10:y=10:"
                + $"text='%{{pts\\:hms\\:{offset}}}'");
        }

        var extractionArgs = new List<string>
        {
            "-y", "-hide_banner", "-loglevel", "error", "-i", sourcePath,
            "-vf", string.Join(',', filters), "-vsync", "vfr"
        };
        AddImageQuality(extractionArgs, options);
        if (options.Count.HasValue)
        {
            extractionArgs.AddRange(["-frames:v", requestedFrames.ToString(CultureInfo.InvariantCulture)]);
        }
        extractionArgs.Add(framePattern);
        await RunAsync(ffmpegPath, extractionArgs, framesDirectory, cancellationToken).ConfigureAwait(false);

        var frames = Directory.EnumerateFiles(framesDirectory, $"frame-*.{options.ImageFormat}")
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToList();
        if (frames.Count == 0)
        {
            throw new InvalidOperationException("FFmpeg nie utworzył żadnych klatek storyboardu.");
        }

        // `sheet` means one directly sendable image. Pagination is useful only
        // for archive outputs, where every generated page can be retained.
        var pageCapacity = options.Output == "sheet"
            ? frames.Count
            : options.Columns * RowsPerPage;
        var pages = new List<string>();
        for (var first = 0; first < frames.Count; first += pageCapacity)
        {
            var pageFrameCount = Math.Min(pageCapacity, frames.Count - first);
            var rows = (int)Math.Ceiling(pageFrameCount / (double)options.Columns);
            var pagePath = Path.Combine(workDirectory, $"storyboard-{pages.Count + 1:000}.{options.ImageFormat}");
            var tileArgs = new List<string>
            {
                "-y", "-hide_banner", "-loglevel", "error",
                "-framerate", "1", "-start_number", (first + 1).ToString(CultureInfo.InvariantCulture),
                "-i", framePattern,
                "-vf", $"tile={options.Columns}x{rows}:nb_frames={pageFrameCount}:padding=8:margin=8:color=white",
                "-frames:v", "1"
            };
            AddImageQuality(tileArgs, options);
            tileArgs.Add(pagePath);
            await RunAsync(ffmpegPath, tileArgs, framesDirectory, cancellationToken).ConfigureAwait(false);
            pages.Add(pagePath);
        }

        var safeBaseName = string.IsNullOrWhiteSpace(baseName) ? "storyboard" : baseName;
        if (options.Output == "sheet")
        {
            var destination = NextAvailablePath(destinationDirectory, safeBaseName, options.ImageFormat);
            File.Move(pages[0], destination);
            return new StoryboardResult(destination, frames.Count, pages.Count, interval);
        }

        var zipPath = NextAvailablePath(destinationDirectory, safeBaseName, "zip");
        await using (var stream = File.Create(zipPath))
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            if (options.Output is "sheet" or "both")
            {
                foreach (var page in pages)
                {
                    archive.CreateEntryFromFile(page, Path.GetFileName(page), CompressionLevel.Optimal);
                }
            }

            if (options.Output is "zip" or "both")
            {
                foreach (var frame in frames)
                {
                    archive.CreateEntryFromFile(frame, $"frames/{Path.GetFileName(frame)}", CompressionLevel.Optimal);
                }
            }
        }

        return new StoryboardResult(zipPath, frames.Count, pages.Count, interval);
    }

    internal static TimeSpan DefaultInterval(TimeSpan duration) => duration.TotalMinutes switch
    {
        <= 2 => TimeSpan.FromSeconds(5),
        <= 10 => TimeSpan.FromSeconds(15),
        <= 30 => TimeSpan.FromSeconds(30),
        <= 90 => TimeSpan.FromMinutes(1),
        _ => TimeSpan.FromMinutes(2)
    };

    private static void AddImageQuality(List<string> arguments, StoryboardOptions options)
    {
        if (options.ImageFormat == "jpg")
        {
            var qscale = Math.Clamp(31 - (int)Math.Round(options.ImageQuality / 100d * 29), 2, 31);
            arguments.AddRange(["-q:v", qscale.ToString(CultureInfo.InvariantCulture)]);
        }
        else if (options.ImageFormat == "webp")
        {
            arguments.AddRange(["-quality", options.ImageQuality.ToString(CultureInfo.InvariantCulture)]);
        }
    }

    private static string NextAvailablePath(string directory, string baseName, string extension)
    {
        var path = Path.Combine(directory, $"{baseName}.{extension}");
        var index = 2;
        while (File.Exists(path))
        {
            path = Path.Combine(directory, $"{baseName} ({index++}).{extension}");
        }
        return path;
    }

    private static async Task RunAsync(
        string executable,
        IEnumerable<string> arguments,
        string workingDirectory,
        CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);

        using var process = Process.Start(info)
            ?? throw new InvalidOperationException($"Nie można uruchomić {executable}.");
        using var registration = cancellationToken.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
        });
        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            var detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            detail = detail.Trim();
            if (detail.Length > 1200) detail = detail[^1200..];
            throw new InvalidOperationException($"FFmpeg storyboard zakończył się kodem {process.ExitCode}: {detail}");
        }
    }
}
