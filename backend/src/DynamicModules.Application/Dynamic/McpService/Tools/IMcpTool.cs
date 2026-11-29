using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.McpService.Confirmations;
using DynamicModules.Domain.Mcp;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.McpService.Tools;

/// <summary>
/// 一個 MCP 工具（mcp1a 計畫判斷 19）。工具類別的建構函式只收 <c>ISender</c>／<c>IMediator</c>（架構測試鎖住，T4）：
/// 資料一律經既有 request 取得，權限全走既有 behavior 與 guard。名稱、描述、參數說明是固定英文（<see cref="McpTexts"/>）。
/// </summary>
public interface IMcpTool
{
    McpToolDescriptor Descriptor { get; }
    /// <summary>固定的 JSON Schema 字串（英文說明）。</summary>
    string InputSchemaJson { get; }
    /// <summary>固定英文描述。</summary>
    string Description { get; }
    /// <summary>唯讀與寫入工具執行。</summary>
    Task<McpToolOutcome> RunAsync(McpToolCall call, CancellationToken ct);

    /// <summary>高風險工具的預演（參數沒有 <c>confirmationCode</c>）：回給使用者看的摘要與目標現在的版本，不寫任何東西。</summary>
    Task<McpPreview> PreviewAsync(McpToolCall call, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>高風險工具的執行：組出實作 <see cref="IMcpConfirmedRequest"/> 的請求、帶上 <paramref name="ticket"/> 送出。</summary>
    Task<McpToolOutcome> ExecuteAsync(McpToolCall call, McpConfirmationTicket ticket, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>
    /// 寫入路徑（mcp2b）：工具一律用 <see cref="RunAsync"/> 送冪等寫入請求；被設成高風險時，執行器先用 <see cref="PreviewAsync"/> 預演，
    /// 確認時在上膛的寫入稽核裡驗碼（<c>McpWriteAuditBehavior</c>），不走 <see cref="ExecuteAsync"/>。
    /// 預設：宣告為一般寫入的工具是 true；宣告為高風險、送非冪等確認請求（<c>IMcpConfirmedRequest</c>）的工具是 false。
    /// </summary>
    bool UsesWritePath => Descriptor.Risk == McpRisk.Write;
}

/// <summary>
/// 高風險工具的預演結果：<see cref="Summary"/> 給使用者看（進 <c>data.preview</c>，存一份截短的進確認列），
/// <see cref="TargetVersion"/> 是目標現在的版本（執行時 handler 以它比對）。讀不到目標時用 <see cref="Failed"/>。
/// <see cref="Notice"/>：給使用者看的補充說明（例如簽核「尚有未列出的自動效果」，審查 C1），執行器依語系放進 <c>data.notice</c> 與對話框。
/// </summary>
/// <param name="Descriptive">
/// 摘要裡屬描述性文字、對話框可以截短的字串位置，一律用 <see cref="McpSummaryPath"/> 產生。
/// 其他位置的字串（參照、選項、目標鍵等有執行意義、或分辨不了型別的）超過對話框單一值上限就不發對話框（複審 N3）。
/// </param>
public sealed record McpPreview(object? Summary, string TargetVersion, string? TargetKind = null, string? TargetId = null,
    McpToolOutcome? Failure = null, MessageRef? Notice = null, IReadOnlySet<string>? Descriptive = null)
{
    public static McpPreview Failed(McpToolOutcome failure) => new(null, "", Failure: failure);
}

/// <summary>
/// 預演摘要裡一個值的位置（第二次複審 N5）：每個物件鍵寫成「<c>.</c>＋JSON 字串」（引號與跳脫自帶界線），陣列元素寫 <c>[]</c>，從摘要根依序串接，
/// 例如 <c>."arguments"."values"."f_note"</c>。參數鍵不論含 <c>/</c>、<c>.</c>、<c>*</c>、<c>[]</c> 或引號，都編不成另一條路徑。
/// 描述性白名單（<see cref="McpPreview.Descriptive"/>）與執行器走訪摘要都只能用這裡的方法產生，兩邊才會一致。
/// </summary>
public static class McpSummaryPath
{
    public const string Root = "";

    public static string Key(string parent, string key) => parent + "." + JsonSerializer.Serialize(key);

    public static string Item(string parent) => parent + "[]";

    /// <summary>從摘要根依序走過 <paramref name="keys"/> 這些物件鍵。</summary>
    public static string Of(params string[] keys) => keys.Aggregate(Root, Key);
}

/// <summary>一次工具呼叫的輸入：參數（沒帶是空物件）、當次讀到的政策快照、請求語系與它的退回鏈。</summary>
public sealed record McpToolCall(JsonElement Arguments, McpPolicySnapshot Limits, LocaleContext Locale);

/// <summary>
/// 工具執行的結果，還沒格式化。成功時 <see cref="Meta"/>／<see cref="Data"/> 分區；handler 回的失敗放 <see cref="Failure"/>，
/// 由 invoker 依 §6.5 對照成錯誤代碼（工具拿不到訊息目錄）。<see cref="TargetKind"/> 以下是稽核欄位。
/// 結果放不下時（判斷 14）：沒有 <see cref="Resize"/> 的單筆結果回 <c>result_too_large</c>（可附 <see cref="OversizeHint"/>）；
/// 分頁列表回建議的 <c>pageSize</c>；報表明細截斷。
/// <see cref="AuditReason"/> 是寫入工具沒有提交時的稽核原因（<see cref="McpAuditReasons"/>，例如 <c>previewOnly</c> 的 <c>preview</c>）：
/// 執行器只在工具沒回錯誤、本次也沒提交時採用，不在常數集合裡的值不寫。
/// </summary>
public sealed record McpToolOutcome(bool IsError, object? Meta, object? Data, string? ErrorCode = null, MessageRef? ErrorMessage = null,
    IReadOnlyDictionary<string, MessageRef>? Fields = null, int? RetryAfterSeconds = null,
    string? TargetKind = null, string? TargetId = null, int? ResultCount = null, IReadOnlyList<long>? RecordIds = null,
    ServiceResult? Failure = null, McpResize? Resize = null, string? OversizeHint = null, string? AuditReason = null,
    McpInputRequired? InputRequired = null)
{
    public static McpToolOutcome Ok(object? data, object? meta = null) => new(false, meta, data);

    public static McpToolOutcome Error(string code, MessageRef message, IReadOnlyDictionary<string, MessageRef>? fields = null,
        int? retryAfterSeconds = null) => new(true, null, null, code, message, fields, retryAfterSeconds);

    /// <summary>handler 回的失敗結果；錯誤代碼與訊息由 invoker 決定。</summary>
    public static McpToolOutcome From(ServiceResult failure) => new(true, null, null, Failure: failure);

    public static McpToolOutcome InvalidArguments(IReadOnlyDictionary<string, MessageRef> fields) =>
        Error(McpErrorCodes.InvalidArguments, fields.Values.First(), fields);
}

/// <summary>結果放不下時的處理：分頁列表回建議筆數（不截斷，避免下一頁跳過被拿掉的筆）；報表明細截到放得下。</summary>
public enum McpOversize { SuggestPageSize, Truncate }

/// <summary>
/// 結果的可縮小形式：<see cref="Count"/> 是目前的項目數，<see cref="Take"/>(n) 回只含前 n 項的 meta 與 data
/// （報表用 <c>ReportRules.TakeDetail</c>，並在 meta 標 <c>truncated</c>、<c>rowsReturned</c>、<c>rowsTotal</c>）。
/// </summary>
public sealed record McpResize(McpOversize Mode, int Count, Func<int, (object? Meta, object? Data)> Take);

/// <summary>工具結果的錯誤代碼（設計 §6.5、計畫判斷 12）：協定上的機器碼，給模型判斷能不能修正。</summary>
public static class McpErrorCodes
{
    public const string Stale = "stale", Invalid = "invalid", Forbidden = "forbidden", NotFound = "not_found", RateLimited = "rate_limited",
        ConfirmationInvalid = "confirmation_invalid", AuditUnavailable = "audit_unavailable", ResultTooLarge = "result_too_large",
        UnknownTool = "unknown_tool", InvalidArguments = "invalid_arguments", ScopeDenied = "scope_denied", InternalError = "internal_error",
        Conflict = "conflict", IdempotencyKeyReused = "idempotency_key_reused", WriteLoop = "write_loop",
        // mcp2b（設計 §6.3.1）：使用者在 elicitation 對話框拒絕或取消；client 不支援 elicitation 而政策要求拒絕
        ConfirmationDeclined = "confirmation_declined", ElicitationRequired = "elicitation_required";
}

/// <summary>寫入工具成功但沒有提交時，稽核列 <c>ReasonCode</c> 允許的值（mcp2a 判斷 3、9）。</summary>
public static class McpAuditReasons
{
    public const string Preview = "preview";

    public static IReadOnlySet<string> All { get; } = new HashSet<string>(StringComparer.Ordinal) { Preview };
}
