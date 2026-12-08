namespace DynamicModules.Domain.Entities.Dynamic;

/// <summary>
/// 送給廠商維運中心的原文紀錄（O3 設計 §12.3 <c>Dynamic_OpsCenterSentLog</c>）：先寫原文（結果 <c>sending</c>）再送，送完寫回結果，
/// 程式在送出途中當掉原文也已留下（使用者 2026-11-11 裁決「看得到送出的每一則原文」）。保留 <c>ops.centerSentLogRetentionDays</c>。
/// </summary>
public class OpsCenterSentLog
{
    public const int KindMax = 20, EndpointMax = 100, ResultCodeMax = 50, ResponseSummaryMax = 1000;

    /// <summary>種類：雲端推送（o3c）、匿名回報、新版本查詢。</summary>
    public const string KindPush = "push", KindTelemetry = "telemetry", KindUpdateCheck = "updateCheck";

    /// <summary>送出前先記的結果代碼。</summary>
    public const string Sending = "sending";

    public long Id { get; set; }
    /// <summary>寫入原文的時間（UTC）。</summary>
    public DateTime SentUtc { get; set; }
    public string Kind { get; set; } = "";
    /// <summary>路徑，不含主機（例 <c>/v1/telemetry</c>）。</summary>
    public string Endpoint { get; set; } = "";
    /// <summary>送出的原文，一字不改；新版本查詢沒有 body，是 null。</summary>
    public string? PayloadJson { get; set; }
    public int ItemCount { get; set; }
    /// <summary>HTTP 狀態；沒有回應（網路錯誤、逾時、送出途中當掉）時 null。</summary>
    public int? HttpStatus { get; set; }
    public string ResultCode { get; set; } = Sending;
    /// <summary>新版本查詢存最新版號與安全修正；其他存回應的代碼與 Retry-After。</summary>
    public string? ResponseSummary { get; set; }
    public int? DurationMs { get; set; }
}
