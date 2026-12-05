namespace DynamicModules.Domain.Entities.Dynamic;

/// <summary>
/// 排程觸發的自動動作（s2g4 C-10，設計 §13.3）最後一次執行：每個事件一列，只存目前狀態。
/// LastRunDate 是營運時區的日期（同一天只跑一次）；LastRunUtc 是 UTC（名稱以 Utc 結尾，PostgreSQL 上是 timestamptz）。
/// </summary>
public class EventScheduleRun
{
    public string EventKey { get; set; } = "";
    public DateOnly LastRunDate { get; set; }
    public DateTime LastRunUtc { get; set; }
    /// <summary>succeeded、partiallyFailed、failed。</summary>
    public string Result { get; set; } = "";
    /// <summary>這次符合條件、執行了的記錄數。</summary>
    public int Processed { get; set; }
    public int Failed { get; set; }
    /// <summary>失敗摘要（不含記錄值），截斷到 <see cref="ScheduledJob.LastErrorMax"/>。</summary>
    public string? LastError { get; set; }

    public const string Succeeded = "succeeded", PartiallyFailed = "partiallyFailed", FailedResult = "failed";
}
