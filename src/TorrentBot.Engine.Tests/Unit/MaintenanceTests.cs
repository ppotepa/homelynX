using TorrentBot.Engine;
using TorrentBot.Integrations.Fakes;
using TorrentBot.Integrations.Models;
using TorrentBot.Plugins.Downloads;
using TorrentBot.Plugins.Downloads.Downloaders;
using TorrentBot.Plugins.Downloads.Maintenance;

namespace TorrentBot.Engine.Tests.Unit;

public sealed class MaintenanceTests
{
    [Fact]
    public void Cleanup_preview_is_limited_to_allowlisted_roots()
    {
        var root = CreateTempDirectory();
        try
        {
            var incomplete = Path.Combine(root, "incomplete");
            var media = Path.Combine(root, "media");
            Directory.CreateDirectory(incomplete);
            Directory.CreateDirectory(media);
            File.WriteAllText(Path.Combine(incomplete, "partial.part"), "partial");
            File.WriteAllText(Path.Combine(media, "keep.mp4"), "media");

            using var downloader = new MediaDownloader(
                outputRoot: media,
                tempRoot: incomplete,
                enabled: false);
            var service = new MaintenanceService(
                new DownloaderRegistry([downloader]),
                downloadRoot: root,
                mediaTempRoot: incomplete,
                failedRoot: Path.Combine(root, "failed"),
                mediaRoot: media,
                cacheRoots: [Path.Combine(root, "cache")]);

            var plan = service.Preview("temp");

            var item = Assert.Single(plan.Items);
            Assert.Equal(Path.Combine(incomplete, "partial.part"), item.Path);
            Assert.DoesNotContain(plan.Items, item => item.Path.EndsWith("keep.mp4", StringComparison.Ordinal));
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void Cleanup_apply_does_not_delete_a_file_changed_after_preview()
    {
        var root = CreateTempDirectory();
        try
        {
            var incomplete = Path.Combine(root, "incomplete");
            Directory.CreateDirectory(incomplete);
            var path = Path.Combine(incomplete, "partial.part");
            File.WriteAllText(path, "before");

            using var downloader = new MediaDownloader(outputRoot: root, tempRoot: incomplete, enabled: false);
            var service = new MaintenanceService(
                new DownloaderRegistry([downloader]),
                downloadRoot: root,
                mediaTempRoot: incomplete,
                failedRoot: Path.Combine(root, "failed"),
                mediaRoot: Path.Combine(root, "media"),
                cacheRoots: []);
            var plan = service.Preview("temp");
            File.AppendAllText(path, "changed");

            var result = service.Apply(plan);

            Assert.Equal(0, result.Deleted);
            Assert.Equal(1, result.Skipped);
            Assert.True(File.Exists(path));
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public async Task Cleanup_preview_protects_qbittorrent_payload_and_save_path()
    {
        var root = CreateTempDirectory();
        try
        {
            var incomplete = Path.Combine(root, "incomplete");
            Directory.CreateDirectory(incomplete);
            var payload = Path.Combine(incomplete, "active");
            Directory.CreateDirectory(payload);
            var payloadFile = Path.Combine(payload, "movie.mkv");
            File.WriteAllText(payloadFile, "active torrent payload");
            var orphan = Path.Combine(incomplete, "orphan.part");
            File.WriteAllText(orphan, "orphan");

            var qBittorrent = new FakeQBittorrentClient();
            await qBittorrent.AddTorrentAsync(new AddTorrentRequest(
                "magnet:?xt=urn:btih:active&dn=active",
                incomplete));
            using var downloader = new MediaDownloader(outputRoot: root, tempRoot: Path.Combine(root, "media-temp"), enabled: false);
            var service = new MaintenanceService(
                new DownloaderRegistry([downloader]),
                downloadRoot: root,
                mediaTempRoot: Path.Combine(root, "media-temp"),
                failedRoot: Path.Combine(root, "failed"),
                mediaRoot: Path.Combine(root, "media"),
                cacheRoots: [],
                qBittorrent: qBittorrent);

            var plan = await service.PreviewAsync("incomplete");

            Assert.DoesNotContain(plan.Items, item => string.Equals(item.Path, payloadFile, StringComparison.Ordinal));
            Assert.Contains(plan.Items, item => string.Equals(item.Path, orphan, StringComparison.Ordinal));
            Assert.Contains(plan.ProtectedRoots, path => string.Equals(path, payload, StringComparison.Ordinal));
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Theory]
    [InlineData("/orphans", null, "orphaned")]
    [InlineData("/orphans", "apply confirm", "orphaned")]
    [InlineData("/clear_all", null, "all")]
    [InlineData("/delete_failed", null, "failed")]
    [InlineData("/delete_incomplete", "apply confirm", "incomplete")]
    [InlineData("/clear_cache", null, "cache")]
    public void Routing_maps_orphan_cleanup_to_safe_scope(string command, string? remainder, string expectedScope)
    {
        var parameters = SlashCommandRouting.ParseParameters(command, remainder);

        Assert.NotNull(parameters);
        Assert.Equal(expectedScope, parameters!["scope"]);
    }

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"torrentbot-maintenance-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteTempDirectory(string path)
    {
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
    }
}
