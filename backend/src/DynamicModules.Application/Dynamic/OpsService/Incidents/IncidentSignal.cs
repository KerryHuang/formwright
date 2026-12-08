using DynamicModules.Application.Dynamic.OpsService.Alerts;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.OpsService.Incidents;

/// <summary>樣本（C2：原文只留在產品內；security 只帶行為者與稽核列）。</summary>
public sealed record IncidentSampleData(
    DateTime OccurredUtc, string? RequestId, string? UserId, string? Version, string? Route,
    long? AuditLogId = null, string? RawMessage = null, string? RawStack = null, string? Browser = null, string? Locale = null);

/// <summary>
/// 一個事件訊號（維運設計 §17.2.2）：同指紋的訊號合併成一件事件。標題只帶代碼與白名單參數（<see cref="IncidentTitles"/>）。
/// <see cref="Recovered"/> 為真表示來源已恢復（健康檢查回到正常），未結的事件以 <c>recovered</c> 結案。
/// </summary>
public sealed record IncidentSignal
{
    public required string Fingerprint { get; init; }
    public required IncidentSource Source { get; init; }
    public required IncidentCategory Category { get; init; }
    public required IncidentSeverity Severity { get; init; }
    public required string Code { get; init; }
    public required string TitleKey { get; init; }
    public IReadOnlyDictionary<string, object>? TitleParams { get; init; }
    public string? NormalizedMessage { get; init; }
    public string? ModuleKey { get; init; }
    public string? RuleKind { get; init; }
    public long? RuleId { get; init; }
    public string? Route { get; init; }
    /// <summary>只有 server、client：前三個產品呼叫框（O3 §12.3），事件新開時寫進 <c>OpsIncident.Frames</c>。</summary>
    public IReadOnlyList<string>? Frames { get; init; }
    public long Count { get; init; } = 1;
    public required DateTime OccurredUtc { get; init; }
    public required string Version { get; init; }
    public string? RequestId { get; init; }
    public IncidentSampleData? Sample { get; init; }
    public bool Recovered { get; init; }
    /// <summary>通知連結另指（安全類指向那一筆稽核）；null 用事件詳細。</summary>
    public string? Link { get; init; }
    /// <summary>客戶設定類：規則的最後修改者（沒有就建立者），收件人政策的 <c>ruleEditor</c> 解析成他（§17.2.5）。</summary>
    public string? RuleEditor { get; init; }
    /// <summary>站內通知的種類；null＝<c>opsIncident</c>。規則自動暫停用 <c>opsRulePaused</c>（§17.2.5）。</summary>
    public string? NotificationKind { get; init; }
    /// <summary>健康檢查的轉換識別碼與補寫資訊：寄送佇列列對照直送紀錄（§17.2.6）；其他來源為 null。</summary>
    public AlertBackfill? Backfill { get; init; }
    /// <summary>只累加次數、不通知（站內與告警信）：第二步暫停的 24 小時去重（帳號安全設計 §8.3、Q23）。</summary>
    public bool Quiet { get; init; }
}

/// <summary>一次訊號造成的轉換（決定要不要通知，§17.2.2「轉換與通知」）。</summary>
public enum IncidentTransition { None, Opened, Regressed, Escalated, Updated, Resolved, History }
