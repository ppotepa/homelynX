using TorrentBot.Contracts.Capabilities;
using TorrentBot.Contracts.Context;

namespace TorrentBot.Acl;

public sealed class AclService
{
    private readonly IReadOnlyDictionary<string, string> _users;
    private readonly IReadOnlyDictionary<string, string> _presets;
    private readonly string _fallbackPermission;

    public AclService(
        IReadOnlyDictionary<string, string>? users = null,
        IReadOnlyDictionary<string, string>? presets = null,
        string fallbackPermission = "PUBLIC")
    {
        _users = users ?? DefaultUsers();
        _presets = presets ?? AclPresets.BuiltIn;
        _fallbackPermission = fallbackPermission;
    }

    public static AclService FromEnvironment()
    {
        var presets = new Dictionary<string, string>(AclPresets.BuiltIn, StringComparer.OrdinalIgnoreCase);
        var aclFile = Environment.GetEnvironmentVariable("TORRENTBOT_ACL_FILE")
            ?? Environment.GetEnvironmentVariable("TELEGRAM_ALLOWED_USERS_FILE");
        var strictAllowList = !string.IsNullOrWhiteSpace(aclFile);
        var users = strictAllowList
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(DefaultUsers(), StringComparer.Ordinal);
        var presetsFile = Environment.GetEnvironmentVariable("ACL_PRESETS_FILE");
        if (!string.IsNullOrWhiteSpace(presetsFile) && File.Exists(presetsFile))
        {
            foreach (var (name, expression) in AclParser.ParseFile(File.ReadAllLines(presetsFile)))
            {
                presets[name] = expression;
            }
        }

        if (strictAllowList && File.Exists(aclFile))
        {
            foreach (var (subject, expression) in AclParser.ParseFile(File.ReadAllLines(aclFile)))
            {
                users[subject] = expression;
            }
        }

        // When an allowlist file is configured, unknown Telegram IDs are public-only.
        // Without a file, keep the local/CLI development fallback compatible with USER.
        return new AclService(users, presets, strictAllowList ? "PUBLIC" : "USER");
    }

    private static Dictionary<string, string> DefaultUsers() => new(StringComparer.Ordinal)
    {
        ["cli-user"] = "USER|ALL",
        ["admin"] = "ADMIN",
        ["guest"] = "PUBLIC"
    };

    public UserContext ResolveUser(string userId)
    {
        var isAllowlisted = _users.TryGetValue(userId, out var grant);
        var grants = grant ?? _fallbackPermission;
        var expanded = AclPresets.Expand(grants, _presets);
        return new UserContext(userId, expanded.Split('|'), expanded, isAllowlisted);
    }

    public bool Allows(UserContext user, CapabilityMetadata capability) =>
        AclMatcher.Allows(user.EffectiveProfile, capability);

    public IReadOnlyList<CapabilityMetadata> FilterCapabilities(
        UserContext user,
        IEnumerable<CapabilityMetadata> capabilities) =>
        capabilities.Where(c => Allows(user, c)).ToList();
}
