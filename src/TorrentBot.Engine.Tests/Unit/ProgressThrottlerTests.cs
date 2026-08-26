using TorrentBot.Adapters.Telegram.Verbosity;

namespace TorrentBot.Engine.Tests.Unit;

public sealed class ProgressThrottlerTests
{
    [Fact]
    public async Task Flush_waits_for_and_serializes_all_progress_edits()
    {
        using var throttler = new ProgressThrottler(TimeSpan.FromHours(1));
        var active = 0;
        var maximumActive = 0;
        var received = new List<string>();
        var gate = new object();
        using var cts = new CancellationTokenSource();

        throttler.Configure(async (text, _) =>
        {
            var nowActive = Interlocked.Increment(ref active);
            lock (gate)
            {
                maximumActive = Math.Max(maximumActive, nowActive);
                received.Add(text);
            }

            await Task.Delay(10);
            Interlocked.Decrement(ref active);
        }, cts.Token);

        throttler.Submit("first", immediate: true);
        throttler.Submit("second", immediate: true);
        throttler.Submit("third", immediate: true);

        await throttler.FlushAsync();

        Assert.Equal(1, maximumActive);
        Assert.Equal(["first", "second", "third"], received);
    }
}
