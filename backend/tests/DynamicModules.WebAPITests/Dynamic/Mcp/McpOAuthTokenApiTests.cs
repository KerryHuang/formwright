using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DynamicModules.Application.Common.Audit;
using DynamicModules.Application.Dynamic.McpService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Mcp;
using DynamicModules.Domain.Policies;
using DynamicModules.Application.Dynamic.OpsService.Scheduling;
using DynamicModules.WebAPI.Mcp;
using DynamicModules.WebAPITests.Ops;
using Microsoft.Extensions.DependencyInjection;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.Mcp.McpTestKit;

namespace DynamicModules.WebAPITests.Dynamic.Mcp;

/// <summary>權杖端點、撤銷端點、<c>/mcp</c> 的 OAuth 分流與安全案例（mcp4 設計 §6.6–§6.8、§7.4；AC-20–AC-29）。</summary>
[Trait("Category", "Postgres")]
public class McpOAuthTokenApiTests : IDisposable
{
    private readonly OAuthHarness _h = new();

    public void Dispose() => _h.Dispose();

    private List<AuditLogEntry> Audits(string action) => Query(_h.App, db => db.Set<AuditLogEntry>().Where(a => a.Action == action).ToList());

    private McpToken Grant() => Query(_h.App, db => db.Set<McpToken>().Single(t => t.Kind == McpTokenKind.Oauth));

    [Fact]
    public async Task AC20_Pkce_RfcVector_Succeeds_WrongVerifier_Rejected()
    {
        var wrong = await _h.ExchangeAsync(await _h.CodeAsync(), verifier: OAuthHarness.Verifier[..^1] + "j");
        (await OAuthHarness.ErrorOf(wrong)).Should().Be("invalid_grant");
        Audits("mcp.oauth.exchange").Should().ContainSingle().Which.ReasonCode.Should().Be("pkceMismatch");

        var res = await _h.ExchangeAsync(await _h.CodeAsync());
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        res.Headers.CacheControl!.NoStore.Should().BeTrue();
        var body = await JsonOf(res);
        body.GetProperty("access_token").GetString().Should().StartWith("fwa_");
        body.GetProperty("refresh_token").GetString().Should().StartWith("fwr_");
        (body.GetProperty("token_type").GetString(), body.GetProperty("expires_in").GetInt32(), body.GetProperty("scope").GetString())
            .Should().Be(("Bearer", 3600, "business.read"));

        var grant = Grant();
        (grant.UserId, grant.ClientId, grant.RedirectHost, grant.Resource, grant.Name, grant.Scopes)
            .Should().Be((UserId, OAuthHarness.ClientId, "claude.ai", OAuthHarness.Resource, "Claude", "business.read"));
        var ok = Audits("mcp.oauth.exchange").Single(a => a.Result == AuditResult.Success);
        (ok.TokenId, ok.Channel, ok.ActorUserId).Should().Be((grant.Id, AuditChannel.Mcp, UserId));
        (await _h.CallAsync(body.GetProperty("access_token").GetString()!)).Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task AC21_CodeReuse_RevokesGrant_AccessTokenThen401()
    {
        var code = await _h.CodeAsync();
        var first = await JsonOf(await _h.ExchangeAsync(code));
        var access = first.GetProperty("access_token").GetString()!;
        (await _h.CallAsync(access)).Should().Be(HttpStatusCode.OK);

        (await OAuthHarness.ErrorOf(await _h.ExchangeAsync(code))).Should().Be("invalid_grant");
        Grant().RevokeReason.Should().Be(McpRevokeReason.CodeReuse);
        Audits("mcp.oauth.exchange").Should().Contain(a => a.Result == AuditResult.Denied && a.ReasonCode == "codeReuse");
        (await _h.CallAsync(access)).Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task AC22_ExpiredCode_WrongRedirect_WrongClient()
    {
        var late = await _h.CodeAsync();
        _h.App.Time.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));
        (await OAuthHarness.ErrorOf(await _h.ExchangeAsync(late))).Should().Be("invalid_grant");

        (await OAuthHarness.ErrorOf(await _h.ExchangeAsync(await _h.CodeAsync(), redirect: OAuthHarness.Redirect + "x"))).Should().Be("invalid_grant");
        (await OAuthHarness.ErrorOf(await _h.ExchangeAsync(await _h.CodeAsync(), clientId: "https://claude.ai/other.json"))).Should().Be("invalid_grant");
        Query(_h.App, db => db.Set<McpToken>().Count(t => t.Kind == McpTokenKind.Oauth)).Should().Be(0);
    }

    [Fact]
    public async Task AC23_RefreshRotation_ReuseWithinGrace_ThenAfterGrace_RevokesWholeGrant()
    {
        var (_, r1, _) = await _h.ConnectAsync();
        var second = await JsonOf(await _h.RefreshAsync(r1));
        var (a2, r2) = (second.GetProperty("access_token").GetString()!, second.GetProperty("refresh_token").GetString()!);

        _h.App.Time.Advance(TimeSpan.FromSeconds(10));
        (await OAuthHarness.ErrorOf(await _h.RefreshAsync(r1))).Should().Be("invalid_grant");
        Grant().RevokedUtc.Should().BeNull();
        (await _h.CallAsync(a2)).Should().Be(HttpStatusCode.OK);

        _h.App.Time.Advance(TimeSpan.FromSeconds(30));
        (await OAuthHarness.ErrorOf(await _h.RefreshAsync(r1))).Should().Be("invalid_grant");
        Grant().RevokeReason.Should().Be(McpRevokeReason.RefreshReuse);
        Audits("mcp.oauth.exchange").Should().Contain(a => a.Result == AuditResult.Denied && a.ReasonCode == "refreshReuse");
        (await OAuthHarness.ErrorOf(await _h.RefreshAsync(r2))).Should().Be("invalid_grant");
        (await _h.CallAsync(a2)).Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task AC23_RefreshWithinGrace_NewRefreshStillUsable()
    {
        var (_, r1, _) = await _h.ConnectAsync();
        var r2 = (await JsonOf(await _h.RefreshAsync(r1))).GetProperty("refresh_token").GetString()!;
        _h.App.Time.Advance(TimeSpan.FromSeconds(10));
        (await OAuthHarness.ErrorOf(await _h.RefreshAsync(r1))).Should().Be("invalid_grant");
        (await _h.RefreshAsync(r2)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task AC24_RefreshScope_NarrowsOnlyThisAccessToken()
    {
        var (_, r1, first) = await _h.ConnectAsync(scopes: ["business.read", "business.write"]);
        first.GetProperty("scope").GetString().Should().Be("business.read business.write");

        var narrowed = await JsonOf(await _h.RefreshAsync(r1, "business.read offline_access"));
        narrowed.GetProperty("scope").GetString().Should().Be("business.read");
        var tools = await ToolNames(narrowed.GetProperty("access_token").GetString()!);
        tools.Should().Contain("query_records").And.NotContain("create_record");

        // 下一次 refresh 不帶 scope：仍是整個授權範圍
        var full = await JsonOf(await _h.RefreshAsync(narrowed.GetProperty("refresh_token").GetString()!));
        full.GetProperty("scope").GetString().Should().Be("business.read business.write");
        (await ToolNames(full.GetProperty("access_token").GetString()!)).Should().Contain("create_record");

        (await OAuthHarness.ErrorOf(await _h.RefreshAsync(full.GetProperty("refresh_token").GetString()!, "design.read")))
            .Should().Be("invalid_scope");
    }

    private async Task<List<string>> ToolNames(string token)
    {
        var res = await RawPostAsync(_h.App.CreateClient(), token);
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        var msg = await ReadSseMessage(res);
        return msg["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()).ToList();
    }

    [Fact]
    public async Task AC25_TokenEndpoint_FormOnly_NoStore()
    {
        var json = await _h.Anon().PostAsync(McpOAuthEndpoints.TokenPath,
            new StringContent("{\"grant_type\":\"authorization_code\"}", Encoding.UTF8, "application/json"));
        (await OAuthHarness.ErrorOf(json)).Should().Be("invalid_request");
        json.Headers.CacheControl!.NoStore.Should().BeTrue();

        var form = await _h.TokenAsync(("grant_type", "authorization_code"), ("code", "fwo_x"));
        (await OAuthHarness.ErrorOf(form)).Should().Be("invalid_grant", "表單照常進到 handler，不被 antiforgery 擋");
        (await OAuthHarness.ErrorOf(await _h.TokenAsync(("grant_type", "password")))).Should().Be("unsupported_grant_type");
        (await OAuthHarness.ErrorOf(await _h.TokenAsync(("code", "x")))).Should().Be("invalid_request");
        (await OAuthHarness.ErrorOf(await _h.TokenAsync(("grant_type", "refresh_token"), ("grant_type", "refresh_token")))).Should().Be("invalid_request");
    }

    [Fact]
    public async Task AC26_Audience_OtherResource_401()
    {
        var (access, _, _) = await _h.ConnectAsync();
        Db(_h.App, db => db.Set<McpToken>().Single(t => t.Kind == McpTokenKind.Oauth).Resource = "https://other.test/mcp");
        (await _h.CallAsync(access)).Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task AC27_TokenInQuery_401_NoSecretsInAuditOrLogs()
    {
        var (access, refresh, _) = await _h.ConnectAsync();
        foreach (var query in new[] { "?access_token=" + access, "?x=" + access, "?x=" + refresh })
        {
            var res = await RawPostAsync(_h.App.CreateClient(), null, path: "/mcp" + query);
            res.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            (await JsonOf(res)).GetProperty("code").GetString().Should().Be(McpMessages.CodeTokenInQuery);
        }
        var r2 = (await JsonOf(await _h.RefreshAsync(refresh))).GetProperty("refresh_token").GetString()!;
        await _h.Anon().PostAsync(McpOAuthEndpoints.RevokePath, new FormUrlEncodedContent(
            [new("token", r2), new("client_id", OAuthHarness.ClientId)]));

        var audits = Query(_h.App, db => db.Set<AuditLogEntry>().ToList());
        foreach (var a in audits)
            string.Join("|", a.SummaryJson, a.TargetLabel, a.TargetId, a.ReasonCode).Should().NotContainAny("fwa_", "fwr_", "fwo_");
        foreach (var record in _h.App.Logs.Records)
            string.Join("|", [record.Message, .. record.Values.Select(v => $"{v.Key}={v.Value}")]).Should().NotContainAny("fwa_", "fwr_", "fwo_");
    }

    [Fact]
    public async Task AC28_AccountEvents()
    {
        const string password = "events-pass-1";
        EnsureUser(_h.App, UserId, u => u.PasswordHash = new PasswordHasher<AppUser>().HashPassword(new AppUser(), password));
        var (access, refresh, _) = await _h.ConnectAsync();

        // 本人改密碼：授權不撤銷
        var self = _h.User();
        (await self.PostAsJsonAsync($"{Base}/auth/change-password", new { oldPassword = password, newPassword = "events-pass-2" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        Grant().RevokedUtc.Should().BeNull();
        // 管理員重設雙因素：授權不撤銷（先讓帳號處於已綁定）
        EnsureUser(_h.App, UserId, u => u.TotpEnabledUtc = DateTime.UtcNow);
        var reset = await _h.App.AsUser().PostAsync($"{Base}/admin/users/{UserId}/reset-two-factor", null);
        reset.IsSuccessStatusCode.Should().BeTrue(await reset.Content.ReadAsStringAsync());
        Query(_h.App, db => db.Set<AppUser>().Single(u => u.UserId == UserId).TotpEnabledUtc).Should().BeNull();
        Grant().RevokedUtc.Should().BeNull();
        refresh = (await JsonOf(await _h.RefreshAsync(refresh))).GetProperty("refresh_token").GetString()!;

        // 管理員停用帳號：個人權杖與授權一起撤銷
        var (personal, _) = IssueToken(_h.App);
        (await _h.App.AsUser().PostAsync($"{Base}/admin/users/{UserId}/deactivate", null)).IsSuccessStatusCode.Should().BeTrue();
        Query(_h.App, db => db.Set<McpToken>().Where(t => t.UserId == UserId).Select(t => t.RevokeReason).ToList())
            .Should().OnlyContain(r => r == McpRevokeReason.UserDeactivated);
        (await OAuthHarness.ErrorOf(await _h.RefreshAsync(refresh))).Should().Be("invalid_grant");
        (await _h.CallAsync(access)).Should().Be(HttpStatusCode.Unauthorized);
        (await _h.CallAsync(personal)).Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task AC29_Parity_PersonalTokenAndOAuth_SameResults_OAuthSwitchOnlyAffectsOAuth()
    {
        var admin = _h.App.AsUser();
        var module = await CreateModule(admin);
        var titleKey = await TitleKey(admin, module);
        await Activate(admin, module);
        (await admin.PostAsJsonAsync($"{Base}/modules/{module}/records", new { values = new Dictionary<string, object> { [titleKey] = "對照單" } }))
            .StatusCode.Should().Be(HttpStatusCode.Created);

        var (personal, personalId) = IssueToken(_h.App, "admin");
        var (access, _, _) = await _h.ConnectAsync("admin");
        var grantId = Grant().Id;

        async Task<(string Query, string Describe)> Results(string token)
        {
            await using var mcp = await ConnectAsync(_h.App, token);
            var q = (await mcp.CallToolAsync("query_records", new Dictionary<string, object?> { ["moduleKey"] = module })).StructuredContent!.Value;
            var d = (await mcp.CallToolAsync("describe_module", new Dictionary<string, object?> { ["moduleKey"] = module })).StructuredContent!.Value;
            q.TryGetProperty("error", out _).Should().BeFalse(q.GetRawText());
            return (q.GetRawText(), d.GetRawText());
        }
        (await Results(access)).Should().Be(await Results(personal));

        var calls = Query(_h.App, db => db.Set<AuditLogEntry>().Where(a => a.Action == "mcp.queryRecords").ToList());
        calls.Select(c => (c.Channel, c.TokenId)).Should().BeEquivalentTo([(AuditChannel.Mcp, (long?)personalId), (AuditChannel.Mcp, (long?)grantId)]);
        var list = await JsonOf(await admin.GetAsync($"{Base}/me/mcp/tokens"));
        var card = list.EnumerateArray().Single(t => t.GetProperty("id").GetInt64() == grantId);
        (card.GetProperty("kind").GetString(), card.GetProperty("redirectHost").GetString()).Should().Be(("oauth", "claude.ai"));
        card.GetProperty("todayCalls").GetInt32().Should().Be(2);

        SetPolicy(_h.App, PolicyCatalog.McpOAuthEnabled, "false");
        var denied = await RawPostAsync(_h.App.CreateClient(), access);
        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await JsonOf(denied)).GetProperty("code").GetString().Should().Be("oauthDisabled");
        (await _h.CallAsync(personal)).Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task RevokeEndpoint_RevokesWholeGrant_UnknownStill200()
    {
        var (access, refresh, _) = await _h.ConnectAsync();
        var other = await _h.Anon().PostAsync(McpOAuthEndpoints.RevokePath, new FormUrlEncodedContent(
            [new("token", access), new("client_id", "https://claude.ai/other.json")]));
        other.StatusCode.Should().Be(HttpStatusCode.OK);
        Grant().RevokedUtc.Should().BeNull("不屬於這個 client 不撤銷");

        (await _h.Anon().PostAsync(McpOAuthEndpoints.RevokePath, new FormUrlEncodedContent([new("token", "fwa_unknown")])))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        (await _h.Anon().PostAsync(McpOAuthEndpoints.RevokePath, new FormUrlEncodedContent(
            [new("token", access), new("client_id", OAuthHarness.ClientId)]))).StatusCode.Should().Be(HttpStatusCode.OK);
        Grant().RevokeReason.Should().Be(McpRevokeReason.Client);
        Audits("mcp.token.revoke").Should().ContainSingle().Which.TargetId.Should().Be(UserId);
        (await OAuthHarness.ErrorOf(await _h.RefreshAsync(refresh))).Should().Be("invalid_grant");
    }

    [Fact]
    public async Task RevokeExisting_ReplacesOldGrantOnlyAtExchange()
    {
        var (oldAccess, _, _) = await _h.ConnectAsync();
        var code = await _h.CodeAsync(revokeExisting: true);
        (await _h.CallAsync(oldAccess)).Should().Be(HttpStatusCode.OK, "同意後、換發前舊連線照常");
        (await _h.ExchangeAsync(code)).StatusCode.Should().Be(HttpStatusCode.OK);
        Query(_h.App, db => db.Set<McpToken>().Where(t => t.Kind == McpTokenKind.Oauth).Select(t => t.RevokeReason).ToList())
            .Should().BeEquivalentTo(new McpRevokeReason?[] { McpRevokeReason.Replaced, null });
        (await _h.CallAsync(oldAccess)).Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task PolicyOffDuringRefresh_FailsWithoutRevoking_ExchangeAuditsPolicyDenied()
    {
        var (_, refresh, _) = await _h.ConnectAsync();
        var code = await _h.CodeAsync();
        SetPolicy(_h.App, PolicyCatalog.McpOAuthAllowedHosts, "chatgpt.com");
        (await OAuthHarness.ErrorOf(await _h.RefreshAsync(refresh))).Should().Be("invalid_grant");
        Grant().RevokedUtc.Should().BeNull();
        (await OAuthHarness.ErrorOf(await _h.ExchangeAsync(code))).Should().Be("invalid_grant");
        Audits("mcp.oauth.exchange").Should().Contain(a => a.ReasonCode == "policyDenied");

        SetPolicy(_h.App, PolicyCatalog.McpOAuthAllowedHosts, null);
        (await _h.RefreshAsync(refresh)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task LimitReachedBetweenApproveAndExchange_ExchangeRejected()
    {
        SetPolicy(_h.App, PolicyCatalog.McpTokenMaxPerUser, "1");
        var code = await _h.CodeAsync();
        IssueToken(_h.App);
        (await OAuthHarness.ErrorOf(await _h.ExchangeAsync(code))).Should().Be("invalid_grant");
        Audits("mcp.oauth.exchange").Should().Contain(a => a.ReasonCode == "limitReached");
    }

    [Fact]
    public async Task AccessTokenExpires_After1Hour_GrantExpiryCaps()
    {
        var (access, _, _) = await _h.ConnectAsync();
        _h.App.Time.Advance(TimeSpan.FromMinutes(61));
        (await _h.CallAsync(access)).Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Purge_RemovesFinishedCodesAndExpiredAccess_KeepsRotatedRefreshUntilGrantEnds()
    {
        var (_, r1, _) = await _h.ConnectAsync();
        (await _h.RefreshAsync(r1)).StatusCode.Should().Be(HttpStatusCode.OK);
        _h.App.Time.Advance(TimeSpan.FromDays(2));
        await RunUpkeepAsync();
        Query(_h.App, db => (db.Set<McpOAuthCode>().Count(), db.Set<McpOAuthToken>().Count(t => t.Kind == McpOAuthTokenKind.Access),
            db.Set<McpOAuthToken>().Count(t => t.Kind == McpOAuthTokenKind.Refresh))).Should().Be((0, 0, 2));

        Db(_h.App, db => db.Set<McpToken>().Single(t => t.Kind == McpTokenKind.Oauth).RevokedUtc = DateTime.UtcNow);
        await RunUpkeepAsync();
        Query(_h.App, db => db.Set<McpOAuthToken>().Count()).Should().Be(0);
    }

    /// <summary>以測試時鐘的現在跑一次 <c>ops.upkeep</c>（照 <c>AuditApiTests.UpkeepRunner</c>）。</summary>
    private async Task RunUpkeepAsync()
    {
        var clock = new ManualClock(_h.Now);
        var runner = SchedulerTestKit.Runner(_h.App, clock, _h.App.Services.GetServices<IScheduledJob>().Where(j => j.Key == "ops.upkeep"));
        await runner.EnsureJobsAsync(CancellationToken.None);
        await SchedulerTestKit.Update(_h.App, "ops.upkeep", j => j.NextDueUtc = _h.Now.UtcDateTime);
        await runner.TickAsync(CancellationToken.None);
    }
}
