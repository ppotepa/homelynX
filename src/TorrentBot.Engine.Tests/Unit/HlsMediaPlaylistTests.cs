using TorrentBot.Plugins.Downloads.Downloaders;

namespace TorrentBot.Engine.Tests.Unit;

public sealed class HlsMediaPlaylistTests
{
    private static readonly Uri PlaylistUri = new("https://cdn.example.com/vod/audio_only/index-dvr.m3u8");

    // Shape of a Twitch audio-only VOD playlist while the broadcast is running:
    // EVENT type, no #EXT-X-ENDLIST, relative segment names, muted segments.
    private const string TwitchEventPlaylist = """
        #EXTM3U
        #EXT-X-VERSION:3
        #EXT-X-TARGETDURATION:10
        #EXT-X-PLAYLIST-TYPE:EVENT
        #EXT-X-MEDIA-SEQUENCE:0
        #EXT-X-TWITCH-ELAPSED-SECS:0.000
        #EXT-X-PROGRAM-DATE-TIME:2026-12-16T20:09:26.316Z
        #EXTINF:10.000,
        0.ts
        #EXTINF:10.000,
        1-muted.ts
        #EXTINF:10.000,
        2.ts
        #EXTINF:10.000,
        3.ts
        #EXTINF:6.081,
        4.ts
        """;

    [Fact]
    public void Parse_places_segments_on_the_source_timeline()
    {
        var playlist = HlsMediaPlaylist.Parse(TwitchEventPlaylist, PlaylistUri);

        Assert.Null(playlist.UnsupportedReason);
        Assert.False(playlist.HasEndList);
        Assert.Equal(5, playlist.Segments.Count);
        Assert.Equal(new Uri("https://cdn.example.com/vod/audio_only/1-muted.ts"), playlist.Segments[1].Uri);
        Assert.Equal(40, playlist.Segments[4].StartSeconds, precision: 3);
        Assert.Equal(46.081, playlist.Segments[4].EndSeconds, precision: 3);
    }

    [Fact]
    public void Select_returns_only_segments_overlapping_the_clip()
    {
        var playlist = HlsMediaPlaylist.Parse(TwitchEventPlaylist, PlaylistUri);

        var selected = playlist.Select(TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30));

        Assert.Equal(["1-muted.ts", "2.ts"], selected.Select(segment => segment.Uri.Segments[^1]));
        Assert.Equal(10, selected[0].StartSeconds, precision: 3);
    }

    [Fact]
    public void Select_without_range_returns_the_whole_recording()
    {
        var playlist = HlsMediaPlaylist.Parse(TwitchEventPlaylist + "\n#EXT-X-ENDLIST\n", PlaylistUri);

        Assert.True(playlist.HasEndList);
        Assert.Equal(5, playlist.Select(null, null).Count);
    }

    [Fact]
    public void Parse_keeps_fragmented_mp4_initialization_segment()
    {
        var playlist = HlsMediaPlaylist.Parse("""
            #EXTM3U
            #EXT-X-MAP:URI="init.mp4"
            #EXTINF:4.0,
            seg1.m4s
            #EXT-X-ENDLIST
            """, PlaylistUri);

        Assert.Null(playlist.UnsupportedReason);
        Assert.Equal(new Uri("https://cdn.example.com/vod/audio_only/init.mp4"), playlist.InitializationSegment);
    }

    [Theory]
    [InlineData("#EXTM3U\n#EXT-X-KEY:METHOD=AES-128,URI=\"key\"\n#EXTINF:4.0,\na.ts\n", "encrypted segments")]
    [InlineData("#EXTM3U\n#EXTINF:4.0,\n#EXT-X-BYTERANGE:100@0\na.ts\n", "byte-range segments")]
    [InlineData("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1\nlow.m3u8\n", "master playlist")]
    [InlineData("#EXTM3U\n#EXT-X-ENDLIST\n", "no segments")]
    public void Parse_reports_playlists_that_need_yt_dlp(string text, string reason)
    {
        Assert.Equal(reason, HlsMediaPlaylist.Parse(text, PlaylistUri).UnsupportedReason);
    }

    [Fact]
    public void Parse_allows_unencrypted_key_tag()
    {
        var playlist = HlsMediaPlaylist.Parse("#EXTM3U\n#EXT-X-KEY:METHOD=NONE\n#EXTINF:4.0,\na.ts\n", PlaylistUri);

        Assert.Null(playlist.UnsupportedReason);
    }

    [Theory]
    [InlineData("https://www.twitch.tv/videos/2960619702", true)]
    [InlineData("https://twitch.tv/videos/2960619702/", true)]
    [InlineData("https://www.twitch.tv/steadfastsc/video/2960619702", true)]
    [InlineData("https://m.twitch.tv/steadfastsc/v/2960619702", true)]
    [InlineData("https://www.twitch.tv/steadfastsc", false)]
    [InlineData("https://clips.twitch.tv/SomeClipSlug", false)]
    [InlineData("https://www.youtube.com/watch?v=abc", false)]
    [InlineData("https://nottwitch.tv/videos/1", false)]
    public void IsTwitchVodUrl_matches_only_vod_pages(string url, bool expected)
    {
        Assert.Equal(expected, MediaDownloader.IsTwitchVodUrl(url));
    }
}
