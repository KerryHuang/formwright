using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DynamicModules.Domain.Policies;
using DynamicModules.WebAPI.Mcp;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic.Mcp;

/// <summary>假的 CIMD 伺服器：依網址回應；沒登記的回 404。記錄被抓幾次（證明「沒有對外抓」與快取）。</summary>
internal sealed class FakeCimd : HttpMessageHandler
{
    private readonly ConcurrentDictionary<string, Func<CancellationToken, Task<HttpResponseMessage>>> _docs = new(StringComparer.Ordinal);
    private int _calls;

    public int Calls => _calls;

    public void Serve(string url, Func<CancellationToken, Task<HttpResponseMessage>> respond) => _docs[url] = respond;

    public void ServeJson(string url, string json, string contentType = "application/json", TimeSpan? maxAge = null) => Serve(url, _ =>
    {
        var res = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, contentType) };
        if (maxAge is { } age) res.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { MaxAge = age };
        return Task.FromResult(res);
    });

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Interlocked.Increment(ref _calls);
        return _docs.TryGetValue(request.RequestUri!.OriginalString, out var respond)
            ? respond(ct)
            : Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}

/// <summary>可替換的 DNS：預設解析到一個公開位址；測試改成私有網段模擬 SSRF（AC-06）。</summary>
internal sealed class FakeResolver : IMcpHostResolver
{
    public IPAddress[] Addresses { get; set; } = [IPAddress.Parse("1.1.1.1")];

    public int Calls { get; private set; }

    public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct)
    {
        Calls++;
        return Task.FromResult(Addresses);
    }
}

/// <summary>
/// AI 服務連接器（mcp4a）測試共用：站台網址 <see cref="Site"/>、出廠允許清單內的 client（claude.ai）、假 CIMD 與 DNS。
/// PKCE 用 RFC 7636 附錄 B 的向量。網址都是測試用的虛構路徑。
/// </summary>
internal sealed class OAuthHarness : IDisposable
{
    public const string Site = "https://example.test", Resource = Site + "/mcp";
    public const string ClientId = "https://claude.ai/oauth/test-client.json", Redirect = "https://claude.ai/api/test/callback";
    public const string Verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk", Challenge = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM";

    public FakeCimd Cimd { get; } = new();
    public FakeResolver Dns { get; } = new();
    public TestApp App { get; }

    /// <param name="realAuth">走真實 cookie 登入（驗 <c>authTime</c> claim 由登入寫入）；預設以 X-User 標頭驗證。</param>
    public OAuthHarness(bool enable = true, Dictionary<string, string?>? settings = null, string? publicUrl = Site, bool realAuth = false)
    {
        var all = new Dictionary<string, string?> { ["App:PublicUrl"] = publicUrl };
        foreach (var (k, v) in settings ?? []) all[k] = v;
        App = McpTestKit.NewApp(realAuth: realAuth, settings: all, services: s =>
        {
            s.AddSingleton<IMcpHostResolver>(Dns);
            s.AddHttpClient(HttpMcpClientMetadataSource.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => Cimd);
        });
        Cimd.ServeJson(ClientId, Doc(ClientId, [Redirect]));
        if (!enable) return;
        McpTestKit.EnableMcp(App);
        McpTestKit.SetPolicy(App, PolicyCatalog.McpOAuthEnabled, "true");
    }

    public void Dispose() => App.Dispose();

    public static string Doc(string clientId, string[]? redirects, string name = "Claude", string? extra = null) =>
        "{\"client_id\":" + JsonSerializer.Serialize(clientId) + ",\"client_name\":" + JsonSerializer.Serialize(name)
        + (redirects is null ? "" : ",\"redirect_uris\":" + JsonSerializer.Serialize(redirects)) + (extra is null ? "" : "," + extra) + "}";

    public DateTimeOffset Now => App.Time.GetUtcNow();

    public HttpClient Anon() => App.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    /// <param name="authTime">session 的登入時間；預設剛登入，給 <see cref="DateTimeOffset.MinValue"/> 表示沒有這個 claim（舊 cookie）。</param>
    public HttpClient User(string userId = McpTestKit.UserId, DateTimeOffset? authTime = null)
    {
        var c = Anon();
        c.DefaultRequestHeaders.Add("X-User", userId);
        var at = authTime ?? Now;
        if (at != DateTimeOffset.MinValue) c.DefaultRequestHeaders.Add("X-Auth-Time", at.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
        return c;
    }

    public static string AuthorizeUrl(string? clientId = ClientId, string? redirect = Redirect, string? challenge = Challenge, string? method = "S256",
        string? state = "st-1", string? scope = "business.read business.write", string? resource = null, string? responseType = "code")
    {
        var q = new List<string>();
        void Add(string k, string? v) { if (v is not null) q.Add(k + "=" + Uri.EscapeDataString(v)); }
        Add("response_type", responseType);
        Add("client_id", clientId);
        Add("redirect_uri", redirect);
        Add("code_challenge", challenge);
        Add("code_challenge_method", method);
        Add("state", state);
        Add("scope", scope);
        Add("resource", resource);
        return McpOAuthEndpoints.AuthorizePath + "?" + string.Join("&", q);
    }

    /// <summary>打授權端點，回 302 的 Location。</summary>
    public async Task<string> AuthorizeAsync(string url)
    {
        var res = await Anon().GetAsync(url);
        res.StatusCode.Should().Be(HttpStatusCode.Redirect, await res.Content.ReadAsStringAsync());
        return res.Headers.Location!.OriginalString;
    }

    public async Task<string> TicketAsync(string? scope = "business.read business.write", string? state = "st-1")
    {
        var location = await AuthorizeAsync(AuthorizeUrl(scope: scope, state: state));
        location.Should().StartWith(Site + "/account/ai-connect#t=");
        return Fragment(location, "t")!;
    }

    public static string? Fragment(string url, string key) => Pairs(url[(url.IndexOf('#') + 1)..]).GetValueOrDefault(key);

    public static string? QueryOf(string url, string key) => Pairs(new Uri(url).Query.TrimStart('?')).GetValueOrDefault(key);

    private static Dictionary<string, string> Pairs(string s) => s.Split('&', StringSplitOptions.RemoveEmptyEntries)
        .Select(p => p.Split('=', 2)).ToDictionary(p => Uri.UnescapeDataString(p[0]), p => p.Length > 1 ? Uri.UnescapeDataString(p[1]) : "");

    public static string ExpiresOn(int days) => DateOnly.FromDateTime(DateTime.Now).AddDays(days).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static Task<HttpResponseMessage> Inspect(HttpClient c, string ticket) => c.PostAsJsonAsync($"{Base}/me/mcp/oauth/inspect", new { ticket });

    public static Task<HttpResponseMessage> Approve(HttpClient c, string ticket, string[]? scopes = null, int days = 30, bool revokeExisting = true,
        string? password = null, string? code = null) =>
        c.PostAsJsonAsync($"{Base}/me/mcp/oauth/approve",
            new { ticket, scopes = scopes ?? ["business.read"], expiresOn = ExpiresOn(days), revokeExisting, password, code });

    public static Task<HttpResponseMessage> Deny(HttpClient c, string ticket) => c.PostAsJsonAsync($"{Base}/me/mcp/oauth/deny", new { ticket });

    /// <summary>授權端點 → 同意 → 取回授權碼。</summary>
    public async Task<string> CodeAsync(string userId = McpTestKit.UserId, string[]? scopes = null, bool revokeExisting = true)
    {
        var ticket = await TicketAsync();
        var res = await Approve(User(userId), ticket, scopes, revokeExisting: revokeExisting);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var redirect = (await JsonOf(res)).GetProperty("redirectUrl").GetString()!;
        redirect.Should().StartWith(Redirect + "?");
        return QueryOf(redirect, "code")!;
    }

    public Task<HttpResponseMessage> TokenAsync(params (string Key, string Value)[] form) =>
        Anon().PostAsync(McpOAuthEndpoints.TokenPath, new FormUrlEncodedContent(form.Select(f => new KeyValuePair<string, string>(f.Key, f.Value))));

    public Task<HttpResponseMessage> ExchangeAsync(string code, string verifier = Verifier, string redirect = Redirect, string clientId = ClientId) =>
        TokenAsync(("grant_type", "authorization_code"), ("code", code), ("redirect_uri", redirect), ("client_id", clientId), ("code_verifier", verifier));

    public Task<HttpResponseMessage> RefreshAsync(string refresh, string? scope = null, string clientId = ClientId) => scope is null
        ? TokenAsync(("grant_type", "refresh_token"), ("refresh_token", refresh), ("client_id", clientId))
        : TokenAsync(("grant_type", "refresh_token"), ("refresh_token", refresh), ("client_id", clientId), ("scope", scope));

    public static async Task<string?> ErrorOf(HttpResponseMessage res)
    {
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        return (await JsonOf(res)).GetProperty("error").GetString();
    }

    /// <summary>完整流程：授權 → 同意 → 換發，回 access、refresh。</summary>
    public async Task<(string Access, string Refresh, JsonElement Body)> ConnectAsync(string userId = McpTestKit.UserId, string[]? scopes = null)
    {
        var res = await ExchangeAsync(await CodeAsync(userId, scopes));
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var body = await JsonOf(res);
        return (body.GetProperty("access_token").GetString()!, body.GetProperty("refresh_token").GetString()!, body);
    }

    /// <summary>以 OAuth access token 打 <c>/mcp</c> 的 tools/list，回狀態碼。</summary>
    public async Task<HttpStatusCode> CallAsync(string token) =>
        (await McpTestKit.RawPostAsync(App.CreateClient(), token)).StatusCode;
}
