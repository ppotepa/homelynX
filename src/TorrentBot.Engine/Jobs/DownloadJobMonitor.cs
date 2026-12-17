using TorrentBot.Contracts.Jobs;
using TorrentBot.Contracts.ProcessManagers;

namespace TorrentBot.Engine.Jobs;

public sealed class DownloadJobMonitor : IDisposable
{
    private readonly IJobTracker _jobTracker;
    private readonly IDownloadProcessManager _processManager;
    private CancellationTokenSource? _cts;
    private Task? _loop;

    public DownloadJobMonitor(IJobTracker jobTracker, IDownloadProcessManager processManager)
    {
        _jobTracker = jobTracker;
        _processManager = processManager;
    }

    public void Start(CancellationToken cancellationToken = default)
    {
        if (_loop is not null)
        {
            return;
        }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _loop = Task.Run(() => RunAsync(_cts.Token), _cts.Token);
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        var cts = _cts;
        var loop = _loop;
        cts?.Cancel();
        if (loop is not null)
        {
            try
            {
                await loop.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
            }
        }

        _loop = null;
        cts?.Dispose();
        _cts = null;
    }

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _processManager.SyncDownloadStatusesAsync(ct).ConfigureAwait(false);
                var processRows = _processManager.GetTrackedProcessRows();
                foreach (var row in processRows)
                {
                    var processJobId = row.TryGetValue("id", out var id) ? id?.ToString() : null;
                    var status = row.TryGetValue("status", out var statusValue) ? statusValue?.ToString() : null;
                    if (string.IsNullOrWhiteSpace(processJobId) || string.IsNullOrWhiteSpace(status))
                    {
                        continue;
                    }

                    foreach (var job in _jobTracker.GetAll())
                    {
                        if (job.ExternalId != processJobId)
                        {
                            continue;
                        }

                        if (job.Status.IsTerminal())
                        {
                            continue;
                        }

                        var nextStatus = status.ToLowerInvariant() switch
                        {
                            "completed" => JobStatus.Succeeded,
                            "failed" => JobStatus.Failed,
                            "cancelled" => JobStatus.Cancelled,
                            "paused" => JobStatus.Paused,
                            _ => JobStatus.Running
                        };
                        var nextProgress = nextStatus == JobStatus.Succeeded ? 1.0 :
                            row.TryGetValue("progress", out var progressValue) && double.TryParse(progressValue?.ToString(), out var progress)
                                ? Math.Clamp(progress, 0, 1)
                                : job.Progress;
                        var error = row.TryGetValue("error", out var errorValue) ? errorValue?.ToString() : null;

                        if (job.Status == nextStatus
                            && (nextStatus != JobStatus.Failed || string.Equals(job.Error, error, StringComparison.Ordinal)))
                        {
                            continue;
                        }

                        _jobTracker.Update(job.Id, current => current with
                        {
                            Status = nextStatus,
                            Progress = nextProgress,
                            Error = nextStatus == JobStatus.Failed ? error : current.Error,
                            Metadata = nextStatus == JobStatus.Succeeded
                                ? MergeArtifactMetadata(current.Metadata, row)
                                : current.Metadata
                        });
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine($"download-job-monitor iteration failed type={exception.GetType().Name}: {exception.Message}");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private static Dictionary<string, string>? MergeArtifactMetadata(
        Dictionary<string, string>? metadata,
        IReadOnlyDictionary<string, object?> row)
    {
        if (!row.TryGetValue("outputPath", out var path) || string.IsNullOrWhiteSpace(path?.ToString()))
        {
            return metadata;
        }

        var result = metadata is null ? new Dictionary<string, string>() : new Dictionary<string, string>(metadata);
        result["ArtifactPath"] = path.ToString()!;
        if (row.TryGetValue("category", out var format) && !string.IsNullOrWhiteSpace(format?.ToString()))
        {
            result["MediaFormat"] = format.ToString()!;
        }
        if (row.TryGetValue("summaryPath", out var summary) && !string.IsNullOrWhiteSpace(summary?.ToString()))
        {
            result["SummaryPath"] = summary.ToString()!;
        }
        if (row.TryGetValue("summaryError", out var summaryError) && !string.IsNullOrWhiteSpace(summaryError?.ToString()))
        {
            result["SummaryError"] = summaryError.ToString()!;
        }

        return result;
    }

    public void Dispose() => StopAsync().GetAwaiter().GetResult();
}
