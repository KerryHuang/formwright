using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DynamicModules.Domain.Mcp;

/// <summary>
/// MCP 的窄版 OAuth 2.1 授權伺服器（mcp4 設計 §6）的純函式與技術常數（寫死清單：安全、技術限制，設計 §15）：
/// 授權碼＋PKCE S256、公開 client、CIMD 識別 client、redirect URI 逐字比對（只有 loopback 忽略埠號）、resource（audience）比對。
/// 效期、上限、開關、網域清單都是政策（<c>PolicyCatalog</c>），不在這裡。
/// </summary>
public static class McpOAuth
{
    /// <summary>access token 效期（T-09），不超過授權到期。</summary>
    public static readonly TimeSpan AccessTokenLifetime = TimeSpan.FromHours(1);
    /// <summary>授權碼效期（T-09）。</summary>
    public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(5);
    /// <summary>同意請求憑證效期（T-09）。</summary>
    public static readonly TimeSpan RequestLifetime = TimeSpan.FromMinutes(10);
    /// <summary>「剛登入」：session 在這段時間內完成登入（含雙因素第二步）就不再要求重新驗證（U-01、T-09）。</summary>
    public static readonly TimeSpan RecentSignIn = TimeSpan.FromMinutes(5);
    /// <summary>refresh 輪替後的寬限：這段時間內重用只拒絕、不撤銷授權（T-10）。</summary>
    public static readonly TimeSpan RefreshReuseGrace = TimeSpan.FromSeconds(30);
    /// <summary>授權碼與 access token 結束後保留幾天才清（T-14）。</summary>
    public const int PurgeDays = 1;

    /// <summary>client 名稱字數上限（CIMD 的 <c>client_name</c> 截到這個長度）。</summary>
    public const int ClientNameMax = 100;
    /// <summary>CIMD 抓取（T-13）：回應上限、連線與讀取合計時間、快取時間（最短、最長、沒寫時）。</summary>
    public const int CimdMaxBytes = 5 * 1024;
    public static readonly TimeSpan CimdTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan CimdCacheMin = TimeSpan.FromMinutes(5), CimdCacheMax = TimeSpan.FromHours(24), CimdCacheDefault = TimeSpan.FromHours(1);

    /// <summary>
    /// 能經 OAuth 發的範圍（§5.4、T-08；固定清單，PRM 與 AS metadata 的 <c>scopes_supported</c> 都用它）。<c>ops.*</c> 永遠不經 OAuth 發
    /// （寫死：維運範圍只屬於維運服務帳號）。
    /// </summary>
    public static IReadOnlyList<string> Scopes { get; } = [McpScopes.BusinessRead, McpScopes.BusinessWrite, McpScopes.DesignRead, McpScopes.DesignWrite];

    /// <summary>AS metadata 多列 <c>offline_access</c>：Claude 看到它才會要 refresh token；只被接受、不存進範圍（§6.3）。</summary>
    public const string OfflineAccess = "offline_access";

    /// <summary>
    /// client 要求的範圍（<c>scope</c> 參數，空白分隔）中能經 OAuth 發的，依 <see cref="McpScopes.All"/> 排序去重；不認得的
    /// （<c>offline_access</c>、<c>openid</c> 等）略過不報錯（T-08）。沒帶 <c>scope</c> 視為要求全部能經 OAuth 發的範圍。
    /// </summary>
    public static IReadOnlyList<string> RequestedScopes(string? scope)
    {
        if (string.IsNullOrWhiteSpace(scope)) return Scopes;
        var parts = scope.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return McpScopes.All.Where(s => Scopes.Contains(s) && parts.Contains(s, StringComparer.Ordinal)).ToList();
    }

    /// <summary><c>BASE64URL(SHA256(ASCII(code_verifier)))</c>（RFC 7636 §4.2）。</summary>
    public static string S256(string verifier) =>
        Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>code_verifier 的格式（RFC 7636 §4.1）：43 到 128 個 unreserved 字元。</summary>
    public static bool VerifierValid(string? verifier) =>
        verifier is { Length: >= 43 and <= 128 } && verifier.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~');

    /// <summary>S256 的 code_challenge 一定是 43 個 base64url 字元。</summary>
    public static bool ChallengeValid(string? challenge) =>
        challenge is { Length: 43 } && challenge.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>PKCE 比對（固定時間）：verifier 格式不對直接不符。</summary>
    public static bool PkceMatches(string? verifier, string challenge) =>
        VerifierValid(verifier) && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(S256(verifier!)), Encoding.ASCII.GetBytes(challenge));

    /// <summary>
    /// canonical resource 比對（§6.2）：兩邊都要是絕對 http(s) 網址、沒有 query 與 fragment；scheme 與 host 不分大小寫、埠號相同、
    /// 路徑逐字相同但忽略結尾斜線。格式不對一律不符。
    /// </summary>
    public static bool ResourceEquals(string? a, string? b)
    {
        if (!TryResource(a, out var x) || !TryResource(b, out var y)) return false;
        return string.Equals(x.Scheme, y.Scheme, StringComparison.OrdinalIgnoreCase) && string.Equals(x.Host, y.Host, StringComparison.OrdinalIgnoreCase)
            && x.Port == y.Port && string.Equals(x.AbsolutePath.TrimEnd('/'), y.AbsolutePath.TrimEnd('/'), StringComparison.Ordinal);
    }

    private static bool TryResource(string? value, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrEmpty(value) || !Uri.TryCreate(value, UriKind.Absolute, out var u)) return false;
        if (u.Scheme != Uri.UriSchemeHttps && u.Scheme != Uri.UriSchemeHttp) return false;
        if (u.Query.Length > 0 || u.Fragment.Length > 0 || u.UserInfo.Length > 0) return false;
        uri = u;
        return true;
    }

    /// <summary>
    /// <c>client_id</c> 的形狀（§6.4 第 3 步、§6.5）：<c>https</c>、預設埠（443）、有路徑（不只 <c>/</c>）、沒有 query、fragment、帳密，主機是網域名稱
    /// （不收 IP）。符合時回 <paramref name="uri"/>；主機是否在允許清單由呼叫端另查。
    /// </summary>
    public static bool ClientIdShapeValid(string? clientId, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrEmpty(clientId) || clientId.Length > 500 || !Uri.TryCreate(clientId, UriKind.Absolute, out var u)) return false;
        if (u.Scheme != Uri.UriSchemeHttps || !u.IsDefaultPort || u.HostNameType != UriHostNameType.Dns) return false;
        if (u.AbsolutePath is "" or "/" || u.Query.Length > 0 || u.Fragment.Length > 0 || u.UserInfo.Length > 0) return false;
        // 原字串要明寫 https://host/...（不接受 Uri 正規化掉的寫法，例如明寫 :443 或大小寫不同的 scheme）
        if (!clientId.StartsWith("https://" + u.Host + "/", StringComparison.OrdinalIgnoreCase)) return false;
        uri = u;
        return true;
    }

    /// <summary>主機名稱是否在允許清單（完全相符、不分大小寫，不做萬用字元；清單已是正規化的小寫）。</summary>
    public static bool HostAllowed(string host, IReadOnlyList<string> allowedHosts) =>
        allowedHosts.Contains(host.ToLowerInvariant(), StringComparer.Ordinal);

    private static readonly string[] LoopbackHosts = ["127.0.0.1", "localhost", "[::1]"];

    /// <summary>loopback redirect（RFC 8252 §7.3）：<c>http://127.0.0.1</c>、<c>http://localhost</c>、<c>http://[::1]</c>。</summary>
    public static bool IsLoopbackRedirect(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttp && LoopbackHosts.Contains(HostOf(uri), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 授權列記的導回主機是不是 loopback（refresh 時重查政策用）。https 導回不可能是這三個主機：允許清單只收含點的網域名稱、不收 IP，
    /// <see cref="MatchRedirect"/> 不會讓它們以 https 通過。
    /// </summary>
    public static bool IsLoopbackHost(string host) => LoopbackHosts.Contains(host, StringComparer.OrdinalIgnoreCase);

    /// <summary>畫面與比對用的主機名稱（IPv6 帶中括號）。</summary>
    public static string HostOf(Uri uri) => uri.HostNameType == UriHostNameType.IPv6 ? "[" + uri.Host.Trim('[', ']') + "]" : uri.Host;

    /// <summary>
    /// 比對 <paramref name="requested"/> 的 redirect_uri 與 CIMD 登記的清單（§6.4 第 5 步）：一般情況逐字相等；loopback 只在
    /// <paramref name="allowLoopback"/> 時收，比對時忽略埠號（scheme、主機、路徑與 query 仍要相同）。<c>https</c> redirect 的主機要在允許清單；
    /// 其他 scheme（自訂 scheme、非 loopback 的 http）一律不收。不符回 null；符合回解析後的網址。
    /// </summary>
    public static Uri? MatchRedirect(string? requested, IReadOnlyList<string> registered, IReadOnlyList<string> allowedHosts, bool allowLoopback)
    {
        if (string.IsNullOrEmpty(requested) || requested.Length > 2000 || !Uri.TryCreate(requested, UriKind.Absolute, out var uri)) return null;
        if (uri.Fragment.Length > 0 || uri.UserInfo.Length > 0) return null;
        if (IsLoopbackRedirect(uri))
        {
            if (!allowLoopback) return null;
            return registered.Any(r => Uri.TryCreate(r, UriKind.Absolute, out var reg) && IsLoopbackRedirect(reg)
                && string.Equals(HostOf(reg), HostOf(uri), StringComparison.OrdinalIgnoreCase)
                && string.Equals(reg.PathAndQuery, uri.PathAndQuery, StringComparison.Ordinal)) ? uri : null;
        }
        if (uri.Scheme != Uri.UriSchemeHttps || !HostAllowed(uri.Host, allowedHosts)) return null;
        return registered.Contains(requested, StringComparer.Ordinal) ? uri : null;
    }

    /// <summary>
    /// 驗 CIMD（§6.5）：<c>client_id</c> 逐字等於抓取網址；有 <c>client_name</c>（截到 <see cref="ClientNameMax"/> 字）與非空的
    /// <c>redirect_uris</c>（全是字串）；<c>token_endpoint_auth_method</c> 沒寫或是 <c>none</c>；<c>grant_types</c> 沒寫或含 <c>authorization_code</c>。
    /// 不符或 JSON 壞掉回 null。只讀這幾個欄位，<c>logo_uri</c> 等其他欄位一律不用（§6.5、§13）。
    /// </summary>
    public static McpClientMetadata? ParseClientMetadata(string json, string expectedClientId)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("client_id", out var id) || id.ValueKind != JsonValueKind.String || id.GetString() != expectedClientId) return null;
            if (!root.TryGetProperty("client_name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String) return null;
            var name = nameEl.GetString()!.Trim();
            if (name.Length == 0) return null;
            if (name.Length > ClientNameMax) name = name[..ClientNameMax];
            if (!root.TryGetProperty("redirect_uris", out var uris) || uris.ValueKind != JsonValueKind.Array || uris.GetArrayLength() == 0
                || uris.EnumerateArray().Any(u => u.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(u.GetString()))) return null;
            if (root.TryGetProperty("token_endpoint_auth_method", out var auth) && (auth.ValueKind != JsonValueKind.String || auth.GetString() != "none"))
                return null;
            if (root.TryGetProperty("grant_types", out var grants)
                && (grants.ValueKind != JsonValueKind.Array || !grants.EnumerateArray().Any(g => g.ValueKind == JsonValueKind.String && g.GetString() == "authorization_code")))
                return null;
            return new McpClientMetadata(expectedClientId, name, uris.EnumerateArray().Select(u => u.GetString()!).ToList());
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// CIMD 抓取的第二層 SSRF 防護（§6.5、T-13）：DNS 解析後、連線前檢查位址；loopback、私有網段、link-local、CGNAT、multicast、
    /// 未指定位址、保留位址都不連。IPv4 對應的 IPv6 位址照 IPv4 判斷。
    /// </summary>
    public static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return false;
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return !(b[0] == 0                                   // 0.0.0.0/8 未指定
                || b[0] == 10                                    // 10/8 私有
                || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)    // 100.64/10 CGNAT
                || b[0] == 127                                   // loopback
                || (b[0] == 169 && b[1] == 254)                  // link-local
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)     // 172.16/12 私有
                || (b[0] == 192 && b[1] == 0 && b[2] == 0)       // 192.0.0/24 保留
                || (b[0] == 192 && b[1] == 168)                  // 192.168/16 私有
                || (b[0] == 198 && (b[1] == 18 || b[1] == 19))   // 198.18/15 測試
                || b[0] >= 224);                                 // multicast 與保留
        }
        if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6) return false;
        if (address.Equals(IPAddress.IPv6None) || address.Equals(IPAddress.IPv6Any)) return false;
        if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast) return false;
        var v6 = address.GetAddressBytes();
        if ((v6[0] & 0xFE) == 0xFC) return false;               // fc00::/7 unique local
        if (v6[0] == 0x20 && v6[1] == 0x01 && v6[2] == 0x0D && v6[3] == 0xB8) return false; // 2001:db8::/32 文件
        if (v6[0] == 0x00 && v6[1] == 0x64 && v6[2] == 0xFF && v6[3] == 0x9B) return false; // 64:ff9b::/96 NAT64 可轉到內部 IPv4
        return v6[0] != 0;                                       // ::/8 內的其他保留位址（含 IPv4 相容位址）
    }
}

/// <summary>驗過的 CIMD：<see cref="ClientName"/> 已截短；<see cref="RedirectUris"/> 照文件原字串。</summary>
public sealed record McpClientMetadata(string ClientId, string ClientName, IReadOnlyList<string> RedirectUris);
