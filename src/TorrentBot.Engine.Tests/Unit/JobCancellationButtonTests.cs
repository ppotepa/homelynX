using TorrentBot.Adapters.Telegram;
using TorrentBot.Contracts.Artifacts;
using TorrentBot.Contracts.Context;
using TorrentBot.Contracts.Presentation;
using TorrentBot.Presentation;

namespace TorrentBot.Engine.Tests.Unit;

public sealed class JobCancellationButtonTests
{
    private static readonly RenderContext TelegramContext = new(RenderChannel.Telegram);

    [Fact]
    public void Download_started_status_contains_cancel_button()
    {
        var rendered = new DownloadStartedPresenter().Present(
            new DownloadStartedArtifact("video", "media", "job-123", "dl-123"),
            TelegramContext);

        var button = Assert.Single(rendered.Buttons!);
        Assert.Equal("Anuluj", button.Text);
        Assert.Equal("job-cancel:job-123", button.CallbackData);
    }

    [Fact]
    public void Jobs_list_adds_buttons_only_for_active_cancellable_jobs()
    {
        var jobs = new List<Dictionary<string, object?>>
        {
            new() { ["id"] = "job-running", ["type"] = "download.media", ["status"] = "Running", ["progress"] = 0.5, ["supportsCancellation"] = true },
            new() { ["id"] = "job-done", ["type"] = "download.media", ["status"] = "Succeeded", ["progress"] = 1.0, ["supportsCancellation"] = true },
            new() { ["id"] = "job-fixed", ["type"] = "system", ["status"] = "Running", ["progress"] = 0.5, ["supportsCancellation"] = false }
        };
        var artifact = new TextArtifact("", new Dictionary<string, object?> { ["jobs"] = jobs });

        var rendered = new JobsListPresenter().Present(artifact, TelegramContext);

        var button = Assert.Single(rendered.Buttons!);
        Assert.Equal("job-cancel:job-running", button.CallbackData);
    }

    [Fact]
    public void Telegram_callback_maps_to_jobs_cancel_capability()
    {
        var invocation = new TelegramInvocationAdapter().ToInvocation(
            new TelegramUpdate(42, "user-1", CallbackData: "job-cancel:job-123", MessageId: 10),
            new UserContext("user-1", ["USER"], "USER"));

        Assert.Equal("jobs.cancel", invocation.CapabilityName);
        Assert.Equal("job-123", invocation.Parameters!["jobId"]);
    }
}
