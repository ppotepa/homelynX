using TorrentBot.Contracts.Capabilities;
using TorrentBot.Contracts.Context;

namespace TorrentBot.Plugins.System.Capabilities;

public sealed class StatusCapabilityHandler : ICapabilityHandler
{
    public Task<CapabilityResult> ExecuteAsync(
        CapabilityContext context,
        IReadOnlyDictionary<string, object?> parameters,
        CancellationToken cancellationToken)
    {
        var allCapabilities = context.Engine.GetAvailableCapabilities();
        var availableCapabilities = allCapabilities.Count(capability => context.Engine.CanExecute(capability.Name));
        var access = context.User.IsAllowlisted ? "allowlisted" : "public";
        var accessMessage = context.User.IsAllowlisted
            ? "Full access granted by allowlist."
            : "Public access: only basic commands are available.";

        var data = new Dictionary<string, object?>
        {
            ["userId"] = context.User.UserId,
            ["profile"] = context.User.EffectiveProfile,
            ["isAllowlisted"] = context.User.IsAllowlisted,
            ["access"] = access,
            ["availableCommands"] = availableCapabilities,
            ["totalCommands"] = allCapabilities.Count
        };

        return Task.FromResult(new CapabilityResult(
            Success: true,
            Data: data,
            Message: $"User {context.User.UserId}: {accessMessage} Available commands: {availableCapabilities}.",
            IsDryRun: context.IsDryRun));
    }
}
