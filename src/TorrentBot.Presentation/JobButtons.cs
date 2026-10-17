using TorrentBot.Contracts.Presentation;

namespace TorrentBot.Presentation;

internal static class JobButtons
{
    private const string Prefix = "job-cancel:";

    public static IReadOnlyList<RenderedButton>? For(string? jobId, string text = "Anuluj")
    {
        if (string.IsNullOrWhiteSpace(jobId) || Prefix.Length + jobId.Length > 64)
        {
            return null;
        }

        return [new RenderedButton(text, $"{Prefix}{jobId}")];
    }
}
