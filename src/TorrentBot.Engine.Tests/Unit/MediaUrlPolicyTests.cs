using TorrentBot.Plugins.Downloads;

namespace TorrentBot.Engine.Tests.Unit;

public sealed class MediaUrlPolicyTests
{
    [Theory]
    [InlineData("https://www.youtube.com/watch?v=test", true)]
    [InlineData("https://example.video/watch/test", true)]
    [InlineData("http://192.168.1.10/video", false)]
    [InlineData("http://localhost/video", false)]
    [InlineData("file:///tmp/video.mp4", false)]
    [InlineData("https://user:password@example.com/video", false)]
    public void Public_media_url_policy_has_a_safe_generic_boundary(string value, bool expected)
    {
        Assert.Equal(expected, MediaUrlPolicy.IsPublicHttpUrl(value));
    }

    [Theory]
    [InlineData("https://example.com/video.mp4", false)]
    [InlineData("https://example.com/file.torrent", true)]
    [InlineData("https://jackett.example.com/dl/abc", true)]
    [InlineData("https://example.com/download?file=movie.torrent", true)]
    public void Torrent_urls_are_not_routed_to_yt_dlp(string value, bool expected)
    {
        Assert.Equal(expected, MediaUrlPolicy.IsLikelyTorrentUrl(value));
    }
}
