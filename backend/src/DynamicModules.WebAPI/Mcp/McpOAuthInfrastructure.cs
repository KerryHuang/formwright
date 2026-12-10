using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.McpService.OAuth;
using DynamicModules.Domain.Mcp;
using DynamicModules.WebAPI.Security;
using Microsoft.AspNetCore.DataProtection;

namespace DynamicModules.WebAPI.Mcp;

/// <summary>
/// OAuth 的可用條件（mcp4 設計 §6.2，T-06）：站台網址有設、是 https、沒有路徑、query、fragment，而且沒開 <c>Demo:LoginEnabled</c>。
/// 只看部署設定、不讀政策與資料庫。issuer＝站台網址去掉結尾斜線，canonical resource＝issuer＋<c>/mcp</c>。
/// </summary>
public static class McpOAuthAvailability
{
    /// <summary>判斷唯一一份：不成立時同時回原因代碼，給 <c>me/mcp</c> 的畫面說明用（§10.2）。Demo 站回 <c>disabled</c>。</summary>
    public static McpOAuthDeployment Check(IConfiguration config, AuthSettings auth)
    {
        if (auth.DemoLoginEnabled) return McpOAuthDeployment.Blocked(McpOAuthStatus.Disabled);
        if (SitePublicUrl.Read(config) is not { } url || !Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps)
            return McpOAuthDeployment.Blocked(McpOAuthStatus.NoPublicHttpsUrl);
        if (u.AbsolutePath != "/" || u.Query.Length > 0 || u.Fragment.Length > 0 || u.UserInfo.Length > 0)
            return McpOAuthDeployment.Blocked(McpOAuthStatus.PublicUrlHasPath);
        var issuer = u.GetLeftPart(UriPartial.Authority);
        return new McpOAuthDeployment(new McpOAuthSite(issuer, issuer + McpEndpoints.Path), null);
    }

    public static McpOAuthSite? Site(IConfiguration config, AuthSettings auth) => Check(config, auth).Site;

    public static McpOAuthSite? Site(HttpContext ctx) =>
        Site(ctx.RequestServices.GetRequiredService<IConfiguration>(), ctx.RequestServices.GetRequiredService<AuthSettings>());
}

/// <summary>同意請求憑證的加密（purpose <c>mcp-oauth-request</c>，§6.4 第 7 點）；解不開、過長、格式不對回 null（fail closed）。</summary>
public sealed class DataProtectionMcpOAuthRequestCodec(IDataProtectionProvider provider) : IMcpOAuthRequestCodec
{
    public const string Purpose = "mcp-oauth-request";

    /// <summary>技術限制：憑證放在網址 <c>#</c> 後面，超過就當成無效（redirect、state、client 名稱都有長度上限）。</summary>
    public const int MaxLength = 8192;

    private readonly IDataProtector _protector = provider.CreateProtector(Purpose);

    public string? Protect(McpOAuthRequestTicket ticket)
    {
        var value = _protector.Protect(JsonSerializer.Serialize(ticket));
        return value.Length > MaxLength ? null : value;
    }

    public McpOAuthRequestTicket? TryUnprotect(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxLength) return null;
        try
        {
            return JsonSerializer.Deserialize<McpOAuthRequestTicket>(_protector.Unprotect(value)) is
                { ClientId.Length: > 0, RedirectUri.Length: > 0, Nonce.Length: > 0, CodeChallenge.Length: > 0, Scopes: not null } t ? t : null;
        }
        catch (Exception e) when (e is CryptographicException or JsonException or FormatException)
        {
            return null;
        }
    }
}

/// <summary>DNS 解析（可替換：測試以假的解析器模擬解析到私有網段，AC-06）。</summary>
public interface IMcpHostResolver
{
    Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct);
}

public sealed class DnsMcpHostResolver : IMcpHostResolver
{
    public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) => Dns.GetHostAddressesAsync(host, ct);
}

/// <summary>
/// 抓 CIMD（§6.5；寫死清單：安全）：只抓 https 443；先解析 DNS，任一位址不是公開位址（<see cref="McpOAuth.IsPublicAddress"/>）就不連線；
/// 連線時只連這次檢查過的位址（擋 DNS rebinding）；不用 proxy、不跟隨轉址；連線與讀取合計 5 秒、回應上限 5 KB、Content-Type 要是 JSON。
/// 成功的結果照 <c>Cache-Control: max-age</c> 快取（5 分鐘到 24 小時，沒寫 1 小時）；失敗不快取。單一實例記憶體快取。
/// </summary>
public sealed class HttpMcpClientMetadataSource(
    IHttpClientFactory factory, IMcpHostResolver resolver, McpClientMetadataCache cache, TimeProvider time, ILogger<HttpMcpClientMetadataSource> logger)
    : IMcpClientMetadataSource
{
    public const string HttpClientName = "mcp-cimd";

    /// <summary>連線回呼取「已檢查過的位址」的鍵。</summary>
    public static readonly HttpRequestOptionsKey<IPAddress[]> VettedAddresses = new("formwright.mcp.vettedAddresses");

    public async Task<McpClientMetadata?> GetAsync(Uri clientId, CancellationToken ct)
    {
        var key = clientId.OriginalString;
        var now = time.GetUtcNow();
        if (cache.TryGet(key, now) is { } hit) return hit;
        if (clientId.Scheme != Uri.UriSchemeHttps || clientId.Port != 443) return null;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(McpOAuth.CimdTimeout);
        try
        {
            var addresses = await resolver.ResolveAsync(clientId.DnsSafeHost, timeout.Token);
            if (addresses.Length == 0 || addresses.Any(a => !McpOAuth.IsPublicAddress(a)))
            {
                logger.LogWarning("CIMD 主機 {Host} 解析到非公開位址，不連線", clientId.Host);
                return null;
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, clientId);
            request.Options.Set(VettedAddresses, addresses);
            request.Headers.Accept.ParseAdd("application/json");
            using var response = await factory.CreateClient(HttpClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode != HttpStatusCode.OK) return null;
            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (mediaType is null || !(mediaType == "application/json" || mediaType.EndsWith("+json", StringComparison.Ordinal))) return null;
            if (response.Content.Headers.ContentLength > McpOAuth.CimdMaxBytes) return null;

            var json = await ReadLimitedAsync(response.Content, timeout.Token);
            if (json is null) return null;
            var metadata = McpOAuth.ParseClientMetadata(json, key);
            if (metadata is null) return null;

            var maxAge = response.Headers.CacheControl?.MaxAge ?? McpOAuth.CimdCacheDefault;
            var ttl = maxAge < McpOAuth.CimdCacheMin ? McpOAuth.CimdCacheMin : maxAge > McpOAuth.CimdCacheMax ? McpOAuth.CimdCacheMax : maxAge;
            var stored = time.GetUtcNow();
            cache.Set(key, metadata, stored + ttl, stored);
            return metadata;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or SocketException or IOException
                                      && !ct.IsCancellationRequested)
        {
            logger.LogWarning("CIMD 抓取失敗：{Host}（{Error}）", clientId.Host, e.GetType().Name);
            return null;
        }
    }

    /// <summary>讀到上限＋1 位元組就停；超過上限回 null。</summary>
    private static async Task<string?> ReadLimitedAsync(HttpContent content, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        var buffer = new byte[McpOAuth.CimdMaxBytes + 1];
        var total = 0;
        int read;
        while (total < buffer.Length && (read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct)) > 0) total += read;
        if (total > McpOAuth.CimdMaxBytes) return null;
        try
        {
            return new UTF8Encoding(false, true).GetString(buffer, 0, total);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    /// <summary>正式的連線 handler：不用 proxy、不跟隨轉址、不帶 cookie，只連請求上掛的已檢查位址。</summary>
    public static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        ConnectTimeout = McpOAuth.CimdTimeout,
        ConnectCallback = async (context, ct) =>
        {
            if (!context.InitialRequestMessage.Options.TryGetValue(VettedAddresses, out var addresses) || addresses.Length == 0)
                throw new HttpRequestException("CIMD 連線沒有檢查過的位址");
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        },
    };
}

/// <summary>CIMD 的記憶體快取（singleton）。上限 <see cref="MaxEntries"/> 筆（技術限制）：滿了先清過期的，仍滿就全清。</summary>
public sealed class McpClientMetadataCache
{
    public const int MaxEntries = 200;

    private readonly ConcurrentDictionary<string, (McpClientMetadata Value, DateTimeOffset ExpiresUtc)> _entries = new(StringComparer.Ordinal);

    public McpClientMetadata? TryGet(string key, DateTimeOffset now) =>
        _entries.TryGetValue(key, out var e) && e.ExpiresUtc > now ? e.Value : null;

    public void Set(string key, McpClientMetadata value, DateTimeOffset expiresUtc, DateTimeOffset now)
    {
        if (_entries.Count >= MaxEntries)
        {
            foreach (var (k, e) in _entries)
                if (e.ExpiresUtc <= now) _entries.TryRemove(k, out _);
            if (_entries.Count >= MaxEntries) _entries.Clear();
        }
        _entries[key] = (value, expiresUtc);
    }
}
