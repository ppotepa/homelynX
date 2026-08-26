using TorrentBot.Contracts.Capabilities;
using TorrentBot.Contracts.Context;
using TorrentBot.Contracts.Jobs;

namespace TorrentBot.Plugins.Jobs.Capabilities;

public sealed class JobsListHandler : ICapabilityHandler
{
    public Task<CapabilityResult> ExecuteAsync(
        CapabilityContext context,
        IReadOnlyDictionary<string, object?> parameters,
        CancellationToken cancellationToken)
    {
        var showAll = parameters.TryGetValue("text", out var rawText)
            && string.Equals(rawText?.ToString()?.Trim(), "all", StringComparison.OrdinalIgnoreCase);
        var isAdmin = context.User.Grants.Any(grant => string.Equals(grant, "ADMIN", StringComparison.OrdinalIgnoreCase));
        var jobs = context.Engine.ListJobs()
            .Where(job => (isAdmin && showAll) || string.Equals(job.OwnerUserId, context.User.UserId, StringComparison.Ordinal))
            .Where(job => showAll || !job.Status.IsTerminal())
            .OrderByDescending(job => job.UpdatedAt)
            .Select(job => new Dictionary<string, object?>
            {
                ["id"] = job.Id,
                ["type"] = job.Type,
                ["status"] = job.Status.ToString(),
                ["progress"] = job.Progress,
                ["ownerUserId"] = job.OwnerUserId,
                ["externalId"] = job.ExternalId,
                ["createdAt"] = job.CreatedAt,
                ["updatedAt"] = job.UpdatedAt,
                ["supportsCancellation"] = job.SupportsCancellation
            })
            .ToList();

        return Task.FromResult(new CapabilityResult(
            Success: true,
            Data: new Dictionary<string, object?> { ["jobs"] = jobs, ["count"] = jobs.Count },
            Message: $"Listed {jobs.Count} job(s).",
            IsDryRun: context.IsDryRun));
    }
}

public sealed class JobsCancelHandler : ICapabilityHandler
{
    public async Task<CapabilityResult> ExecuteAsync(
        CapabilityContext context,
        IReadOnlyDictionary<string, object?> parameters,
        CancellationToken cancellationToken)
    {
        var jobId = GetString(parameters, "jobId") ?? GetString(parameters, "id");
        if (string.IsNullOrWhiteSpace(jobId))
        {
            return new CapabilityResult(Success: false, Message: "Parameter 'jobId' is required.");
        }

        if (context.IsDryRun)
        {
            return new CapabilityResult(
                Success: true,
                Message: $"Dry-run: would cancel job '{jobId}'",
                IsDryRun: true);
        }

        var result = await context.Engine.CancelJobAsync(jobId, cancellationToken).ConfigureAwait(false);
        return new CapabilityResult(
            Success: result.Success,
            Data: new Dictionary<string, object?>
            {
                ["jobId"] = jobId,
                ["status"] = result.Job?.Status.ToString().ToLowerInvariant(),
                ["alreadyTerminal"] = result.AlreadyTerminal
            },
            Message: result.Message);
    }

    private static string? GetString(IReadOnlyDictionary<string, object?> parameters, string key) =>
        parameters.TryGetValue(key, out var value) ? value?.ToString() : null;
}
