using TorrentBot.Engine.Jobs;
using TorrentBot.Engine.Notifications;
using System.Text;

namespace TorrentBot.Adapters.Telegram.Sdk;

public sealed class TelegramDownloadCompletionNotifier : IDownloadCompletionNotifier
{
    private readonly ITelegramMessenger _messenger;
    private readonly long _maxBytes;

    public TelegramDownloadCompletionNotifier(ITelegramMessenger messenger, long? maxBytes = null)
    {
        _messenger = messenger;
        _maxBytes = maxBytes
            ?? (long.TryParse(Environment.GetEnvironmentVariable("MEDIA_TELEGRAM_MAX_BYTES"), out var configured)
                ? configured
                : 47_185_920);
    }

    public void Notify(DownloadCompletedEvent completedEvent)
    {
        if (!long.TryParse(completedEvent.ChatId, out var chatId)
            || string.IsNullOrWhiteSpace(completedEvent.ArtifactPath)
            || !File.Exists(completedEvent.ArtifactPath))
        {
            return;
        }

        _ = SendAsync(chatId, completedEvent, CancellationToken.None);
    }

    private async Task SendAsync(long chatId, DownloadCompletedEvent completedEvent, CancellationToken ct)
    {
        await SendArtifactAsync(chatId, completedEvent, ct).ConfigureAwait(false);
        await SendSummaryAsync(chatId, completedEvent, ct).ConfigureAwait(false);
    }

    /// <summary>Sends the requested summary of the subtitles, or why it is missing, as plain text messages.</summary>
    private async Task SendSummaryAsync(long chatId, DownloadCompletedEvent completedEvent, CancellationToken ct)
    {
        try
        {
            string text;
            if (!string.IsNullOrWhiteSpace(completedEvent.SummaryPath) && File.Exists(completedEvent.SummaryPath))
            {
                text = $"Streszczenie:\n\n{(await File.ReadAllTextAsync(completedEvent.SummaryPath, ct).ConfigureAwait(false)).Trim()}";
            }
            else if (!string.IsNullOrWhiteSpace(completedEvent.SummaryError))
            {
                text = $"Brak streszczenia: {completedEvent.SummaryError}";
            }
            else
            {
                return;
            }

            foreach (var part in SplitMessage(text, TelegramTextLimit))
            {
                await _messenger.SendTextAsync(chatId, part, ct: ct).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Console.Error.WriteLine($"telegram-download-notification summary-failed path={completedEvent.SummaryPath} type={exception.GetType().Name}: {exception.Message}");
        }
    }

    private const int TelegramTextLimit = 4000;

    /// <summary>Splits text into messages under Telegram's limit, at line breaks where possible.</summary>
    public static IEnumerable<string> SplitMessage(string text, int limit)
    {
        var rest = text.Trim();
        while (rest.Length > limit)
        {
            var cut = rest.LastIndexOf('\n', limit - 1);
            if (cut < limit / 2)
            {
                cut = rest.LastIndexOf(' ', limit - 1);
            }
            if (cut <= 0)
            {
                cut = limit;
            }
            yield return rest[..cut].TrimEnd();
            rest = rest[cut..].TrimStart();
        }
        if (rest.Length > 0)
        {
            yield return rest;
        }
    }

    private async Task SendArtifactAsync(long chatId, DownloadCompletedEvent completedEvent, CancellationToken ct)
    {
        try
        {
            var path = completedEvent.ArtifactPath!;
            var size = new FileInfo(path).Length;
            if (_maxBytes > 0 && size > _maxBytes)
            {
                await _messenger.SendTextAsync(
                    chatId,
                    $"Pobieranie zakończone, ale plik ma {FormatBytes(size)} i przekracza limit Telegrama {FormatBytes(_maxBytes)}. Plik pozostaje zapisany w bibliotece mediów: {path}",
                    ct: ct).ConfigureAwait(false);
                return;
            }

            var fileName = MakeTelegramFileName(path);
            var extension = Path.GetExtension(path);
            var isImage = extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".png", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".webp", StringComparison.OrdinalIgnoreCase);
            var isArchive = extension.Equals(".zip", StringComparison.OrdinalIgnoreCase);
            if (isImage || isArchive || string.Equals(completedEvent.MediaFormat, "storyboard", StringComparison.OrdinalIgnoreCase))
            {
                if (isImage)
                {
                    // Telegram recompresses files sent through SendPhoto. A
                    // storyboard is intentionally delivered as a document so
                    // PNG/JPEG/WebP bytes and their original resolution remain
                    // untouched.
                    await using var stream = File.OpenRead(path);
                    await _messenger.SendDocumentAsync(chatId, stream, fileName, ct).ConfigureAwait(false);
                }
                else
                {
                    await using var stream = File.OpenRead(path);
                    await _messenger.SendDocumentAsync(chatId, stream, fileName, ct).ConfigureAwait(false);
                }
                Console.WriteLine($"telegram-download-notification sent type=document declaredFormat={completedEvent.MediaFormat ?? "unknown"} extension={extension} file={fileName} bytes={size}");
            }
            else if (string.Equals(completedEvent.MediaFormat, "mp3", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase))
            {
                await using var stream = File.OpenRead(path);
                await _messenger.SendAudioAsync(chatId, stream, fileName, ct).ConfigureAwait(false);
            }
            else if (string.Equals(completedEvent.MediaFormat, "subtitles", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".srt", StringComparison.OrdinalIgnoreCase))
            {
                await using var stream = File.OpenRead(path);
                await _messenger.SendDocumentAsync(chatId, stream, fileName, ct).ConfigureAwait(false);
            }
            else
            {
                try
                {
                    await using var stream = File.OpenRead(path);
                    await _messenger.SendVideoAsync(chatId, stream, fileName, ct).ConfigureAwait(false);
                    Console.WriteLine($"telegram-download-notification sent type=video declaredFormat={completedEvent.MediaFormat ?? "unknown"} extension={extension} file={fileName} bytes={size}");
                }
                catch (Exception videoException) when (videoException is not OperationCanceledException)
                {
                    Console.Error.WriteLine($"telegram-download-notification video-send-failed path={path} type={videoException.GetType().Name}: {videoException.Message}; retrying-as-document");
                    await using var stream = File.OpenRead(path);
                    await _messenger.SendDocumentAsync(chatId, stream, fileName, ct).ConfigureAwait(false);
                }
            }
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"telegram-download-notification failed path={completedEvent.ArtifactPath} type={exception.GetType().Name}: {exception.Message}");
            try
            {
                await _messenger.SendTextAsync(
                    chatId,
                    $"Pobieranie zakończone, ale nie udało się wysłać pliku do Telegrama. Plik pozostaje zapisany w bibliotece mediów: {completedEvent.ArtifactPath}",
                    ct: CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // There is no further notification channel available.
            }
        }
    }

    private static string FormatBytes(long bytes) =>
        bytes >= 1024 * 1024
            ? $"{bytes / 1024d / 1024d:0.0} MB"
            : $"{bytes / 1024d:0.0} KB";

    private static string MakeTelegramFileName(string path)
    {
        var original = Path.GetFileName(path).Trim().Trim('"', '\'');
        var extension = Path.GetExtension(original);
        var stem = extension.Length == 0
            ? original
            : original[..^extension.Length];
        var builder = new StringBuilder(stem.Length);

        foreach (var character in stem.Normalize(NormalizationForm.FormKD))
        {
            if (character <= 0x7f
                && !char.IsControl(character)
                && character is not '"'
                && character is not '\''
                && character is not '\\'
                && character is not '/')
            {
                builder.Append(character);
            }
            else
            {
                builder.Append('_');
            }
        }

        var safeStem = builder.ToString().Trim().TrimEnd('.', ' ');
        if (string.IsNullOrWhiteSpace(safeStem))
            safeStem = "media";

        return $"{safeStem}{extension.ToLowerInvariant()}";
    }
}
