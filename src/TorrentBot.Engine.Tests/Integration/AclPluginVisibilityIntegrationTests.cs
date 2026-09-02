using TorrentBot.Acl;
using TorrentBot.Bootstrap;
using TorrentBot.Contracts.Context;
using TorrentBot.Contracts.Invocation;

namespace TorrentBot.Engine.Tests.Integration;

[Collection("FullStack")]
public sealed class AclPluginVisibilityIntegrationTests
{
    [Fact]
    public async Task Plugins_lists_registered_plugins_and_access_for_current_user()
    {
        var acl = new AclService(
            new Dictionary<string, string> { ["limited"] = "system.help|bot.plugins|system.health" },
            fallbackPermission: "PUBLIC");
        var engine = EngineBootstrap.Create(aclService: acl);
        await engine.StartAsync();
        try
        {
            var result = await Submit(engine, acl, "limited", "bot.plugins");

            Assert.True(result.Success, result.Error);
            Assert.Contains("Plugins (8)", result.CapabilityResult!.Message);
            Assert.Contains("system", result.CapabilityResult.Message);
            Assert.Contains("tools", result.CapabilityResult.Message);
            Assert.Contains("no access", result.CapabilityResult.Message);
        }
        finally
        {
            await engine.StopAsync();
        }
    }

    [Fact]
    public async Task Help_only_returns_commands_allowed_by_acl()
    {
        var acl = new AclService(
            new Dictionary<string, string> { ["limited"] = "system.help|bot.plugins|system.health" },
            fallbackPermission: "PUBLIC");
        var engine = EngineBootstrap.Create(aclService: acl);
        await engine.StartAsync();
        try
        {
            var result = await Submit(engine, acl, "limited", "system.help");
            var data = Assert.IsType<Dictionary<string, object?>>(result.CapabilityResult!.Data);
            var capabilities = Assert.IsType<List<Dictionary<string, object?>>>(data["capabilities"]);

            Assert.Contains(capabilities, item => Equals(item["name"], "system.help"));
            Assert.Contains(capabilities, item => Equals(item["name"], "system.health"));
            Assert.Contains(capabilities, item => Equals(item["name"], "bot.plugins"));
            Assert.DoesNotContain(capabilities, item => Equals(item["name"], "tools.chiptune"));
            Assert.True(Convert.ToInt32(data["unavailableCount"]) > 0);
        }
        finally
        {
            await engine.StopAsync();
        }
    }

    [Fact]
    public async Task User_missing_from_allowlist_can_use_only_public_help()
    {
        var acl = new AclService(new Dictionary<string, string>(), fallbackPermission: "PUBLIC");
        var engine = EngineBootstrap.Create(aclService: acl);
        await engine.StartAsync();
        try
        {
            var result = await Submit(engine, acl, "unknown", "system.help");

            Assert.True(result.Success, result.Error);
            var data = Assert.IsType<Dictionary<string, object?>>(result.CapabilityResult!.Data);
            var capabilities = Assert.IsType<List<Dictionary<string, object?>>>(data["capabilities"]);
            Assert.Equal(2, capabilities.Count);
            Assert.All(capabilities, item => Assert.Contains(item["command"]?.ToString(), ["/help", "/status"]));
            Assert.False(data["isAllowlisted"] as bool?);
        }
        finally
        {
            await engine.StopAsync();
        }
    }

    [Fact]
    public async Task Public_status_reports_access_without_global_runtime_details()
    {
        var acl = new AclService(new Dictionary<string, string>(), fallbackPermission: "PUBLIC");
        var engine = EngineBootstrap.Create(aclService: acl);
        await engine.StartAsync();
        try
        {
            var result = await Submit(engine, acl, "unknown", "system.status");
            var data = Assert.IsType<Dictionary<string, object?>>(result.CapabilityResult!.Data);

            Assert.False((bool)data["isAllowlisted"]!);
            Assert.Equal("public", data["access"]);
            Assert.DoesNotContain("totalJobs", data.Keys);
            Assert.DoesNotContain("querySources", data.Keys);
        }
        finally
        {
            await engine.StopAsync();
        }
    }

    [Fact]
    public async Task Allowlisted_all_user_sees_full_help_catalog()
    {
        var acl = new AclService(new Dictionary<string, string> { ["owner"] = "ALL" });
        var engine = EngineBootstrap.Create(aclService: acl);
        await engine.StartAsync();
        try
        {
            var result = await Submit(engine, acl, "owner", "system.help");
            var data = Assert.IsType<Dictionary<string, object?>>(result.CapabilityResult!.Data);
            var capabilities = Assert.IsType<List<Dictionary<string, object?>>>(data["capabilities"]);

            Assert.True((bool)data["isAllowlisted"]!);
            Assert.Contains(capabilities, item => Equals(item["name"], "tools.chiptune"));
            Assert.Contains(capabilities, item => Equals(item["name"], "bot.plugins"));
        }
        finally
        {
            await engine.StopAsync();
        }
    }

    private static Task<ExecutionResult> Submit(IEngine engine, AclService acl, string userId, string capability) =>
        engine.SubmitAsync(new Invocation
        {
            IsExplicit = true,
            CapabilityName = capability,
            Parameters = new Dictionary<string, object?>(),
            RequestContext = new RequestContext(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), userId, source: "test"),
            User = acl.ResolveUser(userId)
        });
}
