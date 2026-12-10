using System.Security.Cryptography;
using DynamicModules.Application.Common;
using DynamicModules.Domain.Mcp;
using MediatR;
using Microsoft.Extensions.Logging;

namespace DynamicModules.Application.Dynamic.McpService.OAuth;

/// <summary>
/// 授權端點的結果：<see cref="Location"/> 是 302 的目的地；<see cref="CountsAsFailure"/> 為真表示是「redirect 可信之前」的錯誤
/// （client 不在允許清單、CIMD 不符、redirect 不可信），計入來源 IP 降速。
/// </summary>
public sealed record McpAuthorizeOutcome(string Location, bool CountsAsFailure);

/// <summary>
/// <c>GET /oauth/authorize</c>（mcp4 設計 §6.4）。查詢參數由 WebAPI 原樣轉進來；同一個參數出現多次時由 WebAPI 先擋。
/// 不是交易型請求、不讀登入狀態；只讀連接器政策的網域清單與 loopback 開關（第一層 SSRF 防護與 redirect 比對要用）。
/// </summary>
public sealed record AuthorizeMcpOAuthRequest(
    McpOAuthSite Site, string? ClientId, string? RedirectUri, string? ResponseType, string? CodeChallenge, string? CodeChallengeMethod,
    string? State, string? Scope, string? Resource) : IRequest<ServiceResult>;

/// <summary>
/// 依序（§6.4）：政策可讀 → <c>client_id</c> 形狀與主機在允許清單 → 抓 CIMD → <c>redirect_uri</c> 可信；這之前的錯誤一律導到 Formwright 自己的
/// 錯誤畫面，不導回 client。之後的錯誤（<c>response_type</c>、PKCE、<c>resource</c>）才導回 client，帶 <c>error</c>、<c>state</c>、<c>iss</c>。
/// 通過時把整份請求加密成同意請求憑證，導到同意頁 <c>#t=</c>。
/// </summary>
public sealed class AuthorizeMcpOAuthHandler(
    McpPolicies policies, IMcpClientMetadataSource metadata, IMcpOAuthRequestCodec codec, TimeProvider time, ILogger<AuthorizeMcpOAuthHandler> logger)
    : IRequestHandler<AuthorizeMcpOAuthRequest, ServiceResult>
{
    /// <summary>
    /// <c>state</c> 原樣帶回 client；超過這個長度當成格式錯（技術限制：憑證放在網址裡）。錯誤回應必須帶回原本的 state（RFC 6749 §4.1.2.1），
    /// 做不到就不導回，顯示錯誤畫面（mcp4 設計 §14.3 B-04）。
    /// </summary>
    public const int StateMax = 1000;

    private const string Base62 = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

    public async Task<ServiceResult> Handle(AuthorizeMcpOAuthRequest request, CancellationToken ct)
    {
        var site = request.Site;
        var settings = await policies.ReadOAuthAsync(ct);
        if (settings.Invalid) return Done(McpOAuthMessages.ErrorPage(site, McpOAuthMessages.Blocked.PolicyInvalid), false);

        if (!McpOAuth.ClientIdShapeValid(request.ClientId, out var clientUri))
            return Done(McpOAuthMessages.ErrorPage(site, McpOAuthMessages.Blocked.ClientNotAllowed), true);
        if (!McpOAuth.HostAllowed(clientUri.Host, settings.AllowedHosts))
            return Done(McpOAuthMessages.ErrorPage(site, McpOAuthMessages.Blocked.ClientNotAllowed, clientUri.Host), true);

        var client = await metadata.GetAsync(clientUri, ct);
        if (client is null)
        {
            logger.LogInformation("OAuth client 文件無法使用：{ClientHost}", clientUri.Host);
            return Done(McpOAuthMessages.ErrorPage(site, McpOAuthMessages.Blocked.ClientMetadataInvalid), true);
        }

        var redirect = McpOAuth.MatchRedirect(request.RedirectUri, client.RedirectUris, settings.AllowedHosts, settings.AllowLoopback);
        if (redirect is null) return Done(McpOAuthMessages.ErrorPage(site, McpOAuthMessages.Blocked.RedirectUriInvalid), true);

        // redirect 已可信：之後的錯誤導回 client
        var redirectUri = request.RedirectUri!;
        var state = string.IsNullOrEmpty(request.State) ? null : request.State;
        if (state is { Length: > StateMax }) return Done(McpOAuthMessages.ErrorPage(site, McpOAuthMessages.Blocked.RequestInvalid), true);
        if (request.ResponseType != "code" || request.CodeChallengeMethod != "S256" || !McpOAuth.ChallengeValid(request.CodeChallenge))
            return Done(Back(redirectUri, McpOAuthMessages.Protocol.InvalidRequest, state, site), false);
        if (!string.IsNullOrEmpty(request.Resource) && !McpOAuth.ResourceEquals(request.Resource, site.Resource))
            return Done(Back(redirectUri, McpOAuthMessages.Protocol.InvalidTarget, state, site), false);

        var ticket = new McpOAuthRequestTicket(
            client.ClientId, client.ClientName, redirectUri, McpOAuth.HostOf(redirect), McpOAuth.IsLoopbackRedirect(redirect), request.CodeChallenge!, state,
            McpOAuth.RequestedScopes(request.Scope), site.Resource, RandomNumberGenerator.GetString(Base62, 32),
            time.GetUtcNow().UtcDateTime + McpOAuth.RequestLifetime);
        // 各欄位都在上限內，JSON 跳脫與加密後仍可能超過憑證上限：不發出同意頁一定會拒絕的憑證，改回協定錯誤
        var protectedTicket = codec.Protect(ticket);
        if (protectedTicket is null) return Done(Back(redirectUri, McpOAuthMessages.Protocol.InvalidRequest, state, site), false);
        return Done(site.ConsentPage + "#t=" + Uri.EscapeDataString(protectedTicket), false);
    }

    /// <summary>導回 client 的錯誤（RFC 6749 §4.1.2.1）：帶 <c>error</c>、<c>error_description</c>、<c>state</c>（有才帶）、<c>iss</c>（RFC 9207）。</summary>
    public static string Back(string redirectUri, string error, string? state, McpOAuthSite site) =>
        McpOAuthMessages.AppendQuery(redirectUri, ("error", error), ("error_description", McpOAuthMessages.Protocol.Description(error)),
            ("state", state), ("iss", site.Issuer));

    private static ServiceResult Done(string location, bool failure) => ServiceResult.Success(new McpAuthorizeOutcome(location, failure));
}
