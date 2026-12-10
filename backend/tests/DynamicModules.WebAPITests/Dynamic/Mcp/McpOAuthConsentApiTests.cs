using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Application.Common.Audit;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Policies;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.Mcp.McpTestKit;

namespace DynamicModules.WebAPITests.Dynamic.Mcp;

/// <summary>同意頁 inspect／approve／deny（mcp4 設計 §7；AC-11–AC-17）。</summary>
[Trait("Category", "Postgres")]
public class McpOAuthConsentApiTests : IDisposable
{
    private const string Password = "consent-pass-1";
    private readonly OAuthHarness _h = new();

    public void Dispose() => _h.Dispose();

    private static async Task<string?> Code(HttpResponseMessage res) => (await JsonOf(res)).TryGetProperty("code", out var c) ? c.GetString() : null;

    private List<AuditLogEntry> Audits(string action) => Query(_h.App, db => db.Set<AuditLogEntry>().Where(a => a.Action == action).ToList());

    private async Task<JsonElement> InspectOk(string ticket, HttpClient? c = null)
    {
        var res = await OAuthHarness.Inspect(c ?? _h.User(), ticket);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private static string? Blocked(JsonElement e) => e.TryGetProperty("blocked", out var b) ? b.GetString() : null;

    [Fact]
    public async Task AC11_Inspect_BlockedReasons()
    {
        var ticket = await _h.TicketAsync();
        Blocked(await InspectOk(ticket)).Should().BeNull();

        SetPolicy(_h.App, PolicyCatalog.McpOAuthEnabled, "false");
        Blocked(await InspectOk(ticket)).Should().Be("oauthDisabled");
        SetPolicy(_h.App, PolicyCatalog.McpOAuthEnabled, "true");

        EnableMcp(_h.App, $"user:{OtherUserId}");
        Blocked(await InspectOk(ticket)).Should().Be("notAllowed");
        SetPolicy(_h.App, PolicyCatalog.McpAllowedGroups, null);

        EnsureUser(_h.App, UserId, u => u.IsDemoAccount = true);
        Blocked(await InspectOk(ticket)).Should().Be("accountBlocked");
        EnsureUser(_h.App, UserId, u => u.IsDemoAccount = false);

        SetPolicy(_h.App, PolicyCatalog.McpOAuthAllowedHosts, "chatgpt.com");
        var host = await InspectOk(ticket);
        (Blocked(host), host.GetProperty("host").GetString()).Should().Be(("clientNotAllowed", "claude.ai"));
        SetPolicy(_h.App, PolicyCatalog.McpOAuthAllowedHosts, null);

        SetPolicy(_h.App, PolicyCatalog.McpOAuthAllowLoopback, "maybe");
        Blocked(await InspectOk(ticket)).Should().Be("oauthPolicyInvalid");
        SetPolicy(_h.App, PolicyCatalog.McpOAuthAllowLoopback, null);

        _h.App.Time.Advance(TimeSpan.FromMinutes(11));
        var expired = await OAuthHarness.Inspect(_h.User(), ticket);
        expired.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Code(expired)).Should().Be("oauthRequestExpired");

        var garbage = await OAuthHarness.Inspect(_h.User(), "not-a-ticket");
        (await Code(garbage)).Should().Be("oauthRequestExpired");
    }

    [Fact]
    public async Task AC12_Inspect_ScopesAndDefaults()
    {
        var ticket = await _h.TicketAsync("business.read business.write design.read offline_access");
        var e = await InspectOk(ticket);
        e.GetProperty("scopes").EnumerateArray().Select(s => s.GetString()).Should().Equal("business.read", "business.write");
        e.GetProperty("defaultScopes").EnumerateArray().Select(s => s.GetString()).Should().Equal("business.read");
        (e.GetProperty("clientName").GetString(), e.GetProperty("clientHost").GetString(), e.GetProperty("redirectHost").GetString(),
            e.GetProperty("loopback").GetBoolean()).Should().Be(("Claude", "claude.ai", "claude.ai", false));
        (e.GetProperty("userId").GetString(), e.GetProperty("reauthRequired").GetBoolean(), e.GetProperty("existingCount").GetInt32())
            .Should().Be((UserId, false, 0));
        e.GetProperty("maxPerUser").GetInt32().Should().Be(10);

        // 要求的範圍全都不能發
        var design = await _h.TicketAsync("design.read design.write");
        Blocked(await InspectOk(design)).Should().Be("noIssuableScope");
    }

    [Fact]
    public async Task AC13_Approve_ScopeAndExpiryValidation()
    {
        var ticket = await _h.TicketAsync("business.read business.write design.read");
        var c = _h.User();
        var missing = await OAuthHarness.Approve(c, ticket, ["business.write"]);
        missing.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Code(missing)).Should().Be("tokenScopeMissingRequired");

        var invalid = await OAuthHarness.Approve(c, ticket, ["business.read", "design.read"]);
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Code(invalid)).Should().Be("tokenScopeInvalid");

        var tooLong = await OAuthHarness.Approve(c, ticket, days: 91);
        tooLong.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await tooLong.Content.ReadAsStringAsync()).Should().Contain(OAuthHarness.ExpiresOn(90));
        Query(_h.App, db => db.Set<McpOAuthCode>().Count()).Should().Be(0);
    }

    [Fact]
    public async Task AC14_RecentSignIn_SkipsPassword_OtherwiseReauth()
    {
        EnsureUser(_h.App, UserId, u => u.PasswordHash = new PasswordHasher<AppUser>().HashPassword(new AppUser(), Password));

        var recent = await OAuthHarness.Approve(_h.User(authTime: _h.Now.AddMinutes(-3)), await _h.TicketAsync());
        recent.StatusCode.Should().Be(HttpStatusCode.OK, await recent.Content.ReadAsStringAsync());

        var old = _h.User(authTime: _h.Now.AddMinutes(-10));
        (await InspectOk(await _h.TicketAsync(), old)).GetProperty("reauthRequired").GetBoolean().Should().BeTrue();
        var noPassword = await OAuthHarness.Approve(old, await _h.TicketAsync());
        noPassword.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Code(noPassword)).Should().Be("reauthFailed");

        var noClaim = await OAuthHarness.Approve(_h.User(authTime: DateTimeOffset.MinValue), await _h.TicketAsync());
        (await Code(noClaim)).Should().Be("reauthFailed");

        var wrong = await OAuthHarness.Approve(old, await _h.TicketAsync(), password: "wrong-pass-1");
        wrong.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        Audits("account.reauthFailed").Should().NotBeEmpty();

        (await OAuthHarness.Approve(old, await _h.TicketAsync(), password: Password)).StatusCode.Should().Be(HttpStatusCode.OK);

        // 已綁雙因素：只帶密碼不帶碼 → 400
        EnsureUser(_h.App, UserId, u => u.TotpEnabledUtc = DateTime.UtcNow);
        (await InspectOk(await _h.TicketAsync(), old)).GetProperty("secondFactorRequired").GetBoolean().Should().BeTrue();
        var noCode = await OAuthHarness.Approve(old, await _h.TicketAsync(), password: Password);
        noCode.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    /// <summary>T-19：真實登入把 <c>authTime</c> 寫進 cookie，5 分鐘內同意免密碼，過了就要重新驗證。</summary>
    [Fact]
    public async Task AC14_RealCookieLogin_WritesAuthTime()
    {
        using var h = new OAuthHarness(realAuth: true);
        EnsureUser(h.App, UserId, u =>
        {
            u.PasswordHash = new PasswordHasher<AppUser>().HashPassword(new AppUser(), Password);
            u.MustChangePassword = false;
        });
        var c = h.Anon();
        (await c.PostAsJsonAsync("/api/v3/dynamic/auth/login", new { userId = UserId, password = Password })).StatusCode.Should().Be(HttpStatusCode.OK);

        (await InspectOk(await h.TicketAsync(), c)).GetProperty("reauthRequired").GetBoolean().Should().BeFalse();
        var approved = await OAuthHarness.Approve(c, await h.TicketAsync());
        approved.StatusCode.Should().Be(HttpStatusCode.OK, await approved.Content.ReadAsStringAsync());

        h.App.Time.Advance(TimeSpan.FromMinutes(6));
        (await InspectOk(await h.TicketAsync(), c)).GetProperty("reauthRequired").GetBoolean().Should().BeTrue();
        (await Code(await OAuthHarness.Approve(c, await h.TicketAsync()))).Should().Be("reauthFailed");
    }

    /// <summary>
    /// 改密碼重簽 cookie 不算重新登入（§14.3 B-01）：已綁雙因素、登入超過 5 分鐘的人只用舊密碼改密碼，
    /// 同意頁仍要重新驗證（含驗證碼），不能藉此略過第二因素。
    /// </summary>
    [Fact]
    public async Task AC14_ChangePassword_DoesNotRefreshAuthTime()
    {
        using var h = new OAuthHarness(realAuth: true);
        EnsureUser(h.App, UserId, u =>
        {
            u.PasswordHash = new PasswordHasher<AppUser>().HashPassword(new AppUser(), Password);
            u.MustChangePassword = false;
        });
        var c = h.Anon();
        (await c.PostAsJsonAsync("/api/v3/dynamic/auth/login", new { userId = UserId, password = Password })).StatusCode.Should().Be(HttpStatusCode.OK);
        h.App.Time.Advance(TimeSpan.FromMinutes(6));

        var changed = await c.PostAsJsonAsync("/api/v3/dynamic/auth/change-password", new { oldPassword = Password, newPassword = "Consent-New-Pass-9" });
        changed.StatusCode.Should().Be(HttpStatusCode.OK, await changed.Content.ReadAsStringAsync());

        (await InspectOk(await h.TicketAsync(), c)).GetProperty("reauthRequired").GetBoolean().Should().BeTrue();
        (await Code(await OAuthHarness.Approve(c, await h.TicketAsync()))).Should().Be("reauthFailed");
    }

    [Fact]
    public async Task AC15_SameTicketTwice_SecondConflict_OneCode()
    {
        var ticket = await _h.TicketAsync();
        (await OAuthHarness.Approve(_h.User(), ticket)).StatusCode.Should().Be(HttpStatusCode.OK);
        var again = await OAuthHarness.Approve(_h.User(), ticket);
        again.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await Code(again)).Should().Be("oauthRequestExpired");
        Query(_h.App, db => db.Set<McpOAuthCode>().Count()).Should().Be(1);
        // 用過的憑證 inspect 也當成過期
        (await Code(await OAuthHarness.Inspect(_h.User(), ticket))).Should().Be("oauthRequestExpired");
    }

    [Fact]
    public async Task AC16_PerUserLimit_RevokeExistingFreesTheSameClientSlot()
    {
        SetPolicy(_h.App, PolicyCatalog.McpTokenMaxPerUser, "2");
        IssueToken(_h.App);
        await _h.ConnectAsync();

        var blocked = await OAuthHarness.Approve(_h.User(), await _h.TicketAsync(), revokeExisting: false);
        blocked.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var body = await JsonOf(blocked);
        (body.GetProperty("code").GetString(), body.GetProperty("message").GetString()).Should().Match<(string?, string?)>(b =>
            b.Item1 == "tokenLimitReached" && b.Item2!.Contains('2'));

        var inspect = await InspectOk(await _h.TicketAsync());
        (inspect.GetProperty("existingCount").GetInt32(), inspect.GetProperty("activeCount").GetInt32()).Should().Be((1, 2));

        var allowed = await OAuthHarness.Approve(_h.User(), await _h.TicketAsync(), revokeExisting: true);
        allowed.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task AC17_Deny_RedirectsWithAccessDenied_Audited()
    {
        var ticket = await _h.TicketAsync(state: "s-77");
        var res = await OAuthHarness.Deny(_h.User(), ticket);
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        var url = (await JsonOf(res)).GetProperty("redirectUrl").GetString()!;
        url.Should().StartWith(OAuthHarness.Redirect + "?");
        (OAuthHarness.QueryOf(url, "error"), OAuthHarness.QueryOf(url, "state"), OAuthHarness.QueryOf(url, "iss"))
            .Should().Be(("access_denied", "s-77", OAuthHarness.Site));
        var row = Audits("mcp.oauth.deny").Should().ContainSingle().Subject;
        (row.Result, row.ReasonCode, row.TargetId).Should().Be((AuditResult.Denied, "userDenied", UserId));

        // 被擋時「返回 AI 服務」：原因是擋下原因
        SetPolicy(_h.App, PolicyCatalog.McpOAuthEnabled, "false");
        await OAuthHarness.Deny(_h.User(), await _h.TicketAsync());
        Audits("mcp.oauth.deny").Select(a => a.ReasonCode).Should().Contain("oauthDisabled");
    }

    [Fact]
    public async Task Approve_Success_RedirectAndAudit_NoSecretsInAudit()
    {
        var ticket = await _h.TicketAsync(state: "s-1");
        var res = await OAuthHarness.Approve(_h.User(), ticket, ["business.read", "business.write"]);
        var url = (await JsonOf(res)).GetProperty("redirectUrl").GetString()!;
        (OAuthHarness.QueryOf(url, "state"), OAuthHarness.QueryOf(url, "iss")).Should().Be(("s-1", OAuthHarness.Site));
        OAuthHarness.QueryOf(url, "code").Should().StartWith("fwo_");

        var row = Audits("mcp.oauth.approve").Should().ContainSingle().Subject;
        (row.Result, row.TargetId).Should().Be((AuditResult.Success, UserId));
        row.SummaryJson.Should().Contain("claude.ai").And.Contain("business.write").And.NotContain("fwo_");
    }

    [Fact]
    public async Task Blocked_Approve_403_WithCode()
    {
        var ticket = await _h.TicketAsync();
        SetPolicy(_h.App, PolicyCatalog.McpOAuthEnabled, "false");
        var res = await OAuthHarness.Approve(_h.User(), ticket);
        res.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Code(res)).Should().Be("oauthDisabled");
    }
}
