namespace DynamicModules.Domain.Entities.Dynamic;

/// <summary>
/// 變更紀錄（s2f 設計 §4.6）：記錄進入變更狀態時開一筆、再確認或取消時結束。Seq 是這筆記錄的第幾次變更（1 起）；
/// 一筆記錄同時最多一筆未結束（ClosedTime 為 null）的紀錄。時間是牆上時間（同 <see cref="RecordHistory.ChangedTime"/>）。
/// </summary>
public class RecordAmendment
{
    public long Id { get; set; }
    public long RecordId { get; set; }
    public long ModuleId { get; set; }
    public int Seq { get; set; }
    /// <summary>進入的變更狀態選項 Id。</summary>
    public long StateOptionId { get; set; }
    public string? Reason { get; set; }
    public string OpenedUserId { get; set; } = "";
    public DateTime OpenedTime { get; set; }
    public string? ClosedUserId { get; set; }
    public DateTime? ClosedTime { get; set; }
    /// <summary>結束時轉到的狀態選項 Id。</summary>
    public long? ClosedToOptionId { get; set; }
    /// <summary>以取消類狀態結束。</summary>
    public bool ClosedByCancel { get; set; }
    /// <summary>進入當下的表頭與明細快照（<c>AmendmentSnapshot</c> 的 JSON）。</summary>
    public string SnapshotJson { get; set; } = "";
    /// <summary>結束時算出的差異（<c>AmendmentDiffData</c> 的 JSON）；未結束為 null。</summary>
    public string? DiffJson { get; set; }

    public const int MaxReasonLength = 500;
}
