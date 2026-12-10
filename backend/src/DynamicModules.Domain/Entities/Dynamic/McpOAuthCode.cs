using DynamicModules.Domain.Mcp;

namespace DynamicModules.Domain.Entities.Dynamic;

/// <summary>
/// OAuth 授權碼一列（mcp4 設計 §5.2 <c>Dynamic_McpOAuthCode</c>）：碼本身只放進導回網址，這裡存 SHA-256。5 分鐘、單次使用；
/// <see cref="RequestNonce"/> 唯一，同一張同意請求憑證只能換一個碼。<see cref="IssuedTokenId"/> 記換發出來的授權列，碼被重用時據此撤銷。不設外鍵。
/// </summary>
public class McpOAuthCode
{
    public long Id { get; set; }
    public string CodeHash { get; set; } = "";
    public string RequestNonce { get; set; } = "";
    public string UserId { get; set; } = "";
    public string ClientId { get; set; } = "";
    public string ClientName { get; set; } = "";
    public string RedirectUri { get; set; } = "";
    public string RedirectHost { get; set; } = "";
    /// <summary>PKCE S256 challenge（base64url，43 字）。</summary>
    public string CodeChallenge { get; set; } = "";
    /// <summary>使用者勾選的範圍（<c>McpScopes.Join</c>）。</summary>
    public string Scopes { get; set; } = "";
    public string Resource { get; set; } = "";
    /// <summary>使用者選的授權到期（到期日當天營運時區結束的瞬間，UTC）。</summary>
    public DateTime GrantExpiresUtc { get; set; }
    /// <summary>換發時是否撤銷同一使用者同一 client 的其他有效授權（mcp4 設計 §7.3、U-07）。</summary>
    public bool RevokeExisting { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime ExpiresUtc { get; set; }
    public DateTime? UsedUtc { get; set; }
    public long? IssuedTokenId { get; set; }

    // 技術限制（mcp4 設計 §5.2）
    public const int NonceMax = 32, RedirectUriMax = 2000, ChallengeMax = 43;
}

/// <summary>access 或 refresh（存成 <c>access</c>／<c>refresh</c>）。</summary>
public enum McpOAuthTokenKind { Access, Refresh }

/// <summary>
/// OAuth access 與 refresh token 一列（mcp4 設計 §5.3 <c>Dynamic_McpOAuthToken</c>）：只存 SHA-256。<see cref="TokenId"/> 是所屬授權
/// （<see cref="McpToken"/> 的 Id）。refresh 換新時以條件式更新填 <see cref="RotatedUtc"/>，並行只有一個成功；已輪替的列保留到授權結束，
/// 重複使用偵測才查得到（T-14）。不設外鍵，授權列被清理時一併刪除。
/// </summary>
public class McpOAuthToken
{
    public long Id { get; set; }
    public long TokenId { get; set; }
    public McpOAuthTokenKind Kind { get; set; }
    public string TokenHash { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public DateTime ExpiresUtc { get; set; }
    public DateTime? RotatedUtc { get; set; }
    /// <summary>
    /// access 才可能有：refresh 時 client 帶 <c>scope</c> 縮小範圍（mcp4 設計 §6.7 refresh 第 3 點），這把 access 的實際範圍（<c>McpScopes.Join</c>）；
    /// null＝授權列的全部範圍。認證時取它與授權列範圍的交集，不會比授權大（mcp4a 代為決定 I-02）。
    /// </summary>
    public string? Scopes { get; set; }
}
