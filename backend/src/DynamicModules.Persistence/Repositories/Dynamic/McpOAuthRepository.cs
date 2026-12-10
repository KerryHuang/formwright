using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.Persistence.Repositories.Dynamic;

public class McpOAuthRepository(DynamicDbContext db) : IMcpOAuthRepository
{
    private DbSet<McpOAuthCode> Codes => db.Set<McpOAuthCode>();
    private DbSet<McpOAuthToken> Tokens => db.Set<McpOAuthToken>();

    public void AddCode(McpOAuthCode code) => Codes.Add(code);

    public Task<McpOAuthCode?> FindCodeByHashTrackedAsync(string codeHash, CancellationToken ct) =>
        Codes.FirstOrDefaultAsync(c => c.CodeHash == codeHash, ct);

    public Task<bool> NonceUsedAsync(string nonce, CancellationToken ct) => Codes.AnyAsync(c => c.RequestNonce == nonce, ct);

    // 條件式更新：並行換發只有一個影響 1 列（PostgreSQL 上在請求的全庫寫入鎖內，同 McpConfirmationRepository.TryConsumeAsync）
    public Task<int> TryUseCodeAsync(long id, DateTime nowUtc, CancellationToken ct) =>
        Codes.Where(c => c.Id == id && c.UsedUtc == null).ExecuteUpdateAsync(s => s.SetProperty(c => c.UsedUtc, nowUtc), ct);

    public void AddToken(McpOAuthToken token) => Tokens.Add(token);

    public Task<McpOAuthToken?> FindTokenByHashAsync(string tokenHash, McpOAuthTokenKind kind, CancellationToken ct) =>
        Tokens.AsNoTracking().FirstOrDefaultAsync(t => t.TokenHash == tokenHash && t.Kind == kind, ct);

    public Task<int> TryRotateAsync(long id, DateTime nowUtc, CancellationToken ct) =>
        Tokens.Where(t => t.Id == id && t.RotatedUtc == null).ExecuteUpdateAsync(s => s.SetProperty(t => t.RotatedUtc, nowUtc), ct);

    // 保留期從結束的時間算：已用看 UsedUtc、沒用過看 ExpiresUtc（T-14）
    public Task<List<McpOAuthCode>> ListCodePurgeBatchTrackedAsync(DateTime cutoffUtc, int take, CancellationToken ct) =>
        Codes.Where(c => (c.UsedUtc != null && c.UsedUtc < cutoffUtc) || (c.UsedUtc == null && c.ExpiresUtc < cutoffUtc))
            .OrderBy(c => c.Id).Take(take).ToListAsync(ct);

    public Task<List<McpOAuthToken>> ListTokenPurgeBatchTrackedAsync(DateTime accessCutoffUtc, DateTime nowUtc, int take, CancellationToken ct)
    {
        var grants = db.Set<McpToken>();
        return Tokens.Where(t => (t.Kind == McpOAuthTokenKind.Access && t.ExpiresUtc < accessCutoffUtc)
                || !grants.Any(g => g.Id == t.TokenId && g.RevokedUtc == null && g.ExpiresUtc > nowUtc))
            .OrderBy(t => t.Id).Take(take).ToListAsync(ct);
    }

    public void RemoveCodes(IEnumerable<McpOAuthCode> rows) => Codes.RemoveRange(rows);

    public void RemoveTokens(IEnumerable<McpOAuthToken> rows) => Tokens.RemoveRange(rows);
}
