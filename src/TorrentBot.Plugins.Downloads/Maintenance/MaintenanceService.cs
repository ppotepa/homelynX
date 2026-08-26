using System.Security.Cryptography;
using TorrentBot.Integrations.Interfaces;
using TorrentBot.Plugins.Downloads.Downloaders;

namespace TorrentBot.Plugins.Downloads.Maintenance;

public sealed record CleanupItem(string Path, long SizeBytes, DateTimeOffset LastWriteUtc);

public sealed record CleanupPlan(
    string Scope,
    IReadOnlyList<CleanupItem> Items,
    IReadOnlyList<string> Roots,
    DateTimeOffset CreatedAtUtc,
    IReadOnlyList<string> ProtectedRoots)
{
    public long TotalBytes => Items.Sum(item => item.SizeBytes);
}

public sealed record CleanupResult(
    string Scope,
    int Deleted,
    long DeletedBytes,
    int Skipped,
    IReadOnlyList<string> Errors);

public sealed record CancelAllResult(
    string Scope,
    int MediaCancelled,
    int TorrentsCancelled,
    IReadOnlyList<string> Errors)
{
    public int TotalCancelled => MediaCancelled + TorrentsCancelled;
}

public sealed record DuplicateGroup(long SizeBytes, IReadOnlyList<string> Paths)
{
    public long WastedBytes => SizeBytes * Math.Max(0, Paths.Count - 1);
}

public sealed class MaintenanceService
{
    private readonly DownloaderRegistry _registry;
    private readonly IQBittorrentClient? _qBittorrent;
    private readonly string _downloadRoot;
    private readonly string _mediaTempRoot;
    private readonly string _failedRoot;
    private readonly string _mediaRoot;
    private readonly IReadOnlyList<string> _cacheRoots;

    public MaintenanceService(
        DownloaderRegistry registry,
        string? downloadRoot = null,
        string? mediaTempRoot = null,
        string? failedRoot = null,
        string? mediaRoot = null,
        IEnumerable<string>? cacheRoots = null,
        IQBittorrentClient? qBittorrent = null)
    {
        _registry = registry;
        _qBittorrent = qBittorrent;
        _downloadRoot = FullPath(downloadRoot ?? Environment.GetEnvironmentVariable("DOWNLOAD_PATH") ?? "/downloads");
        _mediaTempRoot = FullPath(mediaTempRoot
            ?? Environment.GetEnvironmentVariable("MEDIA_DOWNLOAD_TEMP_DIR")
            ?? Path.Combine(_downloadRoot, "incomplete", "media"));
        _failedRoot = FullPath(failedRoot ?? Path.Combine(_downloadRoot, "failed"));
        _mediaRoot = FullPath(mediaRoot ?? Environment.GetEnvironmentVariable("MEDIA_LIBRARY_PATH") ?? "/media");
        _cacheRoots = (cacheRoots ??
        [
            Environment.GetEnvironmentVariable("TORRENTBOT_MAP_TILE_CACHE") ?? "/data/tools/map-tiles",
            "/tmp/homelynx"
        ])
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(FullPath)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    public CleanupPlan Preview(string scope = "all", TimeSpan? olderThan = null)
        => PreviewAsync(scope, olderThan).GetAwaiter().GetResult();

    public async Task<CleanupPlan> PreviewAsync(
        string scope = "all",
        TimeSpan? olderThan = null,
        CancellationToken ct = default)
    {
        var roots = ResolveRoots(scope);
        var protectedRoots = await GetProtectedTorrentRootsAsync(ct).ConfigureAwait(false);
        var cutoff = olderThan.HasValue ? DateTimeOffset.UtcNow - olderThan.Value : (DateTimeOffset?)null;
        var items = roots
            .SelectMany(root => EnumerateFiles(root, cutoff, protectedRoots))
            .GroupBy(item => item.Path, StringComparer.Ordinal)
            .Select(group => group.First())
            .OrderBy(item => item.Path, StringComparer.Ordinal)
            .ToList();

        return new CleanupPlan(NormalizeScope(scope), items, roots, DateTimeOffset.UtcNow, protectedRoots);
    }

    public CleanupResult Apply(CleanupPlan plan)
        => ApplyAsync(plan).GetAwaiter().GetResult();

    public async Task<CleanupResult> ApplyAsync(CleanupPlan plan, CancellationToken ct = default)
    {
        var protectedRoots = plan.ProtectedRoots
            .Concat(await GetProtectedTorrentRootsAsync(ct).ConfigureAwait(false))
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(FullPath)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var deleted = 0;
        long deletedBytes = 0;
        var skipped = 0;
        var errors = new List<string>();

        foreach (var item in plan.Items)
        {
            ct.ThrowIfCancellationRequested();
            if (!IsAllowedPath(item.Path, plan.Roots)
                || IsProtectedPath(item.Path, protectedRoots)
                || !File.Exists(item.Path)
                || IsReparsePoint(item.Path))
            {
                skipped++;
                continue;
            }

            try
            {
                var info = new FileInfo(item.Path);
                if (info.Length != item.SizeBytes)
                {
                    skipped++;
                    continue;
                }

                File.Delete(item.Path);
                deleted++;
                deletedBytes += item.SizeBytes;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                errors.Add($"{item.Path}: {exception.Message}");
            }
        }

        return new CleanupResult(plan.Scope, deleted, deletedBytes, skipped, errors);
    }

    public async Task<CancelAllResult> CancelAllAsync(string scope = "all", CancellationToken ct = default)
    {
        var normalized = NormalizeCancelScope(scope);
        var mediaCancelled = 0;
        var torrentCancelled = 0;
        var errors = new List<string>();

        if (normalized is "all" or "media"
            && _registry.Get("media") is MediaDownloader media)
        {
            try
            {
                mediaCancelled = await media.CancelAllAsync(ct).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or InvalidOperationException)
            {
                errors.Add($"media: {exception.Message}");
            }
        }

        if (normalized is "all" or "torrents"
            && _registry.Get("torrent") is TorrentDownloader torrents)
        {
            try
            {
                torrentCancelled = await torrents.CancelAllAsync(ct).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or InvalidOperationException)
            {
                errors.Add($"torrents: {exception.Message}");
            }
        }

        return new CancelAllResult(normalized, mediaCancelled, torrentCancelled, errors);
    }

    public int ClearHistory() =>
        _registry.Get("media") is MediaDownloader media ? media.ClearHistory() : 0;

    public async Task<IReadOnlyList<DuplicateGroup>> FindDuplicatesAsync(CancellationToken ct = default)
    {
        if (!Directory.Exists(_mediaRoot))
            return [];

        var files = EnumerateFilesSafely(_mediaRoot)
            .Where(path => !IsReparsePoint(path))
            .Select(TryGetFileInfo)
            .Where(info => info is not null)
            .Select(info => info!)
            .Where(info => info.Length > 0 && IsMediaExtension(info.Extension))
            .GroupBy(info => info.Length)
            .Where(group => group.Count() > 1)
            .SelectMany(group => group.Take(100))
            .Take(5000)
            .ToList();

        var byHash = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            string hash;
            try
            {
                await using var stream = File.OpenRead(file.FullName);
                hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            if (!byHash.TryGetValue(hash, out var paths))
                byHash[hash] = paths = [];
            paths.Add(FullPath(file.FullName));
        }

        return byHash.Values
            .Where(paths => paths.Count > 1)
            .Select(paths => new DuplicateGroup(TryGetFileInfo(paths[0])?.Length ?? 0, paths))
            .Where(group => group.SizeBytes > 0)
            .OrderByDescending(group => group.WastedBytes)
            .ToList();
    }

    public DiskUsageReport GetDiskUsage()
    {
        var paths = new[]
        {
            (Name: "downloads", Path: _downloadRoot),
            (Name: "media-temp", Path: _mediaTempRoot),
            (Name: "failed", Path: _failedRoot)
        }
        .Concat(_cacheRoots.Select((path, index) => (Name: $"cache-{index + 1}", Path: path)))
        .DistinctBy(item => item.Path, StringComparer.Ordinal)
        .Select(item => new DiskUsageEntry(item.Name, item.Path, DirectoryBytes(item.Path)))
        .ToList();

        var drive = new DriveInfo(Path.GetPathRoot(_downloadRoot) ?? Path.DirectorySeparatorChar.ToString());
        return new DiskUsageReport(
            paths,
            drive.TotalSize,
            drive.AvailableFreeSpace,
            DateTimeOffset.UtcNow);
    }

    private IReadOnlyList<string> ResolveRoots(string scope)
    {
        return NormalizeScope(scope) switch
        {
            "temp" => [_mediaTempRoot],
            "incomplete" => [FullPath(Path.Combine(_downloadRoot, "incomplete"))],
            "failed" => [_failedRoot],
            "cache" => _cacheRoots,
            "orphaned" => [FullPath(Path.Combine(_downloadRoot, "incomplete"))],
            "all" => [_mediaTempRoot, FullPath(Path.Combine(_downloadRoot, "incomplete")), _failedRoot, .. _cacheRoots],
            _ => throw new ArgumentException("Zakres musi być jednym z: temp, incomplete, failed, cache, orphaned, all.", nameof(scope))
        };
    }

    private IEnumerable<CleanupItem> EnumerateFiles(
        string root,
        DateTimeOffset? cutoff,
        IReadOnlyList<string>? protectedRoots = null,
        bool excludeActive = true)
    {
        foreach (var path in EnumerateFilesSafely(root))
        {
            if (IsReparsePoint(path))
                continue;
            if (IsProtectedPath(path, protectedRoots ?? []))
                continue;
            if (excludeActive && IsActiveMediaPath(path))
                continue;

            FileInfo info;
            try
            {
                info = new FileInfo(path);
                if (cutoff.HasValue && info.LastWriteTimeUtc > cutoff.Value.UtcDateTime)
                    continue;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            yield return new CleanupItem(FullPath(path), info.Length, info.LastWriteTimeUtc);
        }
    }

    private bool IsAllowedPath(string path, IReadOnlyList<string> roots) =>
        roots.Any(root => IsSameOrWithinRoot(path, root));

    private static bool IsWithinRoot(string path, string root)
        => IsSameOrWithinRoot(path, root) && !FullPath(path).Equals(FullPath(root), StringComparison.Ordinal);

    private static bool IsSameOrWithinRoot(string path, string root)
    {
        var fullPath = FullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var fullRoot = FullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return fullPath.Equals(fullRoot, StringComparison.Ordinal)
            || fullPath.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private long DirectoryBytes(string path)
    {
        long total = 0;
        foreach (var item in EnumerateFiles(path, null, excludeActive: false))
            total = checked(total + item.SizeBytes);
        return total;
    }

    private static bool IsReparsePoint(string path) =>
        TryGetAttributes(path).HasFlag(FileAttributes.ReparsePoint);

    private bool IsActiveMediaPath(string path) =>
        _registry.Get("media") is MediaDownloader media
        && media.GetActiveTemporaryDirectories().Any(root => IsSameOrWithinRoot(path, root));

    private static bool IsProtectedPath(string path, IReadOnlyList<string> protectedRoots) =>
        protectedRoots.Any(root => IsSameOrWithinRoot(path, root));

    private async Task<IReadOnlyList<string>> GetProtectedTorrentRootsAsync(CancellationToken ct)
    {
        if (_qBittorrent is null)
            return [];

        var torrents = await _qBittorrent.ListTorrentsAsync(ct).ConfigureAwait(false);
        return torrents
            .Select(torrent => string.IsNullOrWhiteSpace(torrent.ContentPath)
                ? torrent.SavePath
                : torrent.ContentPath)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(FullPath)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    private static IEnumerable<string> EnumerateFilesSafely(string root)
    {
        if (!Directory.Exists(root) || IsReparsePoint(root))
            yield break;

        var pending = new Stack<string>();
        pending.Push(FullPath(root));
        while (pending.Count > 0)
        {
            var current = pending.Pop();

            string[] directories;
            try
            {
                directories = Directory.GetDirectories(current);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var directory in directories)
            {
                if (!IsReparsePoint(directory))
                    pending.Push(directory);
            }

            string[] files;
            try
            {
                files = Directory.GetFiles(current);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var file in files)
                yield return file;
        }
    }

    private static FileInfo? TryGetFileInfo(string path)
    {
        try { return new FileInfo(path); }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static FileAttributes TryGetAttributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (IOException) { return FileAttributes.ReparsePoint; }
        catch (UnauthorizedAccessException) { return FileAttributes.ReparsePoint; }
    }

    private static bool IsMediaExtension(string extension) =>
        extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".mkv", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".webm", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".flac", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".avi", StringComparison.OrdinalIgnoreCase);

    private static string FullPath(string path) => Path.GetFullPath(path);

    private static string NormalizeScope(string scope) =>
        string.IsNullOrWhiteSpace(scope) ? "all" : scope.Trim().ToLowerInvariant() switch
        {
            "temporary" => "temp",
            "tmp" => "temp",
            "downloads" => "incomplete",
            "orphan" => "orphaned",
            "orphans" => "orphaned",
            _ => scope.Trim().ToLowerInvariant()
        };

    private static string NormalizeCancelScope(string scope) =>
        string.IsNullOrWhiteSpace(scope) ? "all" : scope.Trim().ToLowerInvariant() switch
        {
            "torrent" => "torrents",
            "media" => "media",
            "torrents" => "torrents",
            "all" => "all",
            _ => throw new ArgumentException("Zakres musi być jednym z: media, torrents, all.", nameof(scope))
        };
}

public sealed record DiskUsageEntry(string Name, string Path, long UsedBytes);

public sealed record DiskUsageReport(
    IReadOnlyList<DiskUsageEntry> Paths,
    long TotalBytes,
    long AvailableBytes,
    DateTimeOffset GeneratedAtUtc);
