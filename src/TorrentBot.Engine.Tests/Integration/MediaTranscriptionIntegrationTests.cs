using TorrentBot.Plugins.Downloads;
using TorrentBot.Plugins.Downloads.Downloaders;

namespace TorrentBot.Engine.Tests.Integration;

/// <summary>
/// Covers the speech-to-text fallback with stand-ins for yt-dlp and the
/// Whisper transcriber, so the tests check the bot's wiring (which audio is
/// fetched, which offset is passed, how the SRT is clipped) without a model.
/// </summary>
public sealed class MediaTranscriptionIntegrationTests
{
    // Writes one cue from 0.5 s to 1.5 s after --offset, the way the real
    // transcriber keeps cut audio on the source video's timeline.
    private const string SpeakingTranscriber = """
        #!/bin/sh
        set -eu
        printf '%s\n' "$*" >> "$(dirname "$0")/transcriber.log"
        output=""; offset=0; previous=""
        for argument in "$@"; do
          if [ "$previous" = "--output" ]; then output="$argument"; fi
          if [ "$previous" = "--offset" ]; then offset="$argument"; fi
          previous="$argument"
        done
        stamp() { awk -v s="$1" 'BEGIN { ms = int(s * 1000 + 0.5); h = int(ms / 3600000); ms -= h * 3600000; m = int(ms / 60000); ms -= m * 60000; x = int(ms / 1000); printf "%02d:%02d:%02d,%03d", h, m, x, ms - x * 1000 }'; }
        echo "speech 1.0 2.0"
        echo "language en 0.99"
        echo "progress 0.5"
        printf '1\n%s --> %s\nSPOKEN LINE\n\n' "$(stamp "$(awk -v o="$offset" 'BEGIN { print o + 0.5 }')")" "$(stamp "$(awk -v o="$offset" 'BEGIN { print o + 1.5 }')")" > "$output"
        echo "done 1"
        """;

    private const string SilentTranscriber = """
        #!/bin/sh
        echo "speech 0.0 2.0"
        echo "No speech detected in the audio." >&2
        exit 3
        """;

    // Copies the subtitles it was given, so a test can see which track and offset it got.
    private const string WorkingSummarizer = """
        #!/bin/sh
        set -eu
        printf '%s\n' "$*" >> "$(dirname "$0")/summarizer.log"
        input=""; output=""; previous=""
        for argument in "$@"; do
          if [ "$previous" = "--input" ]; then input="$argument"; fi
          if [ "$previous" = "--output" ]; then output="$argument"; fi
          previous="$argument"
        done
        { echo "SUMMARY"; cat "$input"; } > "$output"
        """;

    private const string RefusingSummarizer = """
        #!/bin/sh
        echo "Free usage limit reached" >&2
        exit 5
        """;

    [Fact]
    public async Task Summary_of_a_transcribed_clip_is_kept_beside_the_subtitles()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        using var fixture = new Fixture(probeJson: """{"id":"fixture","title":"long vod","duration":7200,"is_live":false}""",
            SpeakingTranscriber, summarizerScript: WorkingSummarizer);

        var status = await fixture.RunAsync(new DownloadStartRequest(
            Provider: "media",
            Url: "https://www.youtube.com/watch?v=fixture",
            MediaFormat: "subtitles",
            MediaClipStart: "1:00:00",
            MediaClipEnd: "1:00:10",
            MediaSubtitles: "en,auto,summary",
            OwnerUserId: "integration-test"));

        Assert.Equal("completed", status);
        Assert.Contains("--offset 3600 ", await File.ReadAllTextAsync(fixture.SummarizerLog), StringComparison.Ordinal);
        Assert.Contains("--title long vod", await File.ReadAllTextAsync(fixture.SummarizerLog), StringComparison.Ordinal);
        var summary = fixture.LastRow["summaryPath"]?.ToString();
        Assert.NotNull(summary);
        Assert.EndsWith("long vod [fixture].en.summary.txt", summary, StringComparison.Ordinal);
        // The summary reads the clip-aligned subtitles; --offset puts its times back on the source timeline.
        Assert.Contains("SUMMARY\n1\n00:00:00,500 --> 00:00:01,500\nSPOKEN LINE", await File.ReadAllTextAsync(summary), StringComparison.Ordinal);
        Assert.Null(fixture.LastRow["summaryError"]);
        Assert.Empty(Directory.EnumerateFiles(fixture.Temp, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Refused_summary_still_delivers_the_subtitles_and_says_why()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        using var fixture = new Fixture(probeJson: """{"id":"fixture","title":"podcast","duration":30,"is_live":false}""",
            SpeakingTranscriber, summarizerScript: RefusingSummarizer);

        var status = await fixture.RunAsync(new DownloadStartRequest(
            Provider: "media",
            Url: "https://www.youtube.com/watch?v=fixture",
            MediaFormat: "subtitles",
            MediaSubtitles: "all,auto,summary",
            OwnerUserId: "integration-test"));

        Assert.Equal("completed", status);
        Assert.EndsWith(".en.srt", fixture.LastRow["outputPath"]?.ToString(), StringComparison.Ordinal);
        Assert.Null(fixture.LastRow["summaryPath"]);
        Assert.Contains("Model streszczenia odmówił (Free usage limit reached)", fixture.LastRow["summaryError"]?.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Srt_clip_without_captions_transcribes_only_that_range_on_the_source_timeline()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        using var fixture = new Fixture(probeJson: """{"id":"fixture","title":"long vod","duration":7200,"is_live":false}""",
            SpeakingTranscriber, maxDurationSeconds: 60);

        var status = await fixture.RunAsync(new DownloadStartRequest(
            Provider: "media",
            Url: "https://www.youtube.com/watch?v=fixture",
            MediaFormat: "subtitles",
            MediaClipStart: "1:00:00",
            MediaClipEnd: "1:00:10",
            MediaSubtitles: "en,auto",
            OwnerUserId: "integration-test"));

        Assert.Equal("completed", status);
        var calls = await File.ReadAllTextAsync(fixture.CallsLog);
        Assert.Contains("--download-sections *01:00:00-01:00:10 -f ba/b", calls, StringComparison.Ordinal);
        var transcriberCall = await File.ReadAllTextAsync(fixture.TranscriberLog);
        Assert.Contains("--offset 3600 ", transcriberCall, StringComparison.Ordinal);
        Assert.Contains("--model small --fast-model base.en --english-model base.en ", transcriberCall, StringComparison.Ordinal);
        var subtitle = Assert.Single(Directory.EnumerateFiles(Path.Combine(fixture.Library, "subtitles", "Online"), "*.srt"));
        Assert.EndsWith("long vod [fixture].en.srt", subtitle, StringComparison.Ordinal);
        Assert.Contains("00:00:00,500 --> 00:00:01,500\nSPOKEN LINE", await File.ReadAllTextAsync(subtitle), StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFiles(fixture.Temp, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Best_transcribes_every_language_with_the_most_accurate_model()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        using var fixture = new Fixture(probeJson: """{"id":"fixture","title":"talk","duration":30,"is_live":false}""",
            SpeakingTranscriber);

        var status = await fixture.RunAsync(new DownloadStartRequest(
            Provider: "media",
            Url: "https://www.youtube.com/watch?v=fixture",
            MediaFormat: "subtitles",
            MediaSubtitles: "en,auto,fast,best",
            OwnerUserId: "integration-test"));

        Assert.Equal("completed", status);
        var transcriberCall = await File.ReadAllTextAsync(fixture.TranscriberLog);
        // An empty --english-model keeps large-v3-turbo for English too, and best overrides fast.
        Assert.Contains("--model large-v3-turbo --fast-model base.en --english-model  --ffmpeg", transcriberCall, StringComparison.Ordinal);
        Assert.DoesNotContain("--fast", transcriberCall.Replace("--fast-model", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Mp3_without_captions_transcribes_the_file_it_already_downloaded()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        using var fixture = new Fixture(probeJson: """{"id":"fixture","title":"podcast","duration":30,"is_live":false}""",
            SpeakingTranscriber);

        var status = await fixture.RunAsync(new DownloadStartRequest(
            Provider: "media",
            Url: "https://www.youtube.com/watch?v=fixture",
            MediaFormat: "mp3",
            MediaSubtitles: "en",
            OwnerUserId: "integration-test"));

        Assert.Equal("completed", status);
        Assert.DoesNotContain("--print", await File.ReadAllTextAsync(fixture.CallsLog), StringComparison.Ordinal);
        Assert.Contains("fixture.mp3 --output", await File.ReadAllTextAsync(fixture.TranscriberLog), StringComparison.Ordinal);
        var audio = Assert.Single(Directory.EnumerateFiles(Path.Combine(fixture.Library, "music", "Online"), "*.mp3"));
        var sidecar = Path.ChangeExtension(audio, ".en.srt");
        Assert.Contains("00:00:00,500 --> 00:00:01,500", await File.ReadAllTextAsync(sidecar), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Silent_audio_fails_with_a_no_speech_message()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        using var fixture = new Fixture(probeJson: """{"id":"fixture","title":"silence","duration":30,"is_live":false}""",
            SilentTranscriber);

        var status = await fixture.RunAsync(new DownloadStartRequest(
            Provider: "media",
            Url: "https://www.youtube.com/watch?v=fixture",
            MediaFormat: "subtitles",
            MediaClipStart: "0:05",
            MediaClipEnd: "0:15",
            MediaSubtitles: "all,auto",
            OwnerUserId: "integration-test"));

        Assert.Equal("failed", status);
        Assert.Contains("W wybranym fragmencie nie wykryto mowy", fixture.LastError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Running_twitch_vod_allows_only_subtitles_and_skips_the_live_recording_path()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        using var fixture = new Fixture(probeJson: """{"id":"v2960619702","title":"stream","duration":11514,"is_live":true}""",
            SpeakingTranscriber);
        const string url = "https://www.twitch.tv/videos/2960619702";

        var rejected = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Downloader.StartAsync(
            new DownloadStartRequest(Provider: "media", Url: url, MediaFormat: "mp4", OwnerUserId: "integration-test")));
        Assert.Contains("tylko napisy (srt)", rejected.Message, StringComparison.Ordinal);

        // The stand-in reports a plain HTTPS source, which a running broadcast
        // cannot use: yt-dlp would record from the live edge.
        var status = await fixture.RunAsync(new DownloadStartRequest(
            Provider: "media",
            Url: url,
            MediaFormat: "subtitles",
            MediaClipStart: "1:00:00",
            MediaClipEnd: "1:20:00",
            MediaSubtitles: "en,auto",
            OwnerUserId: "integration-test"));

        Assert.Equal("failed", status);
        Assert.Contains("Trwającej transmisji", fixture.LastError, StringComparison.Ordinal);
        var calls = await File.ReadAllTextAsync(fixture.CallsLog);
        Assert.DoesNotContain("--write-subs", calls, StringComparison.Ordinal);
        Assert.DoesNotContain("-f ba/b -o", calls, StringComparison.Ordinal);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), $"homelynx-transcribe-{Guid.NewGuid():N}");

        public Fixture(string probeJson, string transcriberScript, int maxDurationSeconds = 14_400, string? summarizerScript = null)
        {
            Directory.CreateDirectory(_root);
            var ytDlp = Path.Combine(_root, "yt-dlp");
            File.WriteAllText(ytDlp, $$"""
                #!/bin/sh
                set -eu
                printf '%s\n' "$*" >> "$(dirname "$0")/calls.log"
                if printf '%s\n' "$@" | grep -q -- '--dump-single-json'; then
                  printf '%s\n' '{{probeJson}}'
                  exit 0
                fi
                if printf '%s\n' "$@" | grep -q -- '--print'; then
                  printf '%s\n' 'https https://media.example.com/audio.m4a'
                  exit 0
                fi
                if printf '%s\n' "$@" | grep -q -- '--skip-download'; then
                  exit 0
                fi
                output=""
                previous=""
                for argument in "$@"; do
                  if [ "$previous" = "-o" ]; then output="$argument"; fi
                  previous="$argument"
                done
                if printf '%s\n' "$@" | grep -q -- '--audio-format'; then
                  printf 'mp3' > "$(printf '%s' "$output" | sed 's/%(ext)s$/mp3/')"
                else
                  printf 'm4a' > "$(printf '%s' "$output" | sed 's/%(ext)s$/m4a/')"
                fi
                """);
            var transcriber = Path.Combine(_root, "transcriber");
            File.WriteAllText(transcriber, transcriberScript);
            var summarizer = Path.Combine(_root, "summarizer");
            File.WriteAllText(summarizer, summarizerScript ?? "#!/bin/sh\nexit 1\n");
            foreach (var script in new[] { ytDlp, transcriber, summarizer })
            {
                File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            Downloader = new MediaDownloader(
                ytDlpPath: ytDlp,
                ffmpegPath: "/usr/bin/ffmpeg",
                outputRoot: Library,
                tempRoot: Temp,
                maxDurationSeconds: maxDurationSeconds,
                maxConcurrency: 1,
                maxPerUser: 1,
                timeoutSeconds: 30,
                enabled: true,
                transcriberPath: transcriber,
                transcriptionEnabled: true,
                transcriptionTimeoutSeconds: 30,
                summarizerPath: summarizer);
        }

        public MediaDownloader Downloader { get; }
        public string Library => Path.Combine(_root, "library");
        public string Temp => Path.Combine(_root, "temp");
        public string CallsLog => Path.Combine(_root, "calls.log");
        public string TranscriberLog => Path.Combine(_root, "transcriber.log");
        public string SummarizerLog => Path.Combine(_root, "summarizer.log");
        public IReadOnlyDictionary<string, object?> LastRow { get; private set; } = new Dictionary<string, object?>();
        public string LastError { get; private set; } = string.Empty;

        public async Task<string> RunAsync(DownloadStartRequest request)
        {
            var ticket = await Downloader.StartAsync(request);
            DownloadStatus? status = null;
            for (var attempt = 0; attempt < 100; attempt++)
            {
                await Task.Delay(100);
                status = await Downloader.GetStatusAsync(ticket.DownloadId);
                if (status.Status is "completed" or "failed" or "cancelled")
                {
                    break;
                }
            }

            LastRow = Downloader.GetSnapshotRows().Single(row => Equals(row["id"], ticket.DownloadId));
            LastError = LastRow["error"]?.ToString() ?? string.Empty;
            return status!.Status;
        }

        public void Dispose()
        {
            Downloader.Dispose();
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
    }
}
