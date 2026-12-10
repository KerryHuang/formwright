using System.Net;
using DynamicModules.Application.Dynamic.McpService.OAuth;
using DynamicModules.Domain.Policies;
using DynamicModules.WebAPI.Mcp;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic.Mcp;

/// <summary>mcp4a metadata、可用條件與授權端點（mcp4 設計 §6.2–§6.6；AC-01–AC-10）。</summary>
public class McpOAuthAuthorizeApiTests
{
    private static readonly string[] MetadataPaths =
        [McpOAuthEndpoints.ProtectedResourcePath, McpOAuthEndpoints.ProtectedResourcePath + "/mcp", McpOAuthEndpoints.AuthorizationServerPath];

    [Fact]
    public async Task AC01_Metadata()
    {
        using var h = new OAuthHarness(enable: false);
        var c = h.Anon();
        var prm1 = await c.GetAsync(MetadataPaths[0]);
        var prm2 = await c.GetAsync(MetadataPaths[1]);
        prm1.StatusCode.Should().Be(HttpStatusCode.OK);
        prm1.Headers.CacheControl!.MaxAge.Should().Be(TimeSpan.FromSeconds(300));
        (await prm1.Content.ReadAsStringAsync()).Should().Be(await prm2.Content.ReadAsStringAsync());
        var prm = await JsonOf(prm1);
        prm.GetProperty("resource").GetString().Should().Be(OAuthHarness.Resource);
        prm.GetProperty("authorization_servers").EnumerateArray().Select(e => e.GetString()).Should().Equal(OAuthHarness.Site);
        prm.GetProperty("scopes_supported").EnumerateArray().Select(e => e.GetString())
            .Should().Equal("business.read", "business.write", "design.read", "design.write");

        var asRes = await c.GetAsync(MetadataPaths[2]);
        asRes.Headers.CacheControl!.MaxAge.Should().Be(TimeSpan.FromSeconds(300));
        var meta = await JsonOf(asRes);
        meta.GetProperty("issuer").GetString().Should().Be(OAuthHarness.Site);
        meta.GetProperty("authorization_endpoint").GetString().Should().Be(OAuthHarness.Site + "/oauth/authorize");
        meta.GetProperty("token_endpoint").GetString().Should().Be(OAuthHarness.Site + "/oauth/token");
        meta.GetProperty("revocation_endpoint").GetString().Should().Be(OAuthHarness.Site + "/oauth/revoke");
        meta.GetProperty("code_challenge_methods_supported").EnumerateArray().Select(e => e.GetString()).Should().Equal("S256");
        meta.GetProperty("token_endpoint_auth_methods_supported").EnumerateArray().Select(e => e.GetString()).Should().Equal("none");
        meta.GetProperty("client_id_metadata_document_supported").GetBoolean().Should().BeTrue();
        meta.GetProperty("authorization_response_iss_parameter_supported").GetBoolean().Should().BeTrue();
        meta.TryGetProperty("registration_endpoint", out _).Should().BeFalse();
        meta.GetProperty("scopes_supported").EnumerateArray().Select(e => e.GetString()).Should().Contain("offline_access");
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("http://example.test", false)]
    [InlineData("https://example.test/fw", false)]
    [InlineData("https://example.test", true)]
    public async Task AC02_Unavailable_404_And_PlainBearer(string? publicUrl, bool demo)
    {
        using var h = new OAuthHarness(publicUrl: publicUrl, settings: new() { ["Demo:LoginEnabled"] = demo ? "true" : "false" });
        var c = h.Anon();
        foreach (var path in MetadataPaths) (await c.GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.NotFound, path);
        (await c.GetAsync(OAuthHarness.AuthorizeUrl())).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await h.TokenAsync(("grant_type", "authorization_code"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await c.PostAsync(McpOAuthEndpoints.RevokePath, new FormUrlEncodedContent([]))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await OAuthHarness.Inspect(h.User(), "x")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await OAuthHarness.Deny(h.User(), "x")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var mcp = await McpTestKit.RawPostAsync(h.App.CreateClient(), null);
        mcp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        mcp.Headers.WwwAuthenticate.ToString().Should().Be("Bearer");
    }

    [Fact]
    public async Task AC03_Available_401_Carries_ResourceMetadata()
    {
        using var h = new OAuthHarness(enable: false);
        var mcp = await McpTestKit.RawPostAsync(h.App.CreateClient(), null);
        mcp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        mcp.Headers.WwwAuthenticate.ToString()
            .Should().Be("Bearer resource_metadata=\"https://example.test/.well-known/oauth-protected-resource/mcp\"");
    }

    [Fact]
    public async Task AC04_ClientHostNotAllowed_ErrorPage_NoFetch()
    {
        using var h = new OAuthHarness();
        var location = await h.AuthorizeAsync(OAuthHarness.AuthorizeUrl(clientId: "https://evil.example/client.json",
            redirect: "https://evil.example/cb"));
        location.Should().Be(OAuthHarness.Site + "/account/ai-connect#error=clientNotAllowed&host=evil.example");
        h.Cimd.Calls.Should().Be(0);
        h.Dns.Calls.Should().Be(0);
    }

    public static TheoryData<string, string, string?> BadDocs => new()
    {
        { "client_id 不同", OAuthHarness.Doc("https://claude.ai/other.json", [OAuthHarness.Redirect]), null },
        { "缺 redirect_uris", OAuthHarness.Doc(OAuthHarness.ClientId, null), null },
        { "client_secret_basic", OAuthHarness.Doc(OAuthHarness.ClientId, [OAuthHarness.Redirect], extra: "\"token_endpoint_auth_method\":\"client_secret_basic\""), null },
        { "超過 5 KB", OAuthHarness.Doc(OAuthHarness.ClientId, [OAuthHarness.Redirect], extra: "\"pad\":\"" + new string('x', 5200) + "\""), null },
        { "不是 JSON", OAuthHarness.Doc(OAuthHarness.ClientId, [OAuthHarness.Redirect]), "text/html" },
    };

    [Theory]
    [MemberData(nameof(BadDocs))]
    public async Task AC05_BadClientMetadata(string _, string json, string? contentType)
    {
        using var h = new OAuthHarness();
        h.Cimd.ServeJson(OAuthHarness.ClientId, json, contentType ?? "application/json");
        (await h.AuthorizeAsync(OAuthHarness.AuthorizeUrl())).Should().Be(OAuthHarness.Site + "/account/ai-connect#error=clientMetadataInvalid");
    }

    [Fact]
    public async Task AC05_Redirect_NotFollowed()
    {
        using var h = new OAuthHarness();
        h.Cimd.Serve(OAuthHarness.ClientId, _ =>
        {
            var res = new HttpResponseMessage(HttpStatusCode.Found);
            res.Headers.Location = new Uri("https://claude.ai/moved.json");
            return Task.FromResult(res);
        });
        h.Cimd.ServeJson("https://claude.ai/moved.json", OAuthHarness.Doc(OAuthHarness.ClientId, [OAuthHarness.Redirect]));
        (await h.AuthorizeAsync(OAuthHarness.AuthorizeUrl())).Should().EndWith("#error=clientMetadataInvalid");
        h.Cimd.Calls.Should().Be(1);
    }

    [Fact]
    public async Task AC05_Timeout()
    {
        using var h = new OAuthHarness();
        h.Cimd.Serve(OAuthHarness.ClientId, async ct =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        (await h.AuthorizeAsync(OAuthHarness.AuthorizeUrl())).Should().EndWith("#error=clientMetadataInvalid");
    }

    [Theory]
    [InlineData("172.16.0.5")]
    [InlineData("127.0.0.1")]
    [InlineData("169.254.169.254")]
    [InlineData("fd00::1")]
    public async Task AC06_PrivateAddress_NoConnection(string address)
    {
        using var h = new OAuthHarness();
        h.Dns.Addresses = [IPAddress.Parse("1.1.1.1"), IPAddress.Parse(address)];
        (await h.AuthorizeAsync(OAuthHarness.AuthorizeUrl())).Should().EndWith("#error=clientMetadataInvalid");
        h.Cimd.Calls.Should().Be(0);
    }

    [Theory]
    [InlineData("https://claude.ai/api/test/other")]
    [InlineData("https://evil.example/cb")]
    public async Task AC07_RedirectNotTrusted_NoRedirectBack(string redirect)
    {
        using var h = new OAuthHarness();
        // 第二個是 CIMD 有登記、但主機不在允許清單
        h.Cimd.ServeJson(OAuthHarness.ClientId, OAuthHarness.Doc(OAuthHarness.ClientId, [OAuthHarness.Redirect, "https://evil.example/cb"]));
        (await h.AuthorizeAsync(OAuthHarness.AuthorizeUrl(redirect: redirect))).Should().Be(OAuthHarness.Site + "/account/ai-connect#error=redirectUriInvalid");
    }

    [Fact]
    public async Task AC08_Loopback()
    {
        using var h = new OAuthHarness();
        h.Cimd.ServeJson(OAuthHarness.ClientId, OAuthHarness.Doc(OAuthHarness.ClientId, ["http://127.0.0.1/callback", "http://localhost/callback"]));
        (await h.AuthorizeAsync(OAuthHarness.AuthorizeUrl(redirect: "http://127.0.0.1:53111/callback"))).Should().EndWith("#error=redirectUriInvalid");

        McpTestKit.SetPolicy(h.App, PolicyCatalog.McpOAuthAllowLoopback, "true");
        (await h.AuthorizeAsync(OAuthHarness.AuthorizeUrl(redirect: "http://127.0.0.1:53111/callback"))).Should().Contain("#t=");
        (await h.AuthorizeAsync(OAuthHarness.AuthorizeUrl(redirect: "http://localhost:3118/callback"))).Should().Contain("#t=");
        (await h.AuthorizeAsync(OAuthHarness.AuthorizeUrl(redirect: "http://localhost:3118/other"))).Should().EndWith("#error=redirectUriInvalid");
    }

    [Fact]
    public async Task AC09_AfterRedirectTrusted_ErrorsGoBackToClient()
    {
        using var h = new OAuthHarness();
        var noChallenge = await h.AuthorizeAsync(OAuthHarness.AuthorizeUrl(challenge: null, state: "abc"));
        noChallenge.Should().StartWith(OAuthHarness.Redirect + "?");
        (OAuthHarness.QueryOf(noChallenge, "error"), OAuthHarness.QueryOf(noChallenge, "state"), OAuthHarness.QueryOf(noChallenge, "iss"))
            .Should().Be(("invalid_request", "abc", OAuthHarness.Site));

        var plain = await h.AuthorizeAsync(OAuthHarness.AuthorizeUrl(method: "plain", state: "abc"));
        OAuthHarness.QueryOf(plain, "error").Should().Be("invalid_request");

        var target = await h.AuthorizeAsync(OAuthHarness.AuthorizeUrl(resource: "https://other.test/mcp", state: "abc"));
        (OAuthHarness.QueryOf(target, "error"), OAuthHarness.QueryOf(target, "state")).Should().Be(("invalid_target", "abc"));

        var noState = await h.AuthorizeAsync(OAuthHarness.AuthorizeUrl(responseType: "token", state: null));
        OAuthHarness.QueryOf(noState, "state").Should().BeNull();
        OAuthHarness.QueryOf(noState, "iss").Should().Be(OAuthHarness.Site);
    }

    /// <summary>§14.3 B-04：state 超過上限不導回（錯誤回應要原樣帶回 state，做不到就不送），顯示 Formwright 錯誤畫面。</summary>
    [Fact]
    public async Task StateTooLong_ErrorPage_NoRedirectBack()
    {
        using var h = new OAuthHarness();
        var location = await h.AuthorizeAsync(OAuthHarness.AuthorizeUrl(state: new string('a', AuthorizeMcpOAuthHandler.StateMax + 1)));
        location.Should().Be(OAuthHarness.Site + "/account/ai-connect#error=oauthRequestInvalid");
    }

    /// <summary>
    /// 授權端點不能發出自己解不開的憑證：state 在上限內，但 JSON 跳脫（&lt; → \u003C）加上加密後超過憑證上限時，
    /// 在 redirect 已可信的階段導回 <c>invalid_request</c>（帶回 state）；上限內的一般 state 照常能用。
    /// </summary>
    [Fact]
    public async Task TicketTooLong_InvalidRequestBackToClient_NormalMaxStateStillWorks()
    {
        using var h = new OAuthHarness();
        var state = new string('<', AuthorizeMcpOAuthHandler.StateMax);
        var location = await h.AuthorizeAsync(OAuthHarness.AuthorizeUrl(state: state));
        location.Should().StartWith(OAuthHarness.Redirect + "?");
        (OAuthHarness.QueryOf(location, "error"), OAuthHarness.QueryOf(location, "state")).Should().Be(("invalid_request", state));

        var ok = await h.AuthorizeAsync(OAuthHarness.AuthorizeUrl(state: new string('a', AuthorizeMcpOAuthHandler.StateMax)));
        ok.Should().StartWith(OAuthHarness.Site + "/account/ai-connect#t=");
        var ticket = OAuthHarness.Fragment(ok, "t")!;
        (await OAuthHarness.Inspect(h.User(), ticket)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task AC10_Success_And_MetadataCached()
    {
        using var h = new OAuthHarness();
        var first = await h.AuthorizeAsync(OAuthHarness.AuthorizeUrl(resource: OAuthHarness.Resource + "/"));
        first.Should().StartWith(OAuthHarness.Site + "/account/ai-connect#t=");
        await h.AuthorizeAsync(OAuthHarness.AuthorizeUrl());
        h.Cimd.Calls.Should().Be(1);

        // 快取到期（沒寫 max-age 是 1 小時）後才再抓
        h.App.Time.Advance(TimeSpan.FromMinutes(61));
        await h.AuthorizeAsync(OAuthHarness.AuthorizeUrl());
        h.Cimd.Calls.Should().Be(2);
    }

    [Fact]
    public async Task DuplicateParameter_400_NoRedirect()
    {
        using var h = new OAuthHarness();
        var res = await h.Anon().GetAsync(OAuthHarness.AuthorizeUrl() + "&state=again");
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task PolicyUnreadable_ErrorPage()
    {
        using var h = new OAuthHarness();
        McpTestKit.SetPolicy(h.App, PolicyCatalog.McpOAuthAllowedHosts, "not a host!");
        (await h.AuthorizeAsync(OAuthHarness.AuthorizeUrl())).Should().Be(OAuthHarness.Site + "/account/ai-connect#error=oauthPolicyInvalid");
    }

    [Fact]
    public async Task FailuresBeforeRedirectTrusted_AreThrottledPerIp()
    {
        using var h = new OAuthHarness();
        var c = h.Anon();
        for (var i = 0; i < McpAuthThrottle.IpMax; i++)
            (await c.GetAsync(OAuthHarness.AuthorizeUrl(clientId: "https://evil.example/c.json"))).StatusCode.Should().Be(HttpStatusCode.Redirect);
        var blocked = await c.GetAsync(OAuthHarness.AuthorizeUrl());
        blocked.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        // 分區獨立：/mcp 的權杖認證不受 OAuth 端點的失敗影響
        (await McpTestKit.RawPostAsync(h.App.CreateClient(), null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }
}
