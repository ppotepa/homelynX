namespace TorrentBot.Plugins.Downloads;

public interface IDownloader
{
    string Type { get; }
    string DisplayName { get; }

    Task<DownloadSearchResults> SearchAsync(DownloadSearchRequest request, CancellationToken ct = default);
    Task<DownloadTicket> StartAsync(DownloadStartRequest request, CancellationToken ct = default);
    Task<DownloadStatus> GetStatusAsync(string downloadId, CancellationToken ct = default);
    Task PauseAsync(string downloadId, CancellationToken ct = default);
    Task ResumeAsync(string downloadId, CancellationToken ct = default);
    Task CancelAsync(string downloadId, CancellationToken ct = default);
}

public sealed record DownloadSearchRequest(string Query, string? Provider = null);

public sealed record DownloadSearchResult(
    string Id,
    string Name,
    string Provider,
    long SizeBytes,
    int Seeders,
    string? MagnetUri,
    string? Url);

public sealed record DownloadSearchResults(IReadOnlyList<DownloadSearchResult> Items);

public sealed record DownloadStartRequest(
    string Provider,
    string? Url = null,
    string? Magnet = null,
    string? Query = null,
    int? SearchIndex = null,
    string? Category = null,
    string? SavePath = null,
    string? MediaFormat = null,
    string? MediaQuality = null,
    string? MediaClipStart = null,
    string? MediaClipEnd = null,
    string? MediaSubtitles = null,
    string? StoryboardEvery = null,
    int? StoryboardCount = null,
    int? StoryboardWidth = null,
    int? StoryboardColumns = null,
    string? StoryboardOutput = null,
    string? StoryboardImageFormat = null,
    int? StoryboardImageQuality = null,
    bool? StoryboardTimestamps = null,
    string? OwnerUserId = null);

public sealed record DownloadTicket(string DownloadId, string Provider, string Name);

public sealed record DownloadStatus(
    string DownloadId,
    string Provider,
    string Name,
    string Status,
    double Progress,
    long SizeBytes,
    long DownloadedBytes,
    double DownloadSpeed = 0,
    double UploadSpeed = 0,
    string? Category = null,
    long? EtaSeconds = null);
