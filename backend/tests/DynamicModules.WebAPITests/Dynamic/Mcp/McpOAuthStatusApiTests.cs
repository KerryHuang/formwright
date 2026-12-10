using System.Net;
using System.Text.Json;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Policies;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.Mcp.McpTestKit;

namespace DynamicModules.WebAPITests.Dynamic.Mcp;

/// <summary><c>me/mcp</c> 的連接器可用狀態（AC-32）與管理員清單的種類篩選（mcp4 設計 §10.2）。</summary>
public class McpOAuthStatusApiTests
{
    private static async Task<(bool Available, string? Reason)> OAuthOf(HttpClient c)
    {
        var res = await c.GetAsync($"{Base}/me/mcp");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var o = (await JsonOf(res)).GetProperty("oauth");
        // 白名單：只回能不能用與原因代碼，多任何一個鍵（政策內容、允許清單）都算外流
        o.EnumerateObject().Select(p => p.Name).Should().BeSubsetOf(["available", "reason"]);
        return (o.GetProperty("available").GetBoolean(), o.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null);
    }

    [Theory]
    [InlineData(null, false, "noPublicHttpsUrl")]
    [InlineData("http://example.test", false, "noPublicHttpsUrl")]
    [InlineData("https://example.test/fw", false, "publicUrlHasPath")]
    [InlineData("https://example.test", true, "disabled")]
    public async Task AC32_DeploymentStates(string? publicUrl, bool demo, string reason)
    {
        using var h = new OAuthHarness(publicUrl: publicUrl, settings: new() { ["Demo:LoginEnabled"] = demo ? "true" : "false" });
        var status = await OAuthOf(h.User());
        (status.Available, status.Reason).Should().Be((false, reason));
    }

    [Fact]
    public async Task AC32_PolicyStates_And_OnlyAvailabilityIsReturned()
    {
        using var h = new OAuthHarness();
        var c = h.User();
        var ok = await OAuthOf(c);
        ok.Should().Be((true, (string?)null));

        async Task Expect(PolicyDefinition def, string value, string reason)
        {
            SetPolicy(h.App, def, value);
            var status = await OAuthOf(c);
            (status.Available, status.Reason).Should().Be((false, reason), def.SettingKey + "=" + value);
        }

        await Expect(PolicyCatalog.McpOAuthEnabled, "false", "disabled");
        SetPolicy(h.App, PolicyCatalog.McpOAuthEnabled, "true");
        await Expect(PolicyCatalog.McpOAuthAllowLoopback, "maybe", "policyInvalid");
        SetPolicy(h.App, PolicyCatalog.McpOAuthAllowLoopback, null);
        await Expect(PolicyCatalog.McpEnabled, "false", "disabled");
        await Expect(PolicyCatalog.McpEnabled, "maybe", "policyInvalid");
    }

    [Fact]
    public async Task ServerUrl_IsTheCanonicalResource_WhenConnectorsAreAvailable()
    {
        using var h = new OAuthHarness(publicUrl: "https://Example.test:443/");
        (await JsonOf(await h.User().GetAsync($"{Base}/me/mcp"))).GetProperty("serverUrl").GetString().Should().Be(OAuthHarness.Resource);
    }

    [Fact]
    public async Task AdminList_FiltersByKind_AndRejectsUnknownKind()
    {
        using var app = NewApp();
        var (_, personal) = IssueToken(app);
        var (_, other) = IssueToken(app);
        Db(app, db => db.Set<McpToken>().Single(t => t.Id == other).Kind = McpTokenKind.Oauth);
        var admin = app.AsUser();

        async Task<List<long>> Ids(string query) =>
            (await JsonOf(await admin.GetAsync($"{Base}/system/mcp/tokens{query}"))).EnumerateArray().Select(t => t.GetProperty("id").GetInt64()).ToList();

        (await Ids("")).Should().BeEquivalentTo([personal, other]);
        (await Ids("?kind=personal")).Should().Equal(personal);
        (await Ids("?kind=oauth")).Should().Equal(other);
        (await Ids($"?kind=oauth&status=revoked&userId={UserId}")).Should().BeEmpty();
        (await admin.GetAsync($"{Base}/system/mcp/tokens?kind=bogus")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await app.AsUser(UserId).GetAsync($"{Base}/system/mcp/tokens?kind=oauth")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
