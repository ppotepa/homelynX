using TorrentBot.Plugins.Downloads.Downloaders;

namespace TorrentBot.Engine.Tests.Unit;

public sealed class StoryboardGeneratorTests
{
    [Theory]
    [InlineData(60, 5)]
    [InlineData(300, 15)]
    [InlineData(1_200, 30)]
    [InlineData(3_600, 60)]
    [InlineData(7_200, 120)]
    public void DefaultInterval_scales_with_video_duration(int durationSeconds, int expectedIntervalSeconds)
    {
        var interval = StoryboardGenerator.DefaultInterval(TimeSpan.FromSeconds(durationSeconds));

        Assert.Equal(expectedIntervalSeconds, interval.TotalSeconds);
    }
}
