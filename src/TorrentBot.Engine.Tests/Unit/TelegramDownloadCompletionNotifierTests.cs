using TorrentBot.Adapters.Telegram.Sdk;
using TorrentBot.Engine.Jobs;

namespace TorrentBot.Engine.Tests.Unit;

public sealed class TelegramDownloadCompletionNotifierTests
{
    [Fact]
    public async Task Storyboard_image_is_sent_as_a_lossless_document()
    {
        var path = Path.Combine(Path.GetTempPath(), $"homelynx-storyboard-{Guid.NewGuid():N}.png");
        await File.WriteAllBytesAsync(path, new byte[128]);
        try
        {
            var messenger = new RecordingTelegramMessenger();
            new TelegramDownloadCompletionNotifier(messenger).Notify(
                new DownloadCompletedEvent("job", "storyboard", "media", "user", "42", path, "storyboard"));

            for (var attempt = 0; attempt < 20 && messenger.Documents.Count == 0; attempt++)
                await Task.Delay(10);

            var document = Assert.Single(messenger.Documents);
            Assert.EndsWith(".png", document.FileName, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(messenger.Photos);
            Assert.Empty(messenger.Videos);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Summary_follows_the_subtitles_as_text()
    {
        var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"homelynx-summary-{Guid.NewGuid():N}"));
        var subtitles = Path.Combine(directory.FullName, "vod.en.srt");
        var summary = Path.Combine(directory.FullName, "vod.en.summary.txt");
        await File.WriteAllTextAsync(subtitles, "1\n00:00:00,000 --> 00:00:01,000\nhi\n");
        await File.WriteAllTextAsync(summary, "Krótko o VOD-zie.\n\n[0:12:00] Najważniejszy moment.\n");
        try
        {
            var messenger = new RecordingTelegramMessenger();
            new TelegramDownloadCompletionNotifier(messenger).Notify(
                new DownloadCompletedEvent("job", "vod", "media", "user", "42", subtitles, "subtitles", summary));

            for (var attempt = 0; attempt < 50 && messenger.Sent.Count == 0; attempt++)
                await Task.Delay(10);

            Assert.Single(messenger.Documents);
            var text = Assert.Single(messenger.Sent).Text;
            Assert.StartsWith("Streszczenie:", text, StringComparison.Ordinal);
            Assert.Contains("[0:12:00] Najważniejszy moment.", text, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(directory.FullName, recursive: true);
        }
    }

    [Fact]
    public async Task Missing_summary_is_explained()
    {
        var path = Path.Combine(Path.GetTempPath(), $"homelynx-summary-{Guid.NewGuid():N}.srt");
        await File.WriteAllTextAsync(path, "1\n00:00:00,000 --> 00:00:01,000\nhi\n");
        try
        {
            var messenger = new RecordingTelegramMessenger();
            new TelegramDownloadCompletionNotifier(messenger).Notify(
                new DownloadCompletedEvent("job", "vod", "media", "user", "42", path, "subtitles", SummaryError: "limit"));

            for (var attempt = 0; attempt < 50 && messenger.Sent.Count == 0; attempt++)
                await Task.Delay(10);

            Assert.Equal("Brak streszczenia: limit", Assert.Single(messenger.Sent).Text);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Long_summary_is_split_at_line_breaks_under_the_limit()
    {
        var text = string.Join('\n', Enumerable.Range(0, 300).Select(i => $"[0:{i / 60:00}:{i % 60:00}] linia numer {i}"));

        var parts = TelegramDownloadCompletionNotifier.SplitMessage(text, 1000).ToList();

        Assert.True(parts.Count > 1);
        Assert.All(parts, part => Assert.True(part.Length <= 1000));
        Assert.All(parts, part => Assert.StartsWith("[", part, StringComparison.Ordinal));
        Assert.Equal(text, string.Join('\n', parts));
    }

    [Fact]
    public async Task Media_with_problematic_filename_is_sent_with_safe_filename()
    {
        var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"homelynx-notifier-{Guid.NewGuid():N}"));
        var path = Path.Combine(directory.FullName, "\"Cat #Shorts シ゚viral [360].mp4");
        await File.WriteAllBytesAsync(path, new byte[32]);
        try
        {
            var messenger = new RecordingTelegramMessenger();
            new TelegramDownloadCompletionNotifier(messenger).Notify(
                new DownloadCompletedEvent("job", "clip", "media", "user", "42", path, "mp4"));

            for (var attempt = 0; attempt < 20 && messenger.Videos.Count == 0; attempt++)
                await Task.Delay(10);

            var video = Assert.Single(messenger.Videos);
            Assert.Equal("Cat #Shorts __viral [360].mp4", video.FileName);
            Assert.DoesNotContain('"', video.FileName);
            Assert.DoesNotContain('シ', video.FileName);
        }
        finally
        {
            Directory.Delete(directory.FullName, recursive: true);
        }
    }

    [Fact]
    public async Task Oversized_media_sends_explanation_instead_of_silent_failure()
    {
        var path = Path.Combine(Path.GetTempPath(), $"homelynx-notifier-{Guid.NewGuid():N}.mp4");
        await File.WriteAllBytesAsync(path, new byte[1024]);
        try
        {
            var messenger = new RecordingTelegramMessenger();
            new TelegramDownloadCompletionNotifier(messenger, maxBytes: 100).Notify(
                new DownloadCompletedEvent("job", "clip", "media", "user", "42", path, "mp4"));

            for (var attempt = 0; attempt < 20 && messenger.Sent.Count == 0; attempt++)
            {
                await Task.Delay(10);
            }

            var message = Assert.Single(messenger.Sent);
            Assert.Contains("przekracza limit Telegrama", message.Text, StringComparison.Ordinal);
            Assert.Contains(path, message.Text, StringComparison.Ordinal);
            Assert.Empty(messenger.Videos);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
