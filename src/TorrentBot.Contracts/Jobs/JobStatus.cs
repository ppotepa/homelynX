namespace TorrentBot.Contracts.Jobs;

public enum JobStatus
{
    Queued,
    Running,
    Paused,
    Waiting,
    Succeeded,
    Failed,
    Cancelled
}

public static class JobStatusExtensions
{
    public static bool IsTerminal(this JobStatus status) =>
        status is JobStatus.Succeeded or JobStatus.Failed or JobStatus.Cancelled;
}
