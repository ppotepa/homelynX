using TorrentBot.Contracts.Capabilities;

namespace TorrentBot.Plugins.Downloads.Maintenance;

internal static class MaintenanceContracts
{
    public static readonly CapabilityContract Cleanup = new(
        Name: "maintenance.cleanup",
        ExactSemantics: "Preview or explicitly remove temporary and failed download files from allowlisted roots.",
        Parameters:
        [
            new ParameterSpec("action", "string", "preview or apply", DefaultValue: "preview"),
            new ParameterSpec("scope", "string", "temp, incomplete, failed, cache, or all", DefaultValue: "all"),
            new ParameterSpec("olderThan", "string", "Optional age such as 24h or 7d")
        ],
        Risk: RiskLevel.Safe,
        ResponseSpec: new ResponseConstructionSpec("text"),
        Scope: "all");

    public static readonly CapabilityContract CancelAll = new(
        Name: "maintenance.cancel_all",
        ExactSemantics: "Cancel active media and torrent downloads; preserve completed media and torrent payloads, while media temporary work directories may be removed.",
        Parameters: [new ParameterSpec("scope", "string", "media, torrents, or all", DefaultValue: "all")],
        Risk: RiskLevel.ConfirmationRequired,
        UserInteractions: new UserInteractionSpec(
            RequiresConfirmation: true,
            ConfirmationMessage: "Cancel all active downloads?",
            ExpectedResponseTypes: ["confirm", "cancel"]),
        ResponseSpec: new ResponseConstructionSpec("text"),
        Scope: "all");

    public static readonly CapabilityContract Disk = new(
        Name: "maintenance.disk",
        ExactSemantics: "Show disk capacity and space used by download and cache roots.",
        Parameters: [],
        Risk: RiskLevel.Safe,
        ResponseSpec: new ResponseConstructionSpec("text"),
        IsReadOnly: true,
        Scope: "all");

    public static readonly CapabilityContract Duplicates = new(
        Name: "maintenance.duplicates",
        ExactSemantics: "Find duplicate media files by size and SHA-256 without deleting anything.",
        Parameters: [],
        Risk: RiskLevel.Safe,
        ResponseSpec: new ResponseConstructionSpec("text"),
        IsReadOnly: true,
        Scope: "all");

    public static readonly CapabilityContract ClearHistory = new(
        Name: "maintenance.clear_history",
        ExactSemantics: "Remove completed, failed, and cancelled media entries from the in-memory download history.",
        Parameters: [],
        Risk: RiskLevel.ConfirmationRequired,
        UserInteractions: new UserInteractionSpec(
            RequiresConfirmation: true,
            ConfirmationMessage: "Clear completed media download history?",
            ExpectedResponseTypes: ["confirm", "cancel"]),
        ResponseSpec: new ResponseConstructionSpec("text"),
        Scope: "all");
}
