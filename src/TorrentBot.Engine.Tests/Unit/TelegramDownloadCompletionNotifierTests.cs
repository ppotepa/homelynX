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
