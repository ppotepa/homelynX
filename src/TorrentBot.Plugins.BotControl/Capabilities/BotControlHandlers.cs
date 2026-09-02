using TorrentBot.Contracts.Capabilities;
using TorrentBot.Contracts.Context;

namespace TorrentBot.Plugins.BotControl.Capabilities;

public sealed class BotDiagHandler : ICapabilityHandler
{
    public Task<CapabilityResult> ExecuteAsync(
        CapabilityContext context,
        IReadOnlyDictionary<string, object?> parameters,
        CancellationToken cancellationToken) =>
        BuildDiagnostics(context);

    private static Task<CapabilityResult> BuildDiagnostics(CapabilityContext context)
    {
        var plugins = context.Engine.GetRegisteredPlugins();
        var capabilities = context.Engine.GetAvailableCapabilities();
        return Task.FromResult(new CapabilityResult(
            Success: true,
            Data: new Dictionary<string, object?>
            {
                ["engine"] = "running",
                ["plugins"] = plugins.Count,
                ["capabilities"] = capabilities.Count,
                ["query_sources"] = context.Engine.GetQuerySourceManifests().Count,
                ["trace_id"] = context.Request.TraceId
            },
            Message: $"Bot running: {plugins.Count} plugins, {capabilities.Count} capabilities.",
            IsDryRun: context.IsDryRun));
    }
}

public sealed class BotPluginsHandler : ICapabilityHandler
{
    public Task<CapabilityResult> ExecuteAsync(
        CapabilityContext context,
        IReadOnlyDictionary<string, object?> parameters,
        CancellationToken cancellationToken)
    {
        var plugins = context.Engine.GetRegisteredPlugins();
        var rows = plugins.Select(plugin =>
        {
            var available = plugin.CapabilityNames.Count(context.Engine.CanExecute);
            return new Dictionary<string, object?>
            {
                ["name"] = plugin.Name,
                ["version"] = plugin.Version,
                ["availableCapabilities"] = available,
                ["totalCapabilities"] = plugin.CapabilityCount,
                ["access"] = AccessLabel(available, plugin.CapabilityCount)
            };
        }).ToList();
        var message = plugins.Count == 0
            ? "No plugins are registered."
            : $"Plugins ({plugins.Count}):\n"
                + string.Join('\n', plugins.Select(plugin =>
                {
                    var available = plugin.CapabilityNames.Count(context.Engine.CanExecute);
                    return $"- {AccessSymbol(available, plugin.CapabilityCount)} {plugin.Name} v{plugin.Version} — {available}/{plugin.CapabilityCount} commands ({AccessLabel(available, plugin.CapabilityCount)})";
                }))
                + "\nHot reload: disabled";

        return Task.FromResult(new CapabilityResult(
            Success: true,
            Data: new Dictionary<string, object?>
            {
                ["hot_reload"] = false,
                ["plugins"] = rows
            },
            Message: message,
            IsDryRun: context.IsDryRun));
    }

    private static string AccessLabel(int available, int total) => available switch
    {
        0 => "no access",
        _ when available == total => "full access",
        _ => "partial access"
    };

    private static string AccessSymbol(int available, int total) => available switch
    {
        0 => "🔒",
        _ when available == total => "✅",
        _ => "◐"
    };
}

public sealed class BotPluginsReloadHandler : ICapabilityHandler
{
    public Task<CapabilityResult> ExecuteAsync(
        CapabilityContext context,
        IReadOnlyDictionary<string, object?> parameters,
        CancellationToken cancellationToken) =>
        Task.FromResult(new CapabilityResult(
            Success: true,
            Data: new Dictionary<string, object?> { ["reloaded"] = !context.IsDryRun },
            Message: context.IsDryRun ? "Dry-run: plugins would reload." : "Hot plugin reload is disabled in C# engine.",
            IsDryRun: context.IsDryRun));
}
