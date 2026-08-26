using System.Diagnostics;
using TorrentBot.Plugins.Downloads;
using TorrentBot.Plugins.Downloads.Downloaders;

namespace TorrentBot.Engine.Tests.Integration;

public sealed class MediaDownloaderIntegrationTests
{
    [Fact]
    public async Task Mp4_without_subtitles_reaches_completed_state()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), $"homelynx-media-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var fakeYtDlp = Path.Combine(root, "yt-dlp");
            await File.WriteAllTextAsync(fakeYtDlp, """
                #!/bin/sh
                set -eu
                if printf '%s\n' "$@" | grep -q -- '--dump-single-json'; then
                  printf '%s\n' '{"id":"fixture","title":"fixture","duration":1,"is_live":false}'
                  exit 0
                fi
                output=""
                previous=""
                for argument in "$@"; do
                  if [ "$previous" = "-o" ]; then output="$argument"; fi
                  previous="$argument"
                done
                output=$(printf '%s' "$output" | sed 's/%(ext)s$/mp4/')
                /usr/bin/ffmpeg -loglevel error -f lavfi -i color=c=black:s=16x16:d=0.2 \
                  -f lavfi -i anullsrc=r=8000:cl=mono -shortest -c:v libx264 -c:a aac "$output"
                """);
            File.SetUnixFileMode(fakeYtDlp, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var library = Path.Combine(root, "library");
            var temp = Path.Combine(root, "temp");
            var downloader = new MediaDownloader(
                ytDlpPath: fakeYtDlp,
                ffmpegPath: "/usr/bin/ffmpeg",
                outputRoot: library,
                tempRoot: temp,
                maxDurationSeconds: 60,
                maxConcurrency: 1,
                maxPerUser: 1,
                timeoutSeconds: 30,
                enabled: true);

            var ticket = await downloader.StartAsync(new DownloadStartRequest(
                Provider: "media",
                Url: "https://www.youtube.com/watch?v=fixture",
                MediaFormat: "mp4",
                MediaQuality: "360",
                OwnerUserId: "integration-test"));

            DownloadStatus? status = null;
            for (var attempt = 0; attempt < 50; attempt++)
            {
                await Task.Delay(100);
                status = await downloader.GetStatusAsync(ticket.DownloadId);
                if (status.Status is "completed" or "failed" or "cancelled")
                {
                    break;
                }
            }

            Assert.NotNull(status);
            Assert.Equal("completed", status!.Status);
            Assert.Equal(1, status.Progress);
            Assert.NotEmpty(Directory.EnumerateFiles(Path.Combine(library, "movies", "Online"), "*.mp4"));
            Assert.Empty(Directory.EnumerateFiles(temp, "*", SearchOption.AllDirectories));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Probe_timeout_fails_before_a_download_is_queued()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), $"homelynx-media-timeout-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var fakeYtDlp = Path.Combine(root, "yt-dlp");
            await File.WriteAllTextAsync(fakeYtDlp, "#!/bin/sh\nsleep 5\n");
            File.SetUnixFileMode(fakeYtDlp, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var downloader = new MediaDownloader(
                ytDlpPath: fakeYtDlp,
                ffmpegPath: "/usr/bin/ffmpeg",
                outputRoot: Path.Combine(root, "library"),
                tempRoot: Path.Combine(root, "temp"),
                timeoutSeconds: 1,
                enabled: true);

            var exception = await Assert.ThrowsAsync<TimeoutException>(() => downloader.StartAsync(new DownloadStartRequest(
                Provider: "media",
                Url: "https://www.youtube.com/watch?v=timeout",
                MediaFormat: "mp4",
                OwnerUserId: "integration-test")));

            Assert.Contains("limit 1 s", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Clip_is_not_trimmed_a_second_time_after_yt_dlp_section_download()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), $"homelynx-media-clip-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var fakeYtDlp = Path.Combine(root, "yt-dlp");
            await File.WriteAllTextAsync(fakeYtDlp, """
                #!/bin/sh
                set -eu
                if printf '%s\n' "$@" | grep -q -- '--dump-single-json'; then
                  printf '%s\n' '{"id":"fixture","title":"clip fixture","duration":5,"is_live":false}'
                  exit 0
                fi
                output=""
                previous=""
                for argument in "$@"; do
                  if [ "$previous" = "-o" ]; then output="$argument"; fi
                  previous="$argument"
                done
                output=$(printf '%s' "$output" | sed 's/%(ext)s$/mp4/')
                /usr/bin/ffmpeg -loglevel error -f lavfi -i color=c=black:s=16x16:d=0.2 \
                  -f lavfi -i anullsrc=r=8000:cl=mono -shortest -c:v libx264 -c:a aac "$output"
                """);
            File.SetUnixFileMode(fakeYtDlp, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var library = Path.Combine(root, "library");
            var temp = Path.Combine(root, "temp");
            var downloader = new MediaDownloader(
                ytDlpPath: fakeYtDlp,
                ffmpegPath: "/usr/bin/ffmpeg",
                outputRoot: library,
                tempRoot: temp,
                maxDurationSeconds: 60,
                maxConcurrency: 1,
                maxPerUser: 1,
                timeoutSeconds: 30,
                maxClipSeconds: 10,
                enabled: true);

            var ticket = await downloader.StartAsync(new DownloadStartRequest(
                Provider: "media",
                Url: "https://www.youtube.com/watch?v=fixture",
                MediaFormat: "mp4",
                MediaQuality: "360",
                MediaClipStart: "00:01",
                MediaClipEnd: "00:02",
                OwnerUserId: "integration-test"));

            DownloadStatus? status = null;
            for (var attempt = 0; attempt < 50; attempt++)
            {
                await Task.Delay(100);
                status = await downloader.GetStatusAsync(ticket.DownloadId);
                if (status.Status is "completed" or "failed" or "cancelled")
                {
                    break;
                }
            }

            Assert.NotNull(status);
            Assert.Equal("completed", status!.Status);
            Assert.NotEmpty(Directory.EnumerateFiles(Path.Combine(library, "movies", "Online"), "*.mp4"));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
