using DynamicModules.Domain.Mcp;

namespace DynamicModules.Domain.Entities.Dynamic;

/// <summary>
/// 權杖撤銷原因（存成 camelCase 文字）。mcp4a 多四個（mcp4 設計 §5.1）：<c>replaced</c> 被同一個 AI 服務的新連線取代、
/// <c>refreshReuse</c> refresh token 被重複使用、<c>codeReuse</c> 授權碼被重複使用、<c>client</c> AI 服務呼叫撤銷端點。
/// </summary>
public enum McpRevokeReason { Owner, Admin, UserDeactivated, PasswordReset, Replaced, RefreshReuse, CodeReuse, Client }

/// <summary>一列是個人存取權杖或一個 OAuth 授權（mcp4 設計 §5.1、T-03；存成 <c>personal</c>／<c>oauth</c>）。</summary>
public enum McpTokenKind { Personal, Oauth }

/// <summary>
/// 個人存取權杖一列（MCP 設計 §13.3 <c>Dynamic_McpToken</c>）：只存明文的 SHA-256 雜湊與末四碼。不設外鍵：使用者被刪後，
/// 稽核以 <c>TokenId</c> 關聯的列仍要看得懂（同 <see cref="AuditLogEntry"/>）。
/// mcp4a 起一個 OAuth 授權也是一列（<see cref="Kind"/> 是 <see cref="McpTokenKind.Oauth"/>，mcp4 設計 §5.1）：<c>Name</c> 存 client 名稱、
/// <c>Last4</c> 是空字串、<c>TokenHash</c> 是從不外流的佔位雜湊（<see cref="McpSecrets.NewPlaceholderHash"/>）；真正的 access 與 refresh 在
/// <see cref="McpOAuthToken"/>。稽核的 <c>TokenId</c>、速率、每日名額、帳號連動撤銷、清理全部沿用這一列。
/// </summary>
public class McpToken
{
    public long Id { get; set; }
    public string UserId { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>SHA-256 小寫十六進位，唯一。</summary>
    public string TokenHash { get; set; } = "";
    public string Last4 { get; set; } = "";
    /// <summary>範圍代碼以逗號串接（<c>McpScopes.Join</c>），讀回由應用層解析。</summary>
    public string Scopes { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    /// <summary>到期日當天營運時區結束的瞬間（UTC）；<c>ExpiresUtc &lt;= now</c> 即失效。</summary>
    public DateTime ExpiresUtc { get; set; }
    public DateTime? LastUsedUtc { get; set; }
    public string? LastUsedIp { get; set; }
    public DateTime? RevokedUtc { get; set; }
    public string? RevokedBy { get; set; }
    public McpRevokeReason? RevokeReason { get; set; }
    /// <summary>個人權杖或 OAuth 授權；既有列（mcp4a 之前）由資料庫預設值補成 <c>personal</c>。</summary>
    public McpTokenKind Kind { get; set; } = McpTokenKind.Personal;
    /// <summary>OAuth 才有：client 的 CIMD 網址。</summary>
    public string? ClientId { get; set; }
    /// <summary>OAuth 才有：同意當下 CIMD 的 <c>client_name</c> 快照；對方自報的不可信文字，畫面一律當純文字顯示。</summary>
    public string? ClientName { get; set; }
    /// <summary>OAuth 才有：redirect URI 的主機名稱（畫面標示「來自 claude.ai」）。</summary>
    public string? RedirectHost { get; set; }
    /// <summary>OAuth 才有：發權杖時的 canonical resource；每次 <c>/mcp</c> 呼叫比對 audience。</summary>
    public string? Resource { get; set; }

    // 技術限制（計畫判斷 2）；名稱上限的單一來源是 McpLimits
    public const int NameMax = McpLimits.TokenNameMax, ScopesMax = 200;
    // mcp4 設計 §5.1 的欄寬（技術限制）
    public const int ClientIdMax = 500, ClientNameMax = McpOAuth.ClientNameMax, RedirectHostMax = 255, ResourceMax = 500;
}
