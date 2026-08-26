using System.Globalization;
using TorrentBot.Contracts.Capabilities;
using TorrentBot.Contracts.Context;

namespace TorrentBot.Plugins.Downloads.Maintenance;

public sealed class MaintenanceCleanupHandler(MaintenanceService service) : ICapabilityHandler
{
    public async Task<CapabilityResult> ExecuteAsync(
        CapabilityContext context,
        IReadOnlyDictionary<string, object?> parameters,
        CancellationToken cancellationToken)
    {
        var action = Value(parameters, "action") ?? "preview";
        var scope = Value(parameters, "scope") ?? "all";
        var olderThan = ParseAge(Value(parameters, "olderThan"));
        var plan = await service.PreviewAsync(scope, olderThan, cancellationToken).ConfigureAwait(false);

        if (!action.Equals("apply", StringComparison.OrdinalIgnoreCase))
        {
            return new CapabilityResult(
                Success: true,
                Data: new Dictionary<string, object?>
                {
                    ["action"] = "preview",
                    ["scope"] = plan.Scope,
                    ["files"] = plan.Items.Count,
                    ["bytes"] = plan.TotalBytes,
                    ["paths"] = plan.Items.Select(item => item.Path).Take(50).ToList()
                },
                Message: FormatPreview(plan),
                IsDryRun: context.IsDryRun);
        }

        if (!string.Equals(Value(parameters, "confirm"), "confirm", StringComparison.OrdinalIgnoreCase))
        {
            return new CapabilityResult(
                Success: false,
                Message: $"Cleanup nie został wykonany. Preview obejmuje {plan.Items.Count} plików ({FormatBytes(plan.TotalBytes)}). Użyj: /cleanup apply {plan.Scope} confirm",
                IsDryRun: context.IsDryRun);
        }

        if (context.IsDryRun)
        {
            return new CapabilityResult(
                Success: true,
                Message: $"Dry-run: usunięto by {plan.Items.Count} plików ({FormatBytes(plan.TotalBytes)}).",
                IsDryRun: true);
        }

        var result = await service.ApplyAsync(plan, cancellationToken).ConfigureAwait(false);
        return new CapabilityResult(
            Success: result.Errors.Count == 0,
            Data: new Dictionary<string, object?>
            {
                ["action"] = "apply",
                ["scope"] = result.Scope,
                ["deleted"] = result.Deleted,
                ["deletedBytes"] = result.DeletedBytes,
                ["skipped"] = result.Skipped,
                ["errors"] = result.Errors
            },
            Message: FormatResult(result),
            IsDryRun: false);
    }

    private static string? Value(IReadOnlyDictionary<string, object?> parameters, string key) =>
        parameters.TryGetValue(key, out var value) ? value?.ToString()?.Trim() : null;

    private static TimeSpan? ParseAge(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var suffix = value[^1];
        if (!double.TryParse(value[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            || number < 0)
            throw new FormatException("olderThan musi mieć format np. 24h, 7d albo 30m.");
        return suffix switch
        {
            'm' => TimeSpan.FromMinutes(number),
            'h' => TimeSpan.FromHours(number),
            'd' => TimeSpan.FromDays(number),
            _ => throw new FormatException("olderThan musi mieć format np. 24h, 7d albo 30m.")
        };
    }

    private static string FormatPreview(CleanupPlan plan) =>
        $"Cleanup preview ({plan.Scope}): {plan.Items.Count} plików, {FormatBytes(plan.TotalBytes)}. Nic nie usunięto. Aby wykonać: /cleanup apply {plan.Scope} confirm";

    private static string FormatResult(CleanupResult result) =>
        $"Cleanup zakończony ({result.Scope}): usunięto {result.Deleted} plików ({FormatBytes(result.DeletedBytes)}), pominięto {result.Skipped}, błędów {result.Errors.Count}.";

    internal static string FormatBytes(long bytes) => bytes >= 1024 * 1024 * 1024
        ? $"{bytes / 1024d / 1024d / 1024d:0.0} GB"
        : bytes >= 1024 * 1024
            ? $"{bytes / 1024d / 1024d:0.0} MB"
            : $"{bytes / 1024d:0.0} KB";
}

public sealed class MaintenanceCancelAllHandler(MaintenanceService service) : ICapabilityHandler
{
    public async Task<CapabilityResult> ExecuteAsync(
        CapabilityContext context,
        IReadOnlyDictionary<string, object?> parameters,
        CancellationToken cancellationToken)
    {
        var scope = parameters.TryGetValue("scope", out var value) ? value?.ToString() ?? "all" : "all";
        if (context.IsDryRun)
            return new CapabilityResult(true, Message: $"Dry-run: sprawdzono anulowanie pobrań ({scope}).", IsDryRun: true);

        var result = await service.CancelAllAsync(scope, cancellationToken).ConfigureAwait(false);
        return new CapabilityResult(
            Success: result.Errors.Count == 0,
            Data: new Dictionary<string, object?>
            {
                ["scope"] = result.Scope,
                ["mediaCancelled"] = result.MediaCancelled,
                ["torrentsCancelled"] = result.TorrentsCancelled,
                ["errors"] = result.Errors
            },
            Message: $"Anulowano {result.TotalCancelled} aktywnych pobrań (media: {result.MediaCancelled}, torrenty: {result.TorrentsCancelled}). Ukończone pliki i dane torrentów zachowano; robocze katalogi niedokończonych pobrań mediów mogły zostać usunięte.{(result.Errors.Count == 0 ? string.Empty : $" Błędy: {string.Join("; ", result.Errors)}")}");
    }
}

public sealed class MaintenanceDiskHandler(MaintenanceService service) : ICapabilityHandler
{
    public Task<CapabilityResult> ExecuteAsync(
        CapabilityContext context,
        IReadOnlyDictionary<string, object?> parameters,
        CancellationToken cancellationToken)
    {
        var report = service.GetDiskUsage();
        var lines = report.Paths.Select(item => $"{item.Name}: {MaintenanceCleanupHandler.FormatBytes(item.UsedBytes)} ({item.Path})");
        return Task.FromResult(new CapabilityResult(
            Success: true,
            Data: new Dictionary<string, object?>
            {
                ["paths"] = report.Paths,
                ["totalBytes"] = report.TotalBytes,
                ["availableBytes"] = report.AvailableBytes
            },
            Message: $"Disk: wolne {MaintenanceCleanupHandler.FormatBytes(report.AvailableBytes)} z {MaintenanceCleanupHandler.FormatBytes(report.TotalBytes)}\n{string.Join("\n", lines)}",
            IsDryRun: context.IsDryRun));
    }
}

public sealed class MaintenanceDuplicatesHandler(MaintenanceService service) : ICapabilityHandler
{
    public async Task<CapabilityResult> ExecuteAsync(
        CapabilityContext context,
        IReadOnlyDictionary<string, object?> parameters,
        CancellationToken cancellationToken)
    {
        var groups = await service.FindDuplicatesAsync(cancellationToken).ConfigureAwait(false);
        var data = groups.Select(group => new Dictionary<string, object?>
        {
            ["sizeBytes"] = group.SizeBytes,
            ["wastedBytes"] = group.WastedBytes,
            ["paths"] = group.Paths
        }).ToList();
        var wasted = groups.Sum(group => group.WastedBytes);
        var message = groups.Count == 0
            ? "Nie znaleziono duplikatów plików multimedialnych."
            : $"Duplikaty: {groups.Count} grup, potencjalnie {MaintenanceCleanupHandler.FormatBytes(wasted)} do odzyskania. Usuwanie wykonaj świadomie przez /cleanup — ten raport niczego nie usuwa.\n"
                + string.Join("\n", groups.Take(20).Select(group => $"- {string.Join(" | ", group.Paths)} ({MaintenanceCleanupHandler.FormatBytes(group.WastedBytes)} nadmiaru)"));

        return new CapabilityResult(
            Success: true,
            Data: new Dictionary<string, object?>
            {
                ["groups"] = data,
                ["wastedBytes"] = wasted
            },
            Message: message,
            IsDryRun: context.IsDryRun);
    }
}

public sealed class MaintenanceClearHistoryHandler(MaintenanceService service) : ICapabilityHandler
{
    public Task<CapabilityResult> ExecuteAsync(
        CapabilityContext context,
        IReadOnlyDictionary<string, object?> parameters,
        CancellationToken cancellationToken)
    {
        if (context.IsDryRun)
        {
            return Task.FromResult(new CapabilityResult(
                Success: true,
                Message: "Dry-run: wyczyszczono by zakończone wpisy historii pobierania mediów.",
                IsDryRun: true));
        }

        if (!string.Equals(
                parameters.TryGetValue("confirm", out var confirmation) ? confirmation?.ToString() : null,
                "confirm",
                StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(new CapabilityResult(
                Success: false,
                Message: "Czyszczenie historii nie zostało wykonane. Użyj: /clear_history confirm"));
        }

        var removed = service.ClearHistory();
        return Task.FromResult(new CapabilityResult(
            Success: true,
            Data: new Dictionary<string, object?> { ["removed"] = removed },
            Message: $"Usunięto {removed} zakończonych wpisów z historii pobierania mediów."));
    }
}
