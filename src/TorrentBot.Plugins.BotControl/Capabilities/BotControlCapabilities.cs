using TorrentBot.Contracts.Capabilities;

namespace TorrentBot.Plugins.BotControl.Capabilities;

internal static class BotControlCapabilities
{
    public static readonly CapabilityMetadata DiagMetadata = new(
        "bot.diag",
        "/diag",
        "Show diagnostic status for the media bot.",
        "PUBLIC",
        RiskLevel.Safe,
        IsReadOnly: true);

    public static readonly CapabilityMetadata PluginsMetadata = new(
        "bot.plugins",
        "/plugins",
        "List registered plugins, versions, and command counts.",
        "PUBLIC",
        RiskLevel.Safe,
        IsReadOnly: true);

    public static readonly CapabilityMetadata PluginsReloadMetadata = new(
        "bot.plugins_reload",
        "/plugins_reload",
        "Reload hot plugins.",
        "ADMIN",
        RiskLevel.Admin);
}
