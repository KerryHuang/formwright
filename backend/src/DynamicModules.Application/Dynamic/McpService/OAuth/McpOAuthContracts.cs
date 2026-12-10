using DynamicModules.Domain.Mcp;

namespace DynamicModules.Application.Dynamic.McpService.OAuth;

/// <summary>
/// 部署層可用條件的判斷結果（§6.2）：<see cref="Site"/> 有值＝成立；null 時 <see cref="Reason"/> 是 <see cref="McpOAuthStatus"/> 的原因代碼。
/// 由 WebAPI 依部署設定算好帶進來，不從請求內容來。
/// </summary>
public sealed record McpOAuthDeployment(McpOAuthSite? Site, string? Reason)
{
    public static McpOAuthDeployment Blocked(string reason) => new(null, reason);
}

/// <summary>
/// <c>me/mcp</c> 的 <c>oauth</c>（§10.2）：只回能不能用與原因代碼，不回政策內容或允許清單。不看是誰（允許對象、帳號狀態由 <c>canUse</c> 表示）。
/// </summary>
public sealed record McpOAuthStatus(bool Available, string? Reason)
{
    public const string NoPublicHttpsUrl = "noPublicHttpsUrl", PublicUrlHasPath = "publicUrlHasPath", Disabled = "disabled", PolicyInvalid = "policyInvalid";

    public static McpOAuthStatus Unavailable(string reason) => new(false, reason);
}

/// <summary>
/// OAuth 可用時的站台身分（mcp4 設計 §6.2）：<see cref="Issuer"/>＝站台網址去掉結尾斜線，<see cref="Resource"/>＝ issuer ＋ <c>/mcp</c>。
/// 由 WebAPI 依部署設定算出（站台網址是 https、沒有路徑、非 Demo 站），不成立時呼叫端拿不到這個物件、端點回 404。
/// </summary>
public sealed record McpOAuthSite(string Issuer, string Resource)
{
    /// <summary>同意頁（SPA 路由，T-18）。</summary>
    public string ConsentPage => Issuer + "/account/ai-connect";
}

/// <summary>
/// 同意請求憑證的內容（mcp4 設計 §6.4 第 7 步、T-11）：以 Data Protection 加密後放在同意頁網址的 <c>#</c> 後面。<see cref="Nonce"/> 是單次使用的編號
/// （授權碼表的 <c>RequestNonce</c> 唯一）；<see cref="ExpiresUtc"/> 是 10 分鐘後。<see cref="State"/> 原樣帶回 client，沒帶是 null。
/// </summary>
public sealed record McpOAuthRequestTicket(
    string ClientId, string ClientName, string RedirectUri, string RedirectHost, bool Loopback, string CodeChallenge, string? State,
    IReadOnlyList<string> Scopes, string Resource, string Nonce, DateTime ExpiresUtc);

/// <summary>同意請求憑證的加解密（WebAPI 以 Data Protection 實作，purpose <c>mcp-oauth-request</c>）；解不開回 null（fail closed）。</summary>
public interface IMcpOAuthRequestCodec
{
    /// <summary>加密成憑證；結果超過解碼端接受的長度時回 null（不發出自己解不開的憑證）。</summary>
    string? Protect(McpOAuthRequestTicket ticket);
    McpOAuthRequestTicket? TryUnprotect(string? value);
}

/// <summary>
/// 抓 client 的 CIMD（mcp4 設計 §6.5、T-13）：只抓 https／443、DNS 後擋內部位址、不轉址、5 秒、5 KB、記憶體快取。
/// 任何失敗（連不上、逾時、太大、不是 JSON、格式不符）回 null，不快取失敗。
/// </summary>
public interface IMcpClientMetadataSource
{
    Task<McpClientMetadata?> GetAsync(Uri clientId, CancellationToken ct);
}
