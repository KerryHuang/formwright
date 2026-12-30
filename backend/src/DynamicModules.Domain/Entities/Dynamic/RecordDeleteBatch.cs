using System.Text.Json;

namespace DynamicModules.Domain.Entities.Dynamic;

/// <summary>
/// 刪除批次（階段 5 設計 §8.1、D-22）：每次刪除一筆記錄是一批，連帶刪除的記錄與明細列同一批（<see cref="Record.DeleteBatchId"/>）。
/// 沒有外鍵：根記錄或模組被清除後，批次列要留到到期才清得掉別的模組的連帶成員（D-29）。
/// </summary>
public class RecordDeleteBatch
{
    /// <summary><see cref="Origin"/>：使用者刪的，或事件沖銷時系統刪的（不列出、不能還原，U-14）。</summary>
    public const string UserOrigin = "user", EffectOrigin = "effect";

    public long Id { get; set; }
    public long RootRecordId { get; set; }
    public long ModuleId { get; set; }
    public string DeletedUserId { get; set; } = "";
    public DateTime DeletedUtc { get; set; }
    public AuditChannel Channel { get; set; }
    public string Origin { get; set; } = UserOrigin;
    /// <summary>使用者先刪掉、來源之後才沖銷時填；有值就不列出、不能還原。</summary>
    public DateTime? ReversedUtc { get; set; }
    /// <summary>這批的記錄總數（根＋明細＋連帶刪除）；還原時對不上就是有成員已被永久清除（D-25）。</summary>
    public int MemberCount { get; set; }
    /// <summary>平常是空的，到期日用政策現算；根記錄的模組被刪除時存入，之後以它為準（D-29）。</summary>
    public DateTime? PurgeDueUtc { get; set; }
    /// <summary>GUID 字串；還原、沖銷標記、清除都以它條件更新，三者互斥（D-26）。</summary>
    public string RowVersion { get; set; } = "";
    /// <summary>這次清空的參照與原值，還原時逐筆嘗試接回。</summary>
    public List<ClearedRef> ClearedRefs { get; set; } = [];
    public DateTime? RestoredUtc { get; set; }
    public string? RestoredUserId { get; set; }

    public void TouchRowVersion() => RowVersion = Guid.NewGuid().ToString();
}

/// <summary>刪除時被清空的參照：哪一筆的哪個欄位、原本的值。</summary>
public sealed record ClearedRef(long RecordId, long FieldId, JsonElement Value);
