using DynamicModules.Application.Common;

namespace DynamicModules.Application.Dynamic.McpService.OAuth;

/// <summary>
/// AI 服務連接器（mcp4a）的機器碼與訊息（mcp4 設計 §13）：文字在 <see cref="MessageText"/> 四語表，這裡只組鍵與參數。
/// 同意頁的擋下原因（<see cref="Blocked"/>）是前後端契約；OAuth 協定的錯誤代碼（<see cref="Protocol"/>）照 RFC 6749、8707，
/// <c>error_description</c> 一律是固定英文、不夾帶 client 或使用者的資料。
/// </summary>
public static class McpOAuthMessages
{
    /// <summary>同意頁與授權端點錯誤畫面的原因代碼。</summary>
    public static class Blocked
    {
        public const string ClientNotAllowed = "clientNotAllowed", ClientMetadataInvalid = "clientMetadataInvalid", RedirectUriInvalid = "redirectUriInvalid",
            RequestExpired = "oauthRequestExpired", RequestInvalid = "oauthRequestInvalid", OAuthDisabled = McpMessages.CodeOAuthDisabled, PolicyInvalid = "oauthPolicyInvalid",
            NoIssuableScope = "noIssuableScope", TokenLimitReached = "tokenLimitReached",
            // 沿用 me/mcp 的 reason（McpService 403 機器碼去掉 mcp 前綴）
            AccountBlocked = "accountBlocked", Disabled = "disabled", NotAllowed = "notAllowed", McpPolicyInvalid = "policyInvalid";
    }

    /// <summary>稽核原因（mcp4 設計 §9）。</summary>
    public static class Reasons
    {
        public const string UserDenied = "userDenied", CodeReuse = "codeReuse", RefreshReuse = "refreshReuse", PkceMismatch = "pkceMismatch",
            AccountBlocked = "accountBlocked", PolicyDenied = "policyDenied", LimitReached = "limitReached";
    }

    /// <summary>OAuth 協定的錯誤代碼。</summary>
    public static class Protocol
    {
        public const string InvalidRequest = "invalid_request", InvalidGrant = "invalid_grant", InvalidTarget = "invalid_target",
            InvalidScope = "invalid_scope", AccessDenied = "access_denied", UnsupportedGrantType = "unsupported_grant_type";

        /// <summary>固定英文說明（給程式看，§13）。</summary>
        public static string Description(string error) => error switch
        {
            InvalidRequest => "The request is missing a required parameter or is malformed.",
            InvalidGrant => "The authorization grant is invalid, expired, revoked, or was issued to another client.",
            InvalidTarget => "The requested resource is not served by this authorization server.",
            InvalidScope => "The requested scope exceeds the scope granted by the resource owner.",
            AccessDenied => "The resource owner denied the request.",
            UnsupportedGrantType => "The grant type is not supported.",
            _ => "The request failed.",
        };
    }

    /// <summary>同意頁原因代碼對應的訊息（approve、deny 被擋時的回應本文）。</summary>
    public static MessageRef Text(string code, string? host = null, int max = 0) => code switch
    {
        Blocked.ClientNotAllowed => MessageRef.Of(MessageText.McpOAuthClientNotAllowed, host ?? ""),
        Blocked.ClientMetadataInvalid => MessageRef.Of(MessageText.McpOAuthClientMetadataInvalid),
        Blocked.RedirectUriInvalid => MessageRef.Of(MessageText.McpOAuthRedirectUriInvalid),
        Blocked.RequestExpired => MessageRef.Of(MessageText.McpOAuthRequestExpired),
        Blocked.OAuthDisabled => MessageRef.Of(MessageText.McpOAuthDisabled),
        Blocked.PolicyInvalid => MessageRef.Of(MessageText.McpOAuthPolicyInvalid),
        Blocked.NoIssuableScope => MessageRef.Of(MessageText.McpOAuthNoIssuableScope),
        Blocked.TokenLimitReached => MessageRef.Of(MessageText.McpOAuthTokenLimitReached, max),
        Blocked.AccountBlocked => MessageRef.Of(MessageText.McpAccountBlocked),
        Blocked.Disabled => MessageRef.Of(MessageText.McpDisabled),
        Blocked.NotAllowed => MessageRef.Of(MessageText.McpNotAllowed),
        Blocked.McpPolicyInvalid => MessageRef.Of(MessageText.McpPolicyInvalid),
        _ => throw new ArgumentOutOfRangeException(nameof(code), code, "不是同意頁的原因代碼"),
    };

    /// <summary>在網址後面加上 query 參數（值為 null 的略過）；原網址已有 query 就接在後面。</summary>
    public static string AppendQuery(string url, params (string Key, string? Value)[] parameters)
    {
        var pairs = parameters.Where(p => p.Value is not null).Select(p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value!)).ToList();
        if (pairs.Count == 0) return url;
        return url + (url.Contains('?', StringComparison.Ordinal) ? "&" : "?") + string.Join("&", pairs);
    }

    /// <summary>Formwright 自己的錯誤畫面（redirect 還不可信時，§6.4）：<c>/account/ai-connect#error=&lt;代碼&gt;</c>，可帶主機名稱。</summary>
    public static string ErrorPage(McpOAuthSite site, string code, string? host = null) =>
        site.ConsentPage + "#error=" + Uri.EscapeDataString(code) + (host is null ? "" : "&host=" + Uri.EscapeDataString(host));
}
