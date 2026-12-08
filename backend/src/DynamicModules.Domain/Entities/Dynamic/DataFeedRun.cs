namespace DynamicModules.Domain.Entities.Dynamic;

/// <summary>
/// 外部資料來源（tx1a §7、§9.3）的執行狀態：每個來源一列，只存最後一次的結果，來源鍵是主鍵（&lt;應用程式 id&gt;.&lt;feeds[].code&gt;）。
/// LastRunDate 是排程最後一次執行的營運時區日期（同一天不重複排程執行）；時間欄位存 UTC（名稱以 Utc 結尾）。
/// </summary>
public class DataFeedRun
{
    public string FeedKey { get; set; } = "";
    public DateOnly? LastRunDate { get; set; }
    public DateTime? LastStartedUtc { get; set; }
    public DateTime? LastFinishedUtc { get; set; }
    /// <summary>succeeded、failed、skipped（目標關閉等不算失敗的略過）。</summary>
    public string? Result { get; set; }
    public int Written { get; set; }
    public int Skipped { get; set; }
    /// <summary>略過的原因（JSON 陣列，每條是訊息鍵與已解析的參數 <c>{ key, args }</c>，讀取時依讀者語系組字；最多 <see cref="MaxSkipReasons"/> 條）；沒有時是 null。</summary>
    public string? SkipReasonsJson { get; set; }
    /// <summary>失敗原因（同 <see cref="SkipReasonsJson"/> 的一條 <c>{ key, args }</c>），參數過長時截短到放得進 <see cref="ScheduledJob.LastErrorMax"/>。</summary>
    public string? Error { get; set; }
    public int ConsecutiveFailures { get; set; }

    public const string Succeeded = "succeeded", Failed = "failed", SkippedResult = "skipped";

    /// <summary>執行結果最多記幾條略過原因（技術上限，防止來源回大量資料時撐大這一列）。</summary>
    public const int MaxSkipReasons = 20;
}
