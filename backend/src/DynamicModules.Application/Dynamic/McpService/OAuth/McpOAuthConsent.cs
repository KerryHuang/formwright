using System.Globalization;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Audit;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.McpService.Tokens;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Mcp;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;
using Microsoft.Extensions.Logging;

namespace DynamicModules.Application.Dynamic.McpService.OAuth;

/// <summary>
/// 同意頁 <c>inspect</c> 的回應（mcp4 設計 §7.1）。被擋時只有 <see cref="Blocked"/>（與 <see cref="Host"/>，原因是主機不允許時），畫面只顯示原因與「返回 AI 服務」；
/// 通過時 <see cref="Blocked"/> 是 null，其餘欄位決定同意頁內容。<see cref="ClientName"/> 是對方自報的不可信文字，畫面一律當純文字。
/// 日期是營運時區的日期；<see cref="ExistingCount"/> 是這個人對同一個 client 目前有效的授權數。
/// </summary>
public sealed record McpOAuthInspectResponse(
    string? Blocked = null, string? Host = null, string? ClientName = null, string? ClientHost = null, string? RedirectHost = null, bool Loopback = false,
    string? UserId = null, string? DisplayName = null, IReadOnlyList<string>? Scopes = null, IReadOnlyList<string>? DefaultScopes = null,
    DateOnly? DefaultExpiresOn = null, DateOnly? MaxExpiresOn = null, bool ReauthRequired = false, bool SecondFactorRequired = false,
    int ExistingCount = 0, DateTime? ExistingLastUsedUtc = null, int ActiveCount = 0, int MaxPerUser = 0);

/// <summary>允許或拒絕後瀏覽器要去的地方（AI 服務的 redirect URI，帶 <c>code</c> 或 <c>error</c>、<c>state</c>、<c>iss</c>）。</summary>
public sealed record McpOAuthRedirect(string RedirectUrl);

/// <summary>同意頁三個 API 共用的判斷（§7.1 的順序）；讀不到的政策一律當成擋下。</summary>
public sealed class McpOAuthGate(
    IAccountRepository accounts, McpPolicies policies, McpIssuableScopes issuable, IMcpOAuthRequestCodec codec, IMcpOAuthRepository oauth, TimeProvider time)
{
    public sealed record Evaluation(
        string? Blocked, string? Host, AppUser? User, McpPolicySnapshot Snapshot, McpOAuthSettings Settings, IReadOnlyList<string> Available);

    /// <summary>解得開、沒過期、而且是發給這個站台的憑證；否則 null（§7.1 第一列）。是否用過另查 <see cref="NonceUsedAsync"/>。</summary>
    public McpOAuthRequestTicket? Ticket(McpOAuthSite site, string? raw)
    {
        var t = codec.TryUnprotect(raw);
        return t is not null && t.ExpiresUtc > time.GetUtcNow().UtcDateTime && McpOAuth.ResourceEquals(t.Resource, site.Resource) ? t : null;
    }

    public Task<bool> NonceUsedAsync(McpOAuthRequestTicket ticket, CancellationToken ct) => oauth.NonceUsedAsync(ticket.Nonce, ct);

    /// <summary>帳號 → AI 連線政策（啟用、允許對象）→ 連接器開關 → client 與導回主機仍在允許清單（loopback 要政策允許）→ 可勾範圍不是空的。</summary>
    public async Task<Evaluation> EvaluateAsync(McpOAuthRequestTicket ticket, string userId, CancellationToken ct)
    {
        var user = await accounts.GetAsync(userId, ct);
        var snap = await policies.ReadAsync(ct);
        var settings = await policies.ReadOAuthAsync(ct);
        Evaluation Block(string code, string? host = null) => new(code, host, user, snap, settings, []);

        if (!McpTokenViews.AccountUsable(user)) return Block(McpOAuthMessages.Blocked.AccountBlocked);
        if (await policies.AccessDenialAsync(snap, userId, ct) is { } denial) return Block(ReasonOf(denial));
        if (settings.Invalid) return Block(McpOAuthMessages.Blocked.PolicyInvalid);
        if (!settings.Enabled) return Block(McpOAuthMessages.Blocked.OAuthDisabled);
        if (HostBlocked(ticket, settings) is { } host) return Block(McpOAuthMessages.Blocked.ClientNotAllowed, host);

        var mine = await issuable.ForCurrentUserAsync(ct);
        var available = ticket.Scopes.Where(s => mine.Contains(s) && McpOAuth.Scopes.Contains(s)).ToList();
        if (available.Count == 0) return Block(McpOAuthMessages.Blocked.NoIssuableScope);
        return new Evaluation(null, null, user, snap, settings, available);
    }

    /// <summary>client 文件主機、https 導回主機不在允許清單，或 loopback 導回但政策不允許時，回不允許的那個主機；都允許回 null。</summary>
    public static string? HostBlocked(McpOAuthRequestTicket ticket, McpOAuthSettings settings)
    {
        var clientHost = new Uri(ticket.ClientId).Host;
        if (!McpOAuth.HostAllowed(clientHost, settings.AllowedHosts)) return clientHost;
        if (ticket.Loopback) return settings.AllowLoopback ? null : ticket.RedirectHost;
        return McpOAuth.HostAllowed(ticket.RedirectHost, settings.AllowedHosts) ? null : ticket.RedirectHost;
    }

    /// <summary>剛登入（U-01）：session 的登入時間在 5 分鐘內；沒有這個 claim（上線前發的 cookie）或時間在未來一律視為不是。</summary>
    public bool RecentSignIn(DateTime? authTimeUtc)
    {
        var now = time.GetUtcNow().UtcDateTime;
        return authTimeUtc is { } at && at <= now.AddMinutes(1) && now - at <= McpOAuth.RecentSignIn;
    }

    /// <summary>McpService 403 機器碼去掉 <c>mcp</c> 前綴、首字小寫（<c>mcpNotAllowed</c> → <c>notAllowed</c>，同 <c>me/mcp</c> 的 reason）。</summary>
    private static string ReasonOf(string code) => char.ToLowerInvariant(code[3]) + code[4..];

    public static ServiceResult Expired() => ServiceResult.Invalid("ticket", McpOAuthMessages.Text(McpOAuthMessages.Blocked.RequestExpired),
        McpOAuthMessages.Blocked.RequestExpired);

    public static ServiceResult Used() => ServiceResult.Conflict(McpOAuthMessages.Text(McpOAuthMessages.Blocked.RequestExpired),
        McpOAuthMessages.Blocked.RequestExpired);

    public static ServiceResult Denied(Evaluation e) => ServiceResult.Forbidden(McpOAuthMessages.Text(e.Blocked!, e.Host), e.Blocked!);
}

/// <summary>同意頁讀取憑證（§7.1）；<paramref name="AuthTimeUtc"/> 由 controller 從 session cookie 的 <c>authTime</c> claim 取，不從請求本文來。</summary>
public sealed record InspectMcpOAuthRequest(McpOAuthSite Site, string? Ticket, DateTime? AuthTimeUtc) : IRequest<ServiceResult>;

public sealed class InspectMcpOAuthHandler(ICurrentUser current, McpOAuthGate gate, IMcpTokenRepository tokens, McpTokenViews views)
    : IRequestHandler<InspectMcpOAuthRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(InspectMcpOAuthRequest request, CancellationToken ct)
    {
        var ticket = gate.Ticket(request.Site, request.Ticket);
        if (ticket is null || await gate.NonceUsedAsync(ticket, ct)) return McpOAuthGate.Expired();
        var e = await gate.EvaluateAsync(ticket, current.UserId, ct);
        if (e.Blocked is not null) return ServiceResult.Success(new McpOAuthInspectResponse(e.Blocked, e.Host));

        var now = views.NowUtc;
        var existing = await tokens.ListActiveOAuthByClientTrackedAsync(current.UserId, ticket.ClientId, now, ct);
        var defaults = e.Available.Where(McpScopes.DefaultChecked.Contains).ToList();
        return ServiceResult.Success(new McpOAuthInspectResponse(
            null, null, ticket.ClientName, new Uri(ticket.ClientId).Host, ticket.RedirectHost, ticket.Loopback, e.User!.UserId, e.User.DisplayName,
            e.Available, defaults, views.Today.AddDays(e.Snapshot.TokenDefaultLifetimeDays), views.Today.AddDays(e.Snapshot.TokenMaxLifetimeDays),
            !gate.RecentSignIn(request.AuthTimeUtc), e.User.TotpEnabledUtc is not null, existing.Count,
            existing.Select(t => t.LastUsedUtc).Where(t => t is not null).Max(), await tokens.CountActiveAsync(current.UserId, now, ct), e.Snapshot.TokenMaxPerUser));
    }
}

/// <summary>
/// 同意頁按「允許」外層（§7.3）：不是交易型請求——需要重新驗證時走 <see cref="IReauthVerifier"/>（同建權杖，失敗的稽核與降速計數不被回滾）；
/// 通過才送內層 <see cref="ApplyApproveMcpOAuthRequest"/>。密碼與碼不寫進稽核。
/// </summary>
public sealed record ApproveMcpOAuthRequest(
    McpOAuthSite Site, string? Ticket, IReadOnlyList<string>? Scopes, DateOnly? ExpiresOn, bool RevokeExisting, string? Password, string? Code,
    string? RecoveryCode, string? ClientIp, DateTime? AuthTimeUtc) : IRequest<ServiceResult>;

public sealed class ApproveMcpOAuthHandler(
    ICurrentUser current, McpOAuthGate gate, IMcpTokenRepository tokens, McpTokenViews views, IReauthVerifier reauth, ISender sender,
    ILogger<ApproveMcpOAuthHandler> logger)
    : IRequestHandler<ApproveMcpOAuthRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(ApproveMcpOAuthRequest request, CancellationToken ct)
    {
        var userId = current.UserId;
        var ticket = gate.Ticket(request.Site, request.Ticket);
        if (ticket is null) return McpOAuthGate.Expired();
        if (await gate.NonceUsedAsync(ticket, ct)) return McpOAuthGate.Used();
        var e = await gate.EvaluateAsync(ticket, userId, ct);
        if (e.Blocked is not null) return McpOAuthGate.Denied(e);

        // 不需要祕密的檢查排在重新驗證之前，沒過不佔限流名額（同建權杖，帳號安全設計 §8.9 第 1 點）
        if (request.Scopes is not { Count: > 0 } || request.Scopes.Any(s => s is null)
            || !McpScopes.TryParse(string.Join(',', request.Scopes), out var scopes) || scopes.Any(s => !e.Available.Contains(s)))
            return ServiceResult.Invalid(McpMessages.ScopesField, McpMessages.TokenScopeInvalid, "tokenScopeInvalid");
        if (McpScopes.MissingRequired(scopes).Count > 0)
            return ServiceResult.Invalid(McpMessages.ScopesField, McpMessages.TokenScopeMissingRequired, "tokenScopeMissingRequired");
        var earliest = views.Today.AddDays(1);
        var latest = views.Today.AddDays(e.Snapshot.TokenMaxLifetimeDays);
        if (request.ExpiresOn is not { } expiresOn || expiresOn < earliest || expiresOn > latest)
            return ServiceResult.Invalid(McpMessages.ExpiresOnField, McpMessages.TokenExpiryInvalid(earliest, latest));
        if (await ApplyApproveMcpOAuthHandler.OverLimitAsync(tokens, userId, ticket.ClientId, request.RevokeExisting, views.NowUtc, e.Snapshot.TokenMaxPerUser, ct))
            return LimitReached(e.Snapshot.TokenMaxPerUser);

        ReauthResult? proof = null;
        if (!gate.RecentSignIn(request.AuthTimeUtc))
        {
            if (string.IsNullOrEmpty(request.Password))
                return ServiceResult.Invalid(ReauthVerifier.PasswordField, MessageRef.Of(MessageText.ReauthPasswordRequired), ReauthVerifier.FailedCode);
            var (ok, error) = await reauth.VerifyWithSecondFactorAsync(userId, request.Password, request.Code, request.RecoveryCode, allowRecovery: true,
                request.ClientIp, ct);
            if (ok is null)
            {
                logger.LogWarning("使用者 {UserId} 同意 AI 服務連接器時重新驗證失敗", userId);
                return error!;
            }
            proof = ok;
        }
        return await sender.Send(new ApplyApproveMcpOAuthRequest(proof, userId, request.Site, ticket, scopes, expiresOn, request.RevokeExisting), ct);
    }

    public static ServiceResult LimitReached(int max) => ServiceResult.Conflict(
        McpOAuthMessages.Text(McpOAuthMessages.Blocked.TokenLimitReached, max: max), McpOAuthMessages.Blocked.TokenLimitReached);
}

/// <summary>
/// 允許內層（交易）：重比 stamp（有重新驗證時）、重查帳號、憑證沒用過、每人上限，新增授權碼列並記稽核 <c>mcp.oauth.approve</c>。
/// <paramref name="Proof"/> 是 null 表示外層判定剛登入、不必重新驗證；只有 <see cref="ApproveMcpOAuthHandler"/> 會送這個請求。
/// </summary>
public sealed record ApplyApproveMcpOAuthRequest(
    ReauthResult? Proof, string UserId, McpOAuthSite Site, McpOAuthRequestTicket Ticket, IReadOnlyList<string> Scopes, DateOnly ExpiresOn, bool RevokeExisting)
    : IRequest<ServiceResult>, ITransactionalRequest, IAuditedRequest
{
    public AuditAction Audit => AuditAction.For("mcp.oauth.approve", AuditTargets.User, UserId);
}

public sealed class ApplyApproveMcpOAuthHandler(
    IAccountRepository accounts, McpPolicies policies, IMcpTokenRepository tokens, IMcpOAuthRepository oauth, IUnitOfWork uow, AuditContext audit,
    McpTokenViews views, ILogger<ApplyApproveMcpOAuthHandler> logger)
    : IRequestHandler<ApplyApproveMcpOAuthRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(ApplyApproveMcpOAuthRequest request, CancellationToken ct)
    {
        var user = await accounts.GetTrackedAsync(request.UserId, ct);
        if (request.Proof is not null && !request.Proof.StillValidFor(user)) return ServiceResult.Unauthorized(MessageRef.Of(MessageText.SignInRequired));
        if (!McpTokenViews.AccountUsable(user))
            return ServiceResult.Forbidden(McpOAuthMessages.Text(McpOAuthMessages.Blocked.AccountBlocked), McpOAuthMessages.Blocked.AccountBlocked);
        var ticket = request.Ticket;
        if (await oauth.NonceUsedAsync(ticket.Nonce, ct)) return McpOAuthGate.Used();
        var snap = await policies.ReadAsync(ct);
        var now = views.NowUtc;
        if (await OverLimitAsync(tokens, request.UserId, ticket.ClientId, request.RevokeExisting, now, snap.TokenMaxPerUser, ct))
            return ApproveMcpOAuthHandler.LimitReached(snap.TokenMaxPerUser);

        var code = McpSecrets.NewAuthorizationCode();
        oauth.AddCode(new McpOAuthCode
        {
            CodeHash = McpSecrets.Hash(code), RequestNonce = ticket.Nonce, UserId = request.UserId, ClientId = ticket.ClientId, ClientName = ticket.ClientName,
            RedirectUri = ticket.RedirectUri, RedirectHost = ticket.RedirectHost, CodeChallenge = ticket.CodeChallenge, Scopes = McpScopes.Join(request.Scopes),
            Resource = ticket.Resource, GrantExpiresUtc = views.ExpiresUtcOf(request.ExpiresOn), RevokeExisting = request.RevokeExisting,
            CreatedUtc = now, ExpiresUtc = now + McpOAuth.CodeLifetime,
        });
        await uow.CommitAsync(ct);

        audit.Target(request.UserId, user!.DisplayName);
        audit.Detail("scopes", McpScopes.Join(request.Scopes));
        audit.Detail("clientHost", new Uri(ticket.ClientId).Host);
        audit.Detail("redirectHost", ticket.RedirectHost);
        audit.Detail("loopback", ticket.Loopback);
        audit.Detail("expiresOn", request.ExpiresOn.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        logger.LogInformation("使用者 {UserId} 允許 AI 服務連接器（{ClientHost}）", request.UserId, new Uri(ticket.ClientId).Host);
        return ServiceResult.Success(new McpOAuthRedirect(McpOAuthMessages.AppendQuery(ticket.RedirectUri,
            ("code", code), ("state", ticket.State), ("iss", request.Site.Issuer))));
    }

    /// <summary>每人上限（U-07、U-08）：有效的個人權杖＋授權合計；要撤銷舊連線時，會被取代的同 client 授權不計。</summary>
    public static async Task<bool> OverLimitAsync(
        IMcpTokenRepository tokens, string userId, string clientId, bool revokeExisting, DateTime now, int max, CancellationToken ct)
    {
        var active = await tokens.CountActiveAsync(userId, now, ct);
        if (revokeExisting) active -= (await tokens.ListActiveOAuthByClientTrackedAsync(userId, clientId, now, ct)).Count;
        return active >= max;
    }
}

/// <summary>
/// 同意頁按「拒絕」或被擋時的「返回 AI 服務」（§7.3）：憑證有效就回帶 <c>error=access_denied</c> 的導回網址，寫稽核 <c>mcp.oauth.deny</c>。
/// 原因由後端重算：被 §7.1 擋下就記擋下原因，否則是 <c>userDenied</c>（不收前端給的原因）。
/// </summary>
public sealed record DenyMcpOAuthRequest(McpOAuthSite Site, string? Ticket) : IRequest<ServiceResult>;

public sealed class DenyMcpOAuthHandler(ICurrentUser current, McpOAuthGate gate, IAuditLog audit, ILogger<DenyMcpOAuthHandler> logger)
    : IRequestHandler<DenyMcpOAuthRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(DenyMcpOAuthRequest request, CancellationToken ct)
    {
        var ticket = gate.Ticket(request.Site, request.Ticket);
        if (ticket is null) return McpOAuthGate.Expired();
        var e = await gate.EvaluateAsync(ticket, current.UserId, ct);
        var reason = e.Blocked ?? McpOAuthMessages.Reasons.UserDenied;
        var summary = new AuditSummary();
        summary.Add("clientHost", new Uri(ticket.ClientId).Host);
        summary.Add("redirectHost", ticket.RedirectHost);
        try
        {
            await audit.WriteNowAsync(new AuditEntry("mcp.oauth.deny", AuditResult.Denied, AuditTargets.User, current.UserId, e.User?.DisplayName,
                ReasonCode: reason, Summary: summary.ToJson()), ct);
        }
        catch (AuditWriteException ex)
        {
            // 稽核寫不進去照樣讓使用者回到 AI 服務（拒絕本身不授予任何東西）
            logger.LogError(ex.InnerException, "AI 服務連接器拒絕的稽核寫不進去（{Reason}）", reason);
        }
        return ServiceResult.Success(new McpOAuthRedirect(AuthorizeMcpOAuthHandler.Back(ticket.RedirectUri, McpOAuthMessages.Protocol.AccessDenied,
            ticket.State, request.Site)));
    }
}
