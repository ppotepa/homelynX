using System.Diagnostics;
using TorrentBot.Plugins.Downloads;
using TorrentBot.Plugins.Downloads.Downloaders;

namespace TorrentBot.Engine.Tests.Integration;

public sealed class StoryboardGeneratorIntegrationTests
{
    [Fact]
    public async Task Media_downloader_completes_storyboard_job_end_to_end()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/ffmpeg")) return;

        var root = Path.Combine(Path.GetTempPath(), $"homelynx-storyboard-download-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var fakeYtDlp = Path.Combine(root, "yt-dlp");
            await File.WriteAllTextAsync(fakeYtDlp, """
                #!/bin/sh
                set -eu
                if printf '%s\n' "$@" | grep -q -- '--dump-single-json'; then
                  printf '%s\n' '{"id":"fixture","title":"storyboard fixture","duration":4,"is_live":false}'
                  exit 0
                fi
                output=""
                previous=""
                for argument in "$@"; do
                  if [ "$previous" = "-o" ]; then output="$argument"; fi
                  previous="$argument"
                done
                output=$(printf '%s' "$output" | sed 's/%(ext)s$/mp4/')
                /usr/bin/ffmpeg -y -loglevel error -f lavfi -i testsrc=size=320x180:rate=10:duration=4 -c:v mpeg4 "$output"
                """);
            File.SetUnixFileMode(fakeYtDlp, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            using var downloader = new MediaDownloader(
                ytDlpPath: fakeYtDlp,
                ffmpegPath: "/usr/bin/ffmpeg",
                outputRoot: Path.Combine(root, "library"),
                tempRoot: Path.Combine(root, "temp"),
                maxDurationSeconds: 60,
                maxConcurrency: 1,
                maxPerUser: 1,
                timeoutSeconds: 30,
                enabled: true);
            var ticket = await downloader.StartAsync(new DownloadStartRequest(
                Provider: "media",
                Url: "https://www.youtube.com/watch?v=fixture",
                MediaFormat: "storyboard",
                MediaQuality: "360",
                StoryboardCount: 4,
                StoryboardWidth: 240,
                StoryboardColumns: 2,
                StoryboardOutput: "sheet",
                StoryboardTimestamps: false,
                OwnerUserId: "integration-test"));

            DownloadStatus? status = null;
            for (var attempt = 0; attempt < 100; attempt++)
            {
                await Task.Delay(100);
                status = await downloader.GetStatusAsync(ticket.DownloadId);
                if (status.Status is "completed" or "failed" or "cancelled") break;
            }

            Assert.NotNull(status);
            Assert.Equal("completed", status!.Status);
            Assert.Equal("storyboard", status.Category);
            Assert.Single(Directory.EnumerateFiles(Path.Combine(root, "library", "storyboards", "Online"), "*.png"));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Generates_captioned_timestamped_contact_sheet_with_ffmpeg()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/ffmpeg")) return;

        var root = Path.Combine(Path.GetTempPath(), $"homelynx-storyboard-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var source = Path.Combine(root, "source.mp4");
            await RunAsync("/usr/bin/ffmpeg",
                ["-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc=size=320x180:rate=10:duration=4", "-c:v", "mpeg4", source],
                root);
            var subtitles = Path.Combine(root, "captions.srt");
            await File.WriteAllTextAsync(subtitles, "1\n00:00:00,000 --> 00:00:03,500\nStoryboard test\n");

            var result = await StoryboardGenerator.GenerateAsync(
                "/usr/bin/ffmpeg",
                source,
                Path.Combine(root, "work"),
                Path.Combine(root, "output"),
                "fixture storyboard",
                TimeSpan.FromSeconds(4),
                TimeSpan.Zero,
                new StoryboardOptions(null, 4, 240, 2, "sheet", "jpg", 85, true),
                subtitles,
                CancellationToken.None);

            Assert.Equal(4, result.FrameCount);
            Assert.Equal(1, result.PageCount);
            Assert.EndsWith(".jpg", result.ArtifactPath, StringComparison.OrdinalIgnoreCase);
            Assert.True(new FileInfo(result.ArtifactPath).Length > 1_000);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Sheet_output_stays_an_image_when_it_exceeds_the_archive_page_size()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/ffmpeg")) return;

        var root = Path.Combine(Path.GetTempPath(), $"homelynx-storyboard-large-sheet-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var source = Path.Combine(root, "source.mp4");
            await RunAsync("/usr/bin/ffmpeg",
                ["-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc=size=160x90:rate=5:duration=7", "-c:v", "mpeg4", source],
                root);

            var result = await StoryboardGenerator.GenerateAsync(
                "/usr/bin/ffmpeg",
                source,
                Path.Combine(root, "work"),
                Path.Combine(root, "output"),
                "large sheet",
                TimeSpan.FromSeconds(7),
                TimeSpan.Zero,
                new StoryboardOptions(TimeSpan.FromSeconds(1), null, 160, 1, "sheet", "jpg", 85, true),
                null,
                CancellationToken.None);

            Assert.Equal(7, result.FrameCount);
            Assert.Equal(1, result.PageCount);
            Assert.EndsWith(".jpg", result.ArtifactPath, StringComparison.OrdinalIgnoreCase);
            Assert.False(result.ArtifactPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static async Task RunAsync(string executable, IEnumerable<string> arguments, string workingDirectory)
    {
        var info = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info)!;
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, await errorTask);
    }
}
