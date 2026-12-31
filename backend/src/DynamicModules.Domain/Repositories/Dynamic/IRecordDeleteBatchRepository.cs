using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Domain.Repositories.Dynamic;

/// <summary>刪除批次與已刪除成員的讀取（階段 5 設計 §8）；一般讀取入口看不到已刪除的記錄，只有這裡看得到。</summary>
public interface IRecordDeleteBatchRepository
{
    void Add(RecordDeleteBatch batch);

    /// <summary>追蹤中；不存在（含已清除）回 null。</summary>
    Task<RecordDeleteBatch?> GetAsync(long id, CancellationToken ct);

    /// <summary>
    /// 回收區清單：使用者刪的、沒被沖銷、還沒還原、<paramref name="deletedAfterUtc"/> 之後刪的批次，而且根記錄在範圍物件內；
    /// 依刪除時間新到舊分頁，不追蹤。根記錄的值與範圍判斷來自同一次查詢。
    /// </summary>
    Task<(IReadOnlyList<DeletedBatchRow> Items, int Total)> ListAsync(
        long moduleId, DateTime deletedAfterUtc, RecordScope scope, int page, int size, CancellationToken ct);

    /// <summary>這筆記錄（不分刪除與否）在範圍物件內。</summary>
    Task<bool> InScopeAsync(Record record, RecordScope scope, CancellationToken ct);

    /// <summary>批次的全部成員（追蹤中），依 Id 遞增。</summary>
    Task<List<Record>> ListMembersAsync(long batchId, CancellationToken ct);

    /// <summary>
    /// 批次現在的狀態與成員編號（依 Id 遞增），不追蹤：分好幾次查詢組出來的回應，組完後用它確認中途沒有被清除、還原或沖銷（#597）。
    /// 批次已清除時 Batch 是 null。
    /// </summary>
    Task<(RecordDeleteBatch? Batch, IReadOnlyList<long> MemberIds)> ReadCurrentAsync(long id, CancellationToken ct);

    /// <summary>不分刪除與否、不追蹤；已永久清除的不在結果裡。</summary>
    Task<List<Record>> ListAnyAsync(IReadOnlyCollection<long> recordIds, CancellationToken ct);

    /// <summary>這筆已刪除的記錄所在、還沒還原的批次（追蹤中）；沒有批次回 null。</summary>
    Task<RecordDeleteBatch?> FindOpenByRecordAsync(long recordId, CancellationToken ct);
}

public sealed record DeletedBatchRow(RecordDeleteBatch Batch, Record Root);
