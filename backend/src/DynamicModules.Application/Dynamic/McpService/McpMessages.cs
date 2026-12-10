using System.Globalization;
using DynamicModules.Application.Common;
using DynamicModules.Domain.Mcp;

namespace DynamicModules.Application.Dynamic.McpService;

/// <summary>
/// AI 連線（MCP）回給使用者的訊息（mcp1a 計畫判斷 24）：文字在 <see cref="MessageText"/> 四語表，這裡只組鍵與參數。
/// 機器碼（<c>ServiceResult.Code</c>、401／403 本文的 <c>code</c>）也集中在這裡。
/// </summary>
public static class McpMessages
{
    /// <summary>帳號、站台與政策不符時的 403 機器碼（判斷 7、8）。</summary>
    public const string CodeDisabled = "mcpDisabled", CodeNotAllowed = "mcpNotAllowed", CodeDemoSite = "mcpDemoSite",
        CodeAccountBlocked = "mcpAccountBlocked", CodeTokenLimit = "mcpTokenLimit", CodePolicyInvalid = "mcpPolicyInvalid";

    /// <summary>OAuth access token 呼叫 <c>/mcp</c>、政策 <c>mcp.oauthEnabled</c> 為否時的 403 機器碼（mcp4 設計 §6.6）；個人權杖不受影響。</summary>
    public const string CodeOAuthDisabled = "oauthDisabled";

    /// <summary>設計器工具被政策 <c>mcp.designToolsEnabled</c> 關閉時的稽核原因（mcp3 設計 §7.5）；工具結果的錯誤碼是 forbidden。</summary>
    public const string ReasonDesignToolsDisabled = "designToolsDisabled";

    /// <summary>建立權杖重新輸入密碼被登入降速擋下（429）。</summary>
    public const string CodePasswordThrottled = "mcpPasswordThrottled";

    /// <summary>連線層（<c>/mcp</c>）的機器碼。</summary>
    public const string CodeUnauthorized = "mcpUnauthorized", CodeTokenInQuery = "mcpTokenInQuery", CodeOriginDenied = "mcpOriginDenied",
        CodeHttpsRequired = "mcpHttpsRequired";

    /// <summary><c>/mcp</c> 認證失敗太多次被 IP 降速（429）；訊息沿用 <see cref="Unauthorized"/>。</summary>
    public const string CodeAuthThrottled = "mcpAuthThrottled";

    /// <summary>建立權杖的欄位錯誤鍵（400 的 <c>errors.*</c>）。</summary>
    public const string NameField = "name", ScopesField = "scopes", ExpiresOnField = "expiresOn", PasswordField = "password";

    /// <summary>403 機器碼對應的訊息。</summary>
    public static MessageRef Denial(string code) => code switch
    {
        CodeDisabled => MessageRef.Of(MessageText.McpDisabled),
        CodeNotAllowed => MessageRef.Of(MessageText.McpNotAllowed),
        CodeDemoSite => MessageRef.Of(MessageText.McpDemoSite),
        CodeAccountBlocked => MessageRef.Of(MessageText.McpAccountBlocked),
        CodePolicyInvalid => MessageRef.Of(MessageText.McpPolicyInvalid),
        CodeOAuthDisabled => MessageRef.Of(MessageText.McpOAuthDisabledCall),
        _ => throw new ArgumentOutOfRangeException(nameof(code), code, "不是 MCP 的 403 機器碼"),
    };

    public static MessageRef TokenNameInvalid => MessageRef.Of(MessageText.McpTokenNameInvalid, McpLimits.TokenNameMax);
    public static MessageRef TokenScopeInvalid => MessageRef.Of(MessageText.McpTokenScopeInvalid);
    public static MessageRef TokenScopeMissingRequired => MessageRef.Of(MessageText.McpTokenScopeMissingRequired);

    public static MessageRef TokenExpiryInvalid(DateOnly earliest, DateOnly latest) => MessageRef.Of(MessageText.McpTokenExpiryInvalid,
        earliest.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), latest.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

    public static MessageRef TokenLimitReached(int max) => MessageRef.Of(MessageText.McpTokenLimitReached, max);
    public static MessageRef TokenNotFound => MessageRef.Of(MessageText.McpTokenNotFound);
    public static MessageRef PasswordWrong => MessageRef.Of(MessageText.McpPasswordWrong);
    /// <summary>降速沿用登入的訊息（判斷 16）。</summary>
    public static MessageRef PasswordThrottled => MessageRef.Of(MessageText.LoginFailed);

    public static MessageRef ScopeDenied => MessageRef.Of(MessageText.McpScopeDenied);
    /// <summary>「系統管理員已關閉 AI 設計器工具」（mcp3 設計 §6.2、§11）。</summary>
    public static MessageRef DesignToolsDisabled => MessageRef.Of(MessageText.McpDesignToolsDisabled);
    /// <summary>修改類設計工具帶的 <c>moduleVersion</c> 和模組現在的版本不符（mcp3 設計 §7.4）。</summary>
    public static MessageRef DesignStale => MessageRef.Of(MessageText.McpDesignStale);
    /// <summary>「這項修改會影響既有資料（{原因}，{N} 筆）」（§7.3 (3)）；原因依影響種類。
    /// 必填缺值另外提示「先建成非必填欄位、請使用者補值後再改必填」（I-01 的替代做法）。</summary>
    public static MessageRef AffectsExistingData(string kind, int count) => MessageRef.Of(
        kind == FieldService.DesignImpactKinds.RequiredMissing ? MessageText.McpAffectsExistingDataRequiredMissing : MessageText.McpAffectsExistingData,
        ImpactReason(kind), count);
    /// <summary>新建或變更的設定引用了 AI 看不到的欄位（§7.3 (2)）。</summary>
    public static MessageRef AiMaskedReference => MessageRef.Of(MessageText.McpAiMaskedReference);
    /// <summary>設計寫入超過政策 <c>mcp.designWritesPerMinute</c>（§7.5）。</summary>
    public static MessageRef DesignRateLimited(int max) => MessageRef.Of(MessageText.McpDesignRateLimited, max);
    /// <summary>設計物件的寫入迴圈被擋（§7.6）：時間窗內已成功修改 <paramref name="count"/> 次。</summary>
    public static MessageRef DesignWriteLoop(int count, int minutes) => MessageRef.Of(MessageText.McpDesignWriteLoop, count, minutes);
    /// <summary>整份定義帶了權限（§7.3 (1)、U-06）：拒收，請 AI 改成回建議。</summary>
    public static MessageRef DefinitionPermissionsNotAllowed => MessageRef.Of(MessageText.McpDefinitionPermissionsNotAllowed);
    /// <summary>整份定義的欄位標了「不提供給 AI」（§7.3 (1)）：拒收，請使用者在設計器勾選。</summary>
    public static MessageRef DefinitionAiExclusionNotAllowed => MessageRef.Of(MessageText.McpDefinitionAiExclusionNotAllowed);
    /// <summary>整份定義的模組代碼已存在（§7.2 第 4 步、§11）。</summary>
    public static MessageRef DefinitionModuleKeyExists(string key) => MessageRef.Of(MessageText.McpDefinitionModuleKeyExists, key);
    /// <summary>建成草稿後的固定下一步說明（§7.2）。</summary>
    public static MessageRef DefinitionNextStep => MessageRef.Of(MessageText.McpDefinitionNextStep);
    /// <summary>刪除欄位與模組的預演補充說明（mcp3d，§7.7）：刪除後無法復原。</summary>
    public static MessageRef DeleteIrreversible => MessageRef.Of(MessageText.McpDeleteIrreversible);
    /// <summary>AI 看不到的欄位、含這類欄位的模組，AI 不能刪（mcp3d 代為決定 D-01）。</summary>
    public static MessageRef DeleteAiHidden => MessageRef.Of(MessageText.McpDeleteAiHidden);

    /// <summary>刪除被呼叫者看不到的來源擋下（審查 r1 M2）：只說種類與數量，不帶名稱與 id。</summary>
    public static MessageRef DeleteHiddenSources(int count) => MessageRef.Of(MessageText.McpDeleteHiddenSources, count);

    private static MessageRef ImpactReason(string kind) => kind switch
    {
        FieldService.DesignImpactKinds.RequiredMissing => MessageRef.Of(MessageText.McpImpactRequiredMissing),
        FieldService.DesignImpactKinds.RecalculatesValues => MessageRef.Of(MessageText.McpImpactRecalculatesValues),
        FieldService.DesignImpactKinds.TitleChanged => MessageRef.Of(MessageText.McpImpactTitleChanged),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "不是設計修改的影響種類"),
    };
    public static MessageRef RateLimitedMinute(int max) => MessageRef.Of(MessageText.McpRateLimitedMinute, max);
    public static MessageRef RateLimitedDay(int max) => MessageRef.Of(MessageText.McpRateLimitedDay, max);
    public static MessageRef ConfirmationInvalid => MessageRef.Of(MessageText.McpConfirmationInvalid);
    public static MessageRef AuditUnavailable => MessageRef.Of(MessageText.McpAuditUnavailable);
    public static MessageRef ResultTooLarge => MessageRef.Of(MessageText.McpResultTooLarge, McpLimits.MaxResultChars);
    public static MessageRef UnknownTool => MessageRef.Of(MessageText.McpUnknownTool);
    public static MessageRef InvalidArgument(string name) => MessageRef.Of(MessageText.McpInvalidArgument, name);
    /// <summary>一次標記的通知超過政策 <c>mcp.maxRows</c>（#82）。</summary>
    public static MessageRef TooManyNotificationIds(int max) => MessageRef.Of(MessageText.McpTooManyNotificationIds, max);
    /// <summary>寫入工具的 <c>idempotencyKey</c> 沒帶或格式不符（mcp2a 判斷 5、13）。</summary>
    public static MessageRef IdempotencyKeyRequired => MessageRef.Of(MessageText.McpIdempotencyKeyRequired);
    /// <summary>寫入迴圈被擋（mcp2a 判斷 8）：時間窗內已成功修改 <paramref name="count"/> 次。</summary>
    public static MessageRef WriteLoop(int count, int minutes) => MessageRef.Of(MessageText.McpWriteLoop, count, minutes);
    public static MessageRef InternalError => MessageRef.Of(MessageText.McpInternalError);
    /// <summary>elicitation 對話框被使用者拒絕或取消（mcp2b，設計 §6.3.1 第 3 點）。</summary>
    public static MessageRef ConfirmationDeclined => MessageRef.Of(MessageText.McpConfirmationDeclined);
    /// <summary>client 不支援 elicitation、政策 <c>mcp.highRiskWithoutElicitation</c> 是「拒絕」（mcp2b）。</summary>
    public static MessageRef ElicitationRequired => MessageRef.Of(MessageText.McpElicitationRequired);
    /// <summary>elicitation 對話框的說明：工具名稱與預演摘要（已遮罩，同工具輸出）。</summary>
    public static MessageRef ElicitationMessage(string tool, string preview) => MessageRef.Of(MessageText.McpElicitationMessage, tool, preview);
    /// <summary>對話框裡長文字截短的標示（審查 R6）：全文 <paramref name="length"/> 字。</summary>
    public static MessageRef ElicitationTruncated(int length) => MessageRef.Of(MessageText.McpElicitationTruncated, length);
    /// <summary>確認內容截短後仍超過對話框上限 <paramref name="max"/> 字（審查 R6）：不發對話框。</summary>
    public static MessageRef ElicitationTooLarge(int max) => MessageRef.Of(MessageText.McpElicitationTooLarge, max);
    /// <summary>不是描述性文字的值超過對話框單一值上限 <paramref name="max"/> 字（複審 N3）：截短會看不出實際值，不發對話框。</summary>
    public static MessageRef ElicitationValueTooLong(int max) => MessageRef.Of(MessageText.McpElicitationValueTooLong, max);
    /// <summary>簽核預演的補充說明（審查 C1）：預演只到關卡與狀態，轉移觸發的任務、事件記帳、通知沒有列出。</summary>
    public static MessageRef ApprovalUnlistedEffects => MessageRef.Of(MessageText.McpApprovalUnlistedEffects);
    /// <summary>elicitation 對話框唯一的布林欄位標題。</summary>
    public static MessageRef ElicitationConfirm => MessageRef.Of(MessageText.McpElicitationConfirm);
    public static MessageRef Unauthorized => MessageRef.Of(MessageText.McpUnauthorized);
    public static MessageRef TokenInQuery => MessageRef.Of(MessageText.McpTokenInQuery);
    public static MessageRef OriginDenied => MessageRef.Of(MessageText.McpOriginDenied);
    public static MessageRef HttpsRequired => MessageRef.Of(MessageText.McpHttpsRequired);
}
