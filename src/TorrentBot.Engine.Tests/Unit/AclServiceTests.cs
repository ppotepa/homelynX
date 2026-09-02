using TorrentBot.Acl;
using TorrentBot.Contracts.Capabilities;

namespace TorrentBot.Engine.Tests.Unit;

public sealed class AclServiceTests
{
    [Fact]
    public void FromEnvironment_merges_acl_file_users()
    {
        var aclFile = Path.Combine(Path.GetTempPath(), $"torrentbot-acl-{Guid.NewGuid():N}.cfg");
        try
        {
            File.WriteAllLines(aclFile,
            [
                "# test users",
                "custom-user ADMIN",
                "guest USER"
            ]);

            Environment.SetEnvironmentVariable("TORRENTBOT_ACL_FILE", aclFile);
            var acl = AclService.FromEnvironment();
            var custom = acl.ResolveUser("custom-user");
            var guest = acl.ResolveUser("guest");
            var unknown = acl.ResolveUser("not-listed");

            Assert.Contains("ADMIN", custom.EffectiveProfile, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("USER", guest.EffectiveProfile);
            Assert.True(guest.IsAllowlisted);
            Assert.Equal("PUBLIC", unknown.EffectiveProfile);
            Assert.False(unknown.IsAllowlisted);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TORRENTBOT_ACL_FILE", null);
            if (File.Exists(aclFile))
            {
                File.Delete(aclFile);
            }
        }
    }

    [Fact]
    public void Deny_profile_cannot_execute_public_capabilities()
    {
        var capability = new CapabilityMetadata(
            "system.help", "/help", "Help", "PUBLIC", RiskLevel.Safe, IsReadOnly: true);

        Assert.False(AclMatcher.Allows("DENY", capability));
    }

    [Fact]
    public void FromEnvironment_loads_custom_acl_presets()
    {
        var aclFile = Path.Combine(Path.GetTempPath(), $"torrentbot-acl-{Guid.NewGuid():N}.cfg");
        var presetsFile = Path.Combine(Path.GetTempPath(), $"torrentbot-presets-{Guid.NewGuid():N}.cfg");
        var previousAcl = Environment.GetEnvironmentVariable("TORRENTBOT_ACL_FILE");
        var previousAllowed = Environment.GetEnvironmentVariable("TELEGRAM_ALLOWED_USERS_FILE");
        var previousPresets = Environment.GetEnvironmentVariable("ACL_PRESETS_FILE");
        try
        {
            File.WriteAllText(aclFile, "limited-user LIMITED\n");
            File.WriteAllText(presetsFile, "LIMITED system.help|bot.plugins\n");
            Environment.SetEnvironmentVariable("TORRENTBOT_ACL_FILE", aclFile);
            Environment.SetEnvironmentVariable("TELEGRAM_ALLOWED_USERS_FILE", null);
            Environment.SetEnvironmentVariable("ACL_PRESETS_FILE", presetsFile);

            var acl = AclService.FromEnvironment();
            var user = acl.ResolveUser("limited-user");

            Assert.Equal("system.help|bot.plugins", user.EffectiveProfile);
            Assert.True(acl.Allows(user, new CapabilityMetadata("system.help", "/help", "Help", "PUBLIC", RiskLevel.Safe)));
            Assert.False(acl.Allows(user, new CapabilityMetadata("tools.qr", "/qr", "QR", "USER", RiskLevel.Safe)));
        }
        finally
        {
            Environment.SetEnvironmentVariable("TORRENTBOT_ACL_FILE", previousAcl);
            Environment.SetEnvironmentVariable("TELEGRAM_ALLOWED_USERS_FILE", previousAllowed);
            Environment.SetEnvironmentVariable("ACL_PRESETS_FILE", previousPresets);
            File.Delete(aclFile);
            File.Delete(presetsFile);
        }
    }
}
