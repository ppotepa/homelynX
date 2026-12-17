using TorrentBot.Engine;

namespace TorrentBot.Engine.Tests.Unit;

public sealed class SlashCommandRoutingTests
{
    [Theory]
    [InlineData("/download_search", "torrent.search")]
    [InlineData("/list", "system.help")]
    [InlineData("/commands", "system.help")]
    [InlineData("/download_media", "download.start_media")]
    public void ResolveCapabilityOverride_maps_shared_commands(string command, string capability) =>
        Assert.Equal(capability, SlashCommandRouting.ResolveCapabilityOverride(command));

    [Fact]
    public void ParseParameters_download_search_keeps_full_query()
    {
        var parameters = SlashCommandRouting.ParseParameters("/download_search", "ubuntu 22 iso");

        Assert.NotNull(parameters);
        Assert.Equal("ubuntu 22 iso", parameters!["query"]);
    }

    [Fact]
    public void ParseParameters_download_media_parses_format_and_quality()
    {
        var parameters = SlashCommandRouting.ParseParameters(
            "/download_media",
            "https://youtu.be/example mp3 128k");

        Assert.NotNull(parameters);
        Assert.Equal("media", parameters!["provider"]);
        Assert.Equal("mp3", parameters["format"]);
        Assert.Equal("128", parameters["quality"]);
    }

    [Fact]
    public void ParseParameters_download_media_accepts_key_value_options()
    {
        var parameters = SlashCommandRouting.ParseParameters(
            "/download_media",
            "https://youtu.be/example format=mp3 quality=128k clip=00:01,00:03");

        Assert.NotNull(parameters);
        Assert.Equal("mp3", parameters!["format"]);
        Assert.Equal("128", parameters["quality"]);
        Assert.Equal("00:01", parameters["clipStart"]);
        Assert.Equal("00:03", parameters["clipEnd"]);
    }

    [Theory]
    [InlineData("https://youtu.be/example mp4 720 clip 00:22 00:33", "00:22", "00:33")]
    [InlineData("https://youtu.be/example mp4 720 00:22-00:33", "00:22", "00:33")]
    [InlineData("https://youtu.be/example mp4 720 clip(22, 33)", "22", "33")]
    public void ParseParameters_download_media_parses_clip_range(string command, string expectedStart, string expectedEnd)
    {
        var parameters = SlashCommandRouting.ParseParameters("/download_media", command);

        Assert.NotNull(parameters);
        Assert.Equal(expectedStart, parameters!["clipStart"]);
        Assert.Equal(expectedEnd, parameters["clipEnd"]);
    }

    [Fact]
    public void ParseParameters_download_media_parses_standalone_subtitles()
    {
        var parameters = SlashCommandRouting.ParseParameters(
            "/download_media",
            "https://youtu.be/example subtitles en pl auto");

        Assert.NotNull(parameters);
        Assert.Equal("subtitles", parameters!["format"]);
        Assert.Equal("en,pl,auto", parameters["subtitles"]);
    }

    [Theory]
    [InlineData("https://youtu.be/example srt", "subtitles", "all,auto")]
    [InlineData("https://youtu.be/example srt pl", "subtitles", "pl,auto")]
    [InlineData("https://youtu.be/example format=srt", "subtitles", "all,auto")]
    public void ParseParameters_download_media_accepts_srt_alias(
        string command,
        string expectedFormat,
        string expectedLanguages)
    {
        var parameters = SlashCommandRouting.ParseParameters("/download_media", command);

        Assert.NotNull(parameters);
        Assert.Equal(expectedFormat, parameters!["format"]);
        Assert.Equal(expectedLanguages, parameters["subtitles"]);
    }

    [Theory]
    [InlineData("https://www.twitch.tv/videos/2960619702 srt en clip 1:00:00 1:20:00", "en,auto", "1:00:00", "1:20:00")]
    [InlineData("https://www.twitch.tv/videos/2960619702 srt en fast clip 1:00:00 1:20:00", "en,auto,fast", "1:00:00", "1:20:00")]
    [InlineData("https://www.twitch.tv/videos/2960619702 srt fast clip(1:30, 2:00)", "all,auto,fast", "1:30", "2:00")]
    [InlineData("https://www.twitch.tv/videos/2960619702 srt en best clip 1:00:00 1:20:00", "en,auto,best", "1:00:00", "1:20:00")]
    [InlineData("https://www.twitch.tv/videos/2960619702 srt en fast best clip 1:00:00 1:20:00", "en,auto,best", "1:00:00", "1:20:00")]
    public void ParseParameters_srt_with_clip_range_and_fast_transcription(
        string command,
        string expectedSubtitles,
        string expectedStart,
        string expectedEnd)
    {
        var parameters = SlashCommandRouting.ParseParameters("/download_media", command);

        Assert.NotNull(parameters);
        Assert.Equal("subtitles", parameters!["format"]);
        Assert.Equal(expectedSubtitles, parameters["subtitles"]);
        Assert.Equal(expectedStart, parameters["clipStart"]);
        Assert.Equal(expectedEnd, parameters["clipEnd"]);
    }

    [Theory]
    [InlineData("https://www.twitch.tv/videos/2960619702 srt en clip 1:00:00 1:20:00 summary", "subtitles", "en,auto,summary")]
    [InlineData("https://www.twitch.tv/videos/2960619702 streszczenie", "subtitles", "all,auto,summary")]
    [InlineData("https://www.twitch.tv/videos/2960619702 srt en fast tldr", "subtitles", "en,auto,fast,summary")]
    [InlineData("https://youtu.be/example mp4 720 srt en summary", "mp4", "en,auto,summary")]
    public void ParseParameters_summary_requests_subtitles_with_a_summary(string command, string expectedFormat, string expectedSubtitles)
    {
        var parameters = SlashCommandRouting.ParseParameters("/download_media", command);

        Assert.NotNull(parameters);
        Assert.Equal(expectedFormat, parameters!["format"]);
        Assert.Equal(expectedSubtitles, parameters["subtitles"]);
    }

    [Fact]
    public void ParseParameters_download_media_parses_storyboard_options()
    {
        var parameters = SlashCommandRouting.ParseParameters(
            "/download_media",
            "https://youtu.be/example storyboard 1:00 3:00 every=10s quality=1080 width=480 cols=3 subs=pl output=both format=png image_quality=92 timestamps=off");

        Assert.NotNull(parameters);
        Assert.Equal("storyboard", parameters!["format"]);
        Assert.Equal("1:00", parameters["clipStart"]);
        Assert.Equal("3:00", parameters["clipEnd"]);
        Assert.Equal("10s", parameters["every"]);
        Assert.Equal("1080", parameters["quality"]);
        Assert.Equal(480, parameters["width"]);
        Assert.Equal(3, parameters["columns"]);
        Assert.Equal("pl,auto", parameters["subtitles"]);
        Assert.Equal("both", parameters["output"]);
        Assert.Equal("png", parameters["imageFormat"]);
        Assert.Equal(92, parameters["imageQuality"]);
        Assert.Equal(false, parameters["timestamps"]);
    }

    [Fact]
    public void ParseParameters_storyboard_ignores_telegram_timestamp_links_in_parentheses()
    {
        var parameters = SlashCommandRouting.ParseParameters(
            "/download_media",
            "https://www.youtube.com/watch?v=LdTaSJZtbYo storyboard 0:00 (https://youtube.com/watch?v=LdTaSJZtbYo&t=0) 0:36 (https://youtube.com/watch?v=LdTaSJZtbYo&t=36) every=1s quality=1080 width=480 cols=3 output=sheet");

        Assert.NotNull(parameters);
        Assert.Equal("https://www.youtube.com/watch?v=LdTaSJZtbYo", parameters!["url"]);
        Assert.Equal("storyboard", parameters["format"]);
        Assert.Equal("0:00", parameters["clipStart"]);
        Assert.Equal("0:36", parameters["clipEnd"]);
        Assert.Equal("1s", parameters["every"]);
        Assert.Equal("sheet", parameters["output"]);
    }

    [Theory]
    [InlineData("snapshots")]
    [InlineData("contact-sheet")]
    [InlineData("contactsheet")]
    public void ParseParameters_download_media_accepts_storyboard_aliases(string alias)
    {
        var parameters = SlashCommandRouting.ParseParameters(
            "/download_media",
            $"https://youtu.be/example {alias} count=12");

        Assert.NotNull(parameters);
        Assert.Equal("storyboard", parameters!["format"]);
        Assert.Equal(12, parameters["count"]);
    }

    [Fact]
    public void ParseParameters_clear_history_forwards_confirmation()
    {
        var parameters = SlashCommandRouting.ParseParameters("/clear_history", "confirm");

        Assert.NotNull(parameters);
        Assert.Equal("confirm", parameters!["confirm"]);
    }

    [Theory]
    [InlineData("job-123")]
    [InlineData("dl-123")]
    public void ParseParameters_cancel_recognizes_job_ids(string jobId)
    {
        var parameters = SlashCommandRouting.ParseParameters("/cancel", jobId);

        Assert.NotNull(parameters);
        Assert.Equal(jobId, parameters!["jobId"]);
        Assert.DoesNotContain("id", parameters.Keys);
    }

    [Fact]
    public void ParseParameters_jobs_supports_active_and_all_views()
    {
        Assert.Equal(string.Empty, SlashCommandRouting.ParseParameters("/jobs", null)!["text"]);
        Assert.Equal("all", SlashCommandRouting.ParseParameters("/jobs", "all")!["text"]);
    }
}
