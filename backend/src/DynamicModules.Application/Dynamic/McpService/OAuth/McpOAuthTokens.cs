using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Audit;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.McpService.Auth;
using DynamicModules.Application.Dynamic.OpsService.Scheduling;
using DynamicModules.Application.Dynamic.McpService.Tokens;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Mcp;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;
using Microsoft.Extensions.Logging;

namespace DynamicModules.Application.Dynamic.McpService.OAuth;

/// <summary>
/// 權杖端點與撤銷端點的結果。<see cref="Error"/> 是 null 表示成功（<see cref="Body"/> 是回應本文）；否則是 RFC 6749 的錯誤代碼，
/// WebAPI 回 400 與固定英文說明。<see cref="CountsAsFailure"/> 為真表示計入來源 IP 降速（§6.7）。
/// 協定錯誤也用 <see cref="ServiceResult.Success(object?)"/> 包：撤銷重用的授權、寫被拒稽核都要隨交易存下，失敗結果會讓交易回滾。
/// </summary>
public sealed record McpOAuthTokenOutcome(object? Body, string? Error = null, bool CountsAsFailure = false)
{
    public static McpOAuthTokenOutcome Fail(string error, bool failure = true) => new(null, error, failure);
}

/// <summary>權杖端點成功回應（RFC 6749 §5.1）；序列化時由 WebAPI 轉成 snake_case 鍵。</summary>
public sealed record McpOAuthTokenResponse(string AccessToken, string TokenType, int ExpiresIn, string RefreshToken, string Scope);

/// <summary>權杖端點、認證、撤銷共用的檢查與發 token。</summary>
public sealed class McpOAuthGrants(
    IAccountRepository accounts, McpPolicies policies, IMcpOAuthRepository oauth, IAuditLog audit, TimeProvider time)
{
    public DateTime NowUtc => time.GetUtcNow().UtcDateTime;

    /// <summary>
    /// 帳號可用、政策允許（<c>mcp.enabled</c>、允許對象、連接器開關與設定可讀）、client 與導回主機仍在允許清單（§6.7 第 4 點）。
    /// 通過回 null，否則回稽核原因（<c>accountBlocked</c> 或 <c>policyDenied</c>）。
    /// </summary>
    public async Task<string?> DenialAsync(string userId, string clientId, string redirectHost, CancellationToken ct)
    {
        if (!McpTokenViews.AccountUsable(await accounts.GetAsync(userId, ct))) return McpOAuthMessages.Reasons.AccountBlocked;
        var snap = await policies.ReadAsync(ct);
        if (await policies.AccessDenialAsync(snap, userId, ct) is not null) return McpOAuthMessages.Reasons.PolicyDenied;
        var settings = await policies.ReadOAuthAsync(ct);
        if (settings.Invalid || !settings.Enabled || !HostsAllowed(clientId, redirectHost, settings)) return McpOAuthMessages.Reasons.PolicyDenied;
        return null;
    }

    /// <summary>client 文件主機與導回主機仍允許；導回是 loopback 時改看 loopback 開關。</summary>
    public static bool HostsAllowed(string clientId, string redirectHost, McpOAuthSettings settings)
    {
        if (!Uri.TryCreate(clientId, UriKind.Absolute, out var client) || !McpOAuth.HostAllowed(client.Host, settings.AllowedHosts)) return false;
        return McpOAuth.IsLoopbackHost(redirectHost) ? settings.AllowLoopback : McpOAuth.HostAllowed(redirectHost, settings.AllowedHosts);
    }

    /// <summary>
    /// 發一組 access（1 小時，不超過授權到期）與 refresh（到期＝授權到期），只存雜湊。<paramref name="accessScopes"/> 是 null 表示整個授權範圍。
    /// </summary>
    public McpOAuthTokenResponse Issue(McpToken grant, IReadOnlyList<string>? accessScopes, DateTime now)
    {
        var access = McpSecrets.NewAccessToken();
        var refresh = McpSecrets.NewRefreshToken();
        var accessExpires = Min(now + McpOAuth.AccessTokenLifetime, grant.ExpiresUtc);
        var narrowed = accessScopes is null ? null : McpScopes.Join(accessScopes);
        oauth.AddToken(new McpOAuthToken
        {
            TokenId = grant.Id, Kind = McpOAuthTokenKind.Access, TokenHash = McpSecrets.Hash(access), Scopes = narrowed, CreatedUtc = now, ExpiresUtc = accessExpires,
        });
        oauth.AddToken(new McpOAuthToken
        {
            TokenId = grant.Id, Kind = McpOAuthTokenKind.Refresh, TokenHash = McpSecrets.Hash(refresh), CreatedUtc = now, ExpiresUtc = grant.ExpiresUtc,
        });
        var scope = string.Join(' ', (narrowed ?? grant.Scopes).Split(',', StringSplitOptions.RemoveEmptyEntries));
        return new McpOAuthTokenResponse(access, "Bearer", (int)Math.Ceiling((accessExpires - now).TotalSeconds), refresh, scope);
    }

    /// <summary><c>mcp.oauth.exchange</c> 稽核（交易內，隨交易存）；行為者是授權擁有者，管道是 MCP、權杖是授權列。</summary>
    public void AuditExchange(AuditResult result, string userId, long? grantId, string? reason, string clientId)
    {
        var summary = new AuditSummary();
        summary.Add("tokenId", grantId);
        summary.Add("clientHost", Uri.TryCreate(clientId, UriKind.Absolute, out var u) ? u.Host : null);
        using (AuditOrigin.Begin(AuditChannel.Mcp, grantId))
            audit.Add(new AuditEntry("mcp.oauth.exchange", result, AuditTargets.User, userId, ReasonCode: reason, Summary: summary.ToJson(),
                ActorOverride: new ActorOverride(userId)));
    }

    /// <summary>既有 <c>mcp.token.revoke</c> 稽核（§9：撤銷端點、取代舊連線）；摘要同本人撤銷，記授權 id、名稱與原因。</summary>
    public void AuditRevoke(McpToken grant)
    {
        var summary = new AuditSummary();
        summary.Add("tokenId", grant.Id);
        summary.Add("name", grant.Name);
        summary.Add("reason", grant.RevokeReason is { } r ? McpTokenViews.Camel(r.ToString()) : null);
        using (AuditOrigin.Begin(AuditChannel.Mcp, grant.Id))
            audit.Add(new AuditEntry("mcp.token.revoke", AuditResult.Success, AuditTargets.User, grant.UserId, Summary: summary.ToJson(),
                ActorOverride: new ActorOverride(grant.UserId)));
    }

    private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;
}

/// <summary><c>grant_type=authorization_code</c>（§6.7）。參數由 WebAPI 從表單原樣轉進來。</summary>
public sealed record ExchangeMcpOAuthCodeRequest(
    McpOAuthSite Site, string? Code, string? RedirectUri, string? ClientId, string? CodeVerifier, string? Resource)
    : IRequest<ServiceResult>, ITransactionalRequest;

public sealed class ExchangeMcpOAuthCodeHandler(
    IMcpOAuthRepository oauth, IMcpTokenRepository tokens, McpPolicies policies, McpOAuthGrants grants, McpTokenViews views, IUnitOfWork uow,
    ILogger<ExchangeMcpOAuthCodeHandler> logger)
    : IRequestHandler<ExchangeMcpOAuthCodeRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(ExchangeMcpOAuthCodeRequest request, CancellationToken ct)
    {
        if (!McpSecrets.LooksLike(request.Code, McpSecrets.CodePrefix)) return Fail(McpOAuthMessages.Protocol.InvalidGrant);
        var hash = McpSecrets.Hash(request.Code!);
        var code = await oauth.FindCodeByHashTrackedAsync(hash, ct);
        if (code is null || !McpSecrets.HashEquals(hash, code.CodeHash)) return Fail(McpOAuthMessages.Protocol.InvalidGrant);
        var now = grants.NowUtc;

        // 用過的碼再出現：撤銷用它換到的授權（OAuth 2.1 §4.1.3），不論是否已過期
        if (code.UsedUtc is not null) return await ReusedAsync(code, ct);
        if (code.ExpiresUtc <= now) return Fail(McpOAuthMessages.Protocol.InvalidGrant);

        if (!string.Equals(request.ClientId, code.ClientId, StringComparison.Ordinal)
            || !string.Equals(request.RedirectUri, code.RedirectUri, StringComparison.Ordinal))
            return Fail(McpOAuthMessages.Protocol.InvalidGrant);
        if (!McpOAuth.PkceMatches(request.CodeVerifier, code.CodeChallenge))
        {
            grants.AuditExchange(AuditResult.Denied, code.UserId, null, McpOAuthMessages.Reasons.PkceMismatch, code.ClientId);
            await uow.CommitAsync(ct);
            return Fail(McpOAuthMessages.Protocol.InvalidGrant);
        }
        if (!string.IsNullOrEmpty(request.Resource) && !McpOAuth.ResourceEquals(request.Resource, code.Resource))
            return Fail(McpOAuthMessages.Protocol.InvalidTarget);
        // 站台網址改過：碼綁的 resource 已不是這個站台
        if (!McpOAuth.ResourceEquals(code.Resource, request.Site.Resource)) return Fail(McpOAuthMessages.Protocol.InvalidGrant);

        if (await grants.DenialAsync(code.UserId, code.ClientId, code.RedirectHost, ct) is { } denial) return await DeniedAsync(code, denial, ct);
        var snap = await policies.ReadAsync(ct);
        if (await ApplyApproveMcpOAuthHandler.OverLimitAsync(tokens, code.UserId, code.ClientId, code.RevokeExisting, now, snap.TokenMaxPerUser, ct))
            return await DeniedAsync(code, McpOAuthMessages.Reasons.LimitReached, ct);
        if (code.GrantExpiresUtc <= now) return Fail(McpOAuthMessages.Protocol.InvalidGrant);

        // 並行換發同一個碼：只有一個標記得到，另一個當成重用
        if (await oauth.TryUseCodeAsync(code.Id, now, ct) == 0) return Fail(McpOAuthMessages.Protocol.InvalidGrant);

        var replaced = code.RevokeExisting ? await tokens.ListActiveOAuthByClientTrackedAsync(code.UserId, code.ClientId, now, ct) : [];
        foreach (var old in replaced)
            if (views.Revoke(old, code.UserId, McpRevokeReason.Replaced)) grants.AuditRevoke(old);

        var grant = new McpToken
        {
            UserId = code.UserId, Kind = McpTokenKind.Oauth, Name = Truncate(code.ClientName, McpToken.NameMax), TokenHash = McpSecrets.NewPlaceholderHash(),
            Last4 = "", Scopes = code.Scopes, CreatedUtc = now, ExpiresUtc = code.GrantExpiresUtc, LastUsedUtc = now, ClientId = code.ClientId,
            ClientName = code.ClientName, RedirectHost = code.RedirectHost, Resource = code.Resource,
        };
        tokens.Add(grant);
        await uow.CommitAsync(ct);
        code.UsedUtc = now;
        code.IssuedTokenId = grant.Id;
        var response = grants.Issue(grant, null, now);
        grants.AuditExchange(AuditResult.Success, code.UserId, grant.Id, null, code.ClientId);
        await uow.CommitAsync(ct);
        logger.LogInformation("使用者 {UserId} 的 AI 服務連接器授權 {TokenId} 已建立（{ClientHost}）", code.UserId, grant.Id, new Uri(code.ClientId).Host);
        return ServiceResult.Success(new McpOAuthTokenOutcome(response));
    }

    private async Task<ServiceResult> ReusedAsync(McpOAuthCode code, CancellationToken ct)
    {
        if (code.IssuedTokenId is { } id && await tokens.GetTrackedAsync(id, ct) is { } grant && views.Revoke(grant, code.UserId, McpRevokeReason.CodeReuse))
            logger.LogWarning("授權碼重複使用，撤銷授權 {TokenId}", id);
        grants.AuditExchange(AuditResult.Denied, code.UserId, code.IssuedTokenId, McpOAuthMessages.Reasons.CodeReuse, code.ClientId);
        await uow.CommitAsync(ct);
        return Fail(McpOAuthMessages.Protocol.InvalidGrant);
    }

    private async Task<ServiceResult> DeniedAsync(McpOAuthCode code, string reason, CancellationToken ct)
    {
        grants.AuditExchange(AuditResult.Denied, code.UserId, null, reason, code.ClientId);
        await uow.CommitAsync(ct);
        return Fail(McpOAuthMessages.Protocol.InvalidGrant);
    }

    private static ServiceResult Fail(string error) => ServiceResult.Success(McpOAuthTokenOutcome.Fail(error));

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}

/// <summary><c>grant_type=refresh_token</c>（§6.7）。</summary>
public sealed record RefreshMcpOAuthTokenRequest(McpOAuthSite Site, string? RefreshToken, string? ClientId, string? Scope, string? Resource, string? ClientIp)
    : IRequest<ServiceResult>, ITransactionalRequest;

public sealed class RefreshMcpOAuthTokenHandler(
    IMcpOAuthRepository oauth, IMcpTokenRepository tokens, McpOAuthGrants grants, McpTokenViews views, IUnitOfWork uow,
    ILogger<RefreshMcpOAuthTokenHandler> logger)
    : IRequestHandler<RefreshMcpOAuthTokenRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(RefreshMcpOAuthTokenRequest request, CancellationToken ct)
    {
        if (!McpSecrets.LooksLike(request.RefreshToken, McpSecrets.RefreshPrefix)) return Fail(McpOAuthMessages.Protocol.InvalidGrant);
        var hash = McpSecrets.Hash(request.RefreshToken!);
        var row = await oauth.FindTokenByHashAsync(hash, McpOAuthTokenKind.Refresh, ct);
        var now = grants.NowUtc;
        if (row is null || !McpSecrets.HashEquals(hash, row.TokenHash) || row.ExpiresUtc <= now) return Fail(McpOAuthMessages.Protocol.InvalidGrant);
        var grant = await tokens.GetTrackedAsync(row.TokenId, ct);
        if (grant is not { Kind: McpTokenKind.Oauth, RevokedUtc: null } || grant.ExpiresUtc <= now
            || !string.Equals(request.ClientId, grant.ClientId, StringComparison.Ordinal))
            return Fail(McpOAuthMessages.Protocol.InvalidGrant);

        if (row.RotatedUtc is { } rotated)
        {
            // 30 秒內是 client 並行換發的正常競態，不撤銷；之後才當成外洩重用
            if (now - rotated <= McpOAuth.RefreshReuseGrace) return Fail(McpOAuthMessages.Protocol.InvalidGrant);
            views.Revoke(grant, grant.UserId, McpRevokeReason.RefreshReuse);
            grants.AuditExchange(AuditResult.Denied, grant.UserId, grant.Id, McpOAuthMessages.Reasons.RefreshReuse, grant.ClientId!);
            await uow.CommitAsync(ct);
            logger.LogWarning("refresh token 重複使用，撤銷授權 {TokenId}", grant.Id);
            return Fail(McpOAuthMessages.Protocol.InvalidGrant);
        }

        if (!McpScopes.TryParse(grant.Scopes, out var granted)) return Fail(McpOAuthMessages.Protocol.InvalidGrant);
        IReadOnlyList<string>? narrowed = null;
        if (!string.IsNullOrWhiteSpace(request.Scope))
        {
            // 不認得的值（例如 offline_access）略過；認得的要是授權範圍的子集、相依滿足
            var asked = request.Scope.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(McpOAuth.Scopes.Contains).Distinct().ToList();
            if (asked.Any(s => !granted.Contains(s)) || (asked.Count > 0 && McpScopes.MissingRequired(asked).Count > 0))
                return Fail(McpOAuthMessages.Protocol.InvalidScope, false);
            if (asked.Count > 0 && asked.Count < granted.Count) narrowed = granted.Where(asked.Contains).ToList();
        }
        if (!string.IsNullOrEmpty(request.Resource) && !McpOAuth.ResourceEquals(request.Resource, grant.Resource))
            return Fail(McpOAuthMessages.Protocol.InvalidTarget, false);
        if (!McpOAuth.ResourceEquals(grant.Resource, request.Site.Resource)) return Fail(McpOAuthMessages.Protocol.InvalidGrant);

        // 政策關閉期間 refresh 失敗，但不撤銷授權（§6.7 第 4 點）；不寫稽核
        if (await grants.DenialAsync(grant.UserId, grant.ClientId!, grant.RedirectHost ?? "", ct) is not null)
            return Fail(McpOAuthMessages.Protocol.InvalidGrant, false);
        if (await oauth.TryRotateAsync(row.Id, now, ct) == 0) return Fail(McpOAuthMessages.Protocol.InvalidGrant);

        var response = grants.Issue(grant, narrowed, now);
        grant.LastUsedUtc = now;
        grant.LastUsedIp = request.ClientIp is { Length: > 45 } ip ? ip[..45] : request.ClientIp;
        await uow.CommitAsync(ct);
        return ServiceResult.Success(new McpOAuthTokenOutcome(response));
    }

    private static ServiceResult Fail(string error, bool failure = true) => ServiceResult.Success(McpOAuthTokenOutcome.Fail(error, failure));
}

/// <summary><c>POST /oauth/revoke</c>（RFC 7009，§6.8）：access 或 refresh 屬於這個 client → 撤銷整個授權（原因 <c>client</c>）。找不到也回成功。</summary>
public sealed record RevokeMcpOAuthTokenRequest(string? Token, string? ClientId) : IRequest<ServiceResult>, ITransactionalRequest;

public sealed class RevokeMcpOAuthTokenHandler(IMcpOAuthRepository oauth, IMcpTokenRepository tokens, McpOAuthGrants grants, McpTokenViews views, IUnitOfWork uow)
    : IRequestHandler<RevokeMcpOAuthTokenRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(RevokeMcpOAuthTokenRequest request, CancellationToken ct)
    {
        McpOAuthTokenKind? kind = McpSecrets.LooksLike(request.Token, McpSecrets.AccessPrefix) ? McpOAuthTokenKind.Access
            : McpSecrets.LooksLike(request.Token, McpSecrets.RefreshPrefix) ? McpOAuthTokenKind.Refresh : null;
        if (kind is null) return Done();
        var hash = McpSecrets.Hash(request.Token!);
        var row = await oauth.FindTokenByHashAsync(hash, kind.Value, ct);
        if (row is null || !McpSecrets.HashEquals(hash, row.TokenHash)) return Done();
        var grant = await tokens.GetTrackedAsync(row.TokenId, ct);
        if (grant is not { Kind: McpTokenKind.Oauth } || !string.Equals(request.ClientId, grant.ClientId, StringComparison.Ordinal)) return Done();
        if (views.Revoke(grant, grant.UserId, McpRevokeReason.Client))
        {
            grants.AuditRevoke(grant);
            await uow.CommitAsync(ct);
        }
        return Done();
    }

    private static ServiceResult Done() => ServiceResult.Success(new McpOAuthTokenOutcome(null));
}

/// <summary>
/// 以 OAuth access token 認證 <c>/mcp</c>（§6.6）：形狀 → 雜湊查 access、未到期 → 授權列未撤銷、未到期、<c>Kind = oauth</c>、resource 等於目前站台 →
/// 範圍可解析 → 帳號 → Demo 站 → 政策（<c>mcp.enabled</c>、允許對象，再加連接器開關）。前面幾步不符一律 401；
/// 通過時 <see cref="McpAuthResult.TokenId"/> 是授權列 Id，範圍是 access token 縮小後的範圍。
/// </summary>
public sealed record AuthenticateMcpAccessTokenRequest(string RawToken, string? ClientIp, McpOAuthSite? Site) : IRequest<McpAuthResult>;

public sealed class AuthenticateMcpAccessTokenHandler(
    IMcpOAuthRepository oauth, IMcpTokenRepository tokens, IAccountRepository accounts, AuthSettings auth, McpPolicies policies, ISender sender,
    TimeProvider time, ILogger<AuthenticateMcpAccessTokenHandler> logger)
    : IRequestHandler<AuthenticateMcpAccessTokenRequest, McpAuthResult>
{
    public async Task<McpAuthResult> Handle(AuthenticateMcpAccessTokenRequest request, CancellationToken ct)
    {
        var unauthorized = McpAuthResult.Unauthorized;
        // 站台沒有可用的公開網址時 OAuth 整個不可用（§6.2），既有的 access token 也一樣
        if (request.Site is null || !McpSecrets.LooksLike(request.RawToken, McpSecrets.AccessPrefix)) return unauthorized;
        var hash = McpSecrets.Hash(request.RawToken);
        var row = await oauth.FindTokenByHashAsync(hash, McpOAuthTokenKind.Access, ct);
        var now = time.GetUtcNow().UtcDateTime;
        if (row is null || !McpSecrets.HashEquals(hash, row.TokenHash) || row.ExpiresUtc <= now) return unauthorized;
        var grant = await tokens.GetTrackedAsync(row.TokenId, ct);
        if (grant is not { Kind: McpTokenKind.Oauth, RevokedUtc: null } || grant.ExpiresUtc <= now
            || !McpOAuth.ResourceEquals(grant.Resource, request.Site.Resource))
            return unauthorized;
        if (!McpScopes.TryParse(grant.Scopes, out var scopes)) return unauthorized;
        if (row.Scopes is not null)
        {
            if (!McpScopes.TryParse(row.Scopes, out var narrowed)) return unauthorized;
            scopes = scopes.Where(narrowed.Contains).ToList();
        }
        if (!McpTokenViews.AccountUsable(await accounts.GetTrackedAsync(grant.UserId, ct))) return unauthorized;

        if (auth.DemoLoginEnabled) return Forbidden(grant, McpMessages.CodeDemoSite);
        var snapshot = await policies.ReadAsync(ct);
        if (await policies.AccessDenialAsync(snapshot, grant.UserId, ct) is { } denial) return Forbidden(grant, denial);
        var settings = await policies.ReadOAuthAsync(ct);
        if (settings.Invalid) return Forbidden(grant, McpMessages.CodePolicyInvalid);
        if (!settings.Enabled) return Forbidden(grant, McpMessages.CodeOAuthDisabled);

        if (grant.LastUsedUtc is not { } last || last < now.AddSeconds(-McpLimits.LastUsedWriteSeconds))
        {
            // 最後使用時間只是參考資訊：寫不進去記 Warning，不擋這次呼叫（同個人權杖）
            try
            {
                await sender.Send(new TouchMcpTokenRequest(grant.Id, request.ClientIp), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "MCP 授權 {TokenId} 的最後使用時間寫入失敗", grant.Id);
            }
        }
        var expires = row.ExpiresUtc < grant.ExpiresUtc ? row.ExpiresUtc : grant.ExpiresUtc;
        return new McpAuthResult(McpAuthStatus.Ok, grant.UserId, grant.Id, scopes, expires);
    }

    private static McpAuthResult Forbidden(McpToken grant, string code) => new(McpAuthStatus.Forbidden, grant.UserId, grant.Id, Code: code);
}

/// <summary>一批授權碼清理（T-14）：結束（已用或到期）早於 cutoff 的碼。回傳刪除數。</summary>
public sealed record PurgeMcpOAuthCodesBatchRequest(JobLeaseFence Fence, DateTime CutoffUtc, int BatchSize)
    : IRequest<ServiceResult>, ITransactionalRequest;

public sealed class PurgeMcpOAuthCodesBatchHandler(IScheduledJobRepository jobs, IMcpOAuthRepository oauth, IUnitOfWork uow)
    : IRequestHandler<PurgeMcpOAuthCodesBatchRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(PurgeMcpOAuthCodesBatchRequest request, CancellationToken ct)
    {
        var fence = request.Fence;
        if (!await jobs.HoldsLeaseAsync(fence.JobKey, fence.Owner, fence.NowUtc, ct))
            return ServiceResult.Conflict(null, JobLeaseFence.LostCode);
        var rows = await oauth.ListCodePurgeBatchTrackedAsync(request.CutoffUtc, request.BatchSize, ct);
        oauth.RemoveCodes(rows);
        if (rows.Count > 0) await uow.CommitAsync(ct);
        return ServiceResult.Success(rows.Count);
    }
}

/// <summary>一批 access／refresh 清理（T-14）：到期早於 cutoff 的 access，與所屬授權已結束（以工作的現在時間判斷）的任何一列。回傳刪除數。</summary>
public sealed record PurgeMcpOAuthTokensBatchRequest(JobLeaseFence Fence, DateTime AccessCutoffUtc, int BatchSize)
    : IRequest<ServiceResult>, ITransactionalRequest;

public sealed class PurgeMcpOAuthTokensBatchHandler(IScheduledJobRepository jobs, IMcpOAuthRepository oauth, IUnitOfWork uow)
    : IRequestHandler<PurgeMcpOAuthTokensBatchRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(PurgeMcpOAuthTokensBatchRequest request, CancellationToken ct)
    {
        var fence = request.Fence;
        if (!await jobs.HoldsLeaseAsync(fence.JobKey, fence.Owner, fence.NowUtc, ct))
            return ServiceResult.Conflict(null, JobLeaseFence.LostCode);
        var rows = await oauth.ListTokenPurgeBatchTrackedAsync(request.AccessCutoffUtc, fence.NowUtc, request.BatchSize, ct);
        oauth.RemoveTokens(rows);
        if (rows.Count > 0) await uow.CommitAsync(ct);
        return ServiceResult.Success(rows.Count);
    }
}
