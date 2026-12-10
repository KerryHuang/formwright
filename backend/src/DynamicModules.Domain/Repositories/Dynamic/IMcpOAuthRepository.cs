using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Domain.Repositories.Dynamic;

/// <summary>OAuth 授權碼與 access／refresh token（mcp4 設計 §5.2、§5.3）。授權列本身在 <see cref="IMcpTokenRepository"/>。</summary>
public interface IMcpOAuthRepository
{
    void AddCode(McpOAuthCode code);
    /// <summary>依雜湊等值查授權碼（追蹤）；呼叫端再以 <c>McpSecrets.HashEquals</c> 比對。</summary>
    Task<McpOAuthCode?> FindCodeByHashTrackedAsync(string codeHash, CancellationToken ct);
    /// <summary>這張同意請求憑證是否已經換過授權碼（單次使用）。</summary>
    Task<bool> NonceUsedAsync(string nonce, CancellationToken ct);
    /// <summary>條件式標記授權碼已用（<c>WHERE UsedUtc IS NULL</c>）；回傳影響列數，0＝已被用過。</summary>
    Task<int> TryUseCodeAsync(long id, DateTime nowUtc, CancellationToken ct);

    void AddToken(McpOAuthToken token);
    /// <summary>依雜湊與種類等值查（不追蹤）；呼叫端再以 <c>McpSecrets.HashEquals</c> 比對。</summary>
    Task<McpOAuthToken?> FindTokenByHashAsync(string tokenHash, McpOAuthTokenKind kind, CancellationToken ct);
    /// <summary>條件式標記 refresh 已輪替（<c>WHERE RotatedUtc IS NULL</c>）；回傳影響列數，0＝並行的另一次已輪替。</summary>
    Task<int> TryRotateAsync(long id, DateTime nowUtc, CancellationToken ct);

    /// <summary>結束（已用或到期）早於 cutoff 的授權碼，最舊的一批（Id 遞增，追蹤）。</summary>
    Task<List<McpOAuthCode>> ListCodePurgeBatchTrackedAsync(DateTime cutoffUtc, int take, CancellationToken ct);
    /// <summary>
    /// 可清的 access／refresh：到期早於 <paramref name="accessCutoffUtc"/> 的 access，以及所屬授權已結束（撤銷、到期或已被清掉）的任何一列
    /// （已輪替的 refresh 保留到授權結束，T-14）。最舊的一批（Id 遞增，追蹤）。
    /// </summary>
    Task<List<McpOAuthToken>> ListTokenPurgeBatchTrackedAsync(DateTime accessCutoffUtc, DateTime nowUtc, int take, CancellationToken ct);
    void RemoveCodes(IEnumerable<McpOAuthCode> rows);
    void RemoveTokens(IEnumerable<McpOAuthToken> rows);
}
