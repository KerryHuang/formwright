using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Domain.Repositories.Dynamic;

/// <summary>
/// 永久清除已刪除的記錄（階段 5 設計 §8.4、招募設計 §6.4 RA-02）。只硬刪呼叫端給的記錄與它們的附屬資料，不自己決定範圍；
/// 都要在呼叫端的交易內執行。
/// </summary>
public interface IRecordPurgeRepository
{
    /// <summary>有批次、還沒存到期日的模組（到期日要用模組的保留天數現算）。</summary>
    Task<IReadOnlyList<long>> ListBatchModulesAsync(CancellationToken ct);

    /// <summary>
    /// 到期的批次（含已還原的，只剩批次列要刪），舊到新最多 <paramref name="take"/> 批：存有到期日的以它為準，
    /// 其餘看刪除時間不晚於 <paramref name="deletedBefore"/> 裡所屬模組的界線；模組不在裡面的不列。
    /// </summary>
    Task<IReadOnlyList<PurgeCandidate>> ListDueAsync(IReadOnlyDictionary<long, DateTime> deletedBefore, DateTime nowUtc, int take, CancellationToken ct);

    /// <summary>以版本條件更新取得批次；已被還原、沖銷標記或別的清除改過就回 null。</summary>
    Task<RecordDeleteBatch?> ClaimAsync(PurgeCandidate candidate, CancellationToken ct);

    /// <summary>屬於這一批的記錄，依模組分組；其中有任何一筆不是已刪除就回 null（整批不清）。</summary>
    Task<PurgeMembers?> MembersAsync(long batchId, CancellationToken ct);

    /// <summary>
    /// 明細模組裡早已移除（已刪除、沒有批次）而且表頭在 <paramref name="parentIds"/> 的列。比對欄位值而不是索引：重建索引只算沒刪的記錄，
    /// 靠索引會漏掉已刪除的列。
    /// </summary>
    Task<IReadOnlyList<long>> ListRemovedRowsAsync(long moduleId, string parentKey, IReadOnlyCollection<long> parentIds, CancellationToken ct);

    /// <summary>
    /// 硬刪這些記錄與所有附屬資料；事件事實只有另一端也在範圍內或早已不存在才刪（D-23）。回傳任務留言附件的儲存鍵，檔案由呼叫端在提交後刪。
    /// </summary>
    Task<IReadOnlyList<string>> DeleteRecordsAsync(IReadOnlyCollection<long> recordIds, CancellationToken ct);

    Task DeleteBatchAsync(long batchId, CancellationToken ct);

    /// <summary>刪模組前把它的批次到期日存下來（D-29）：之後模組的保留天數就查不到了。已存過的不動。</summary>
    Task SetPurgeDueAsync(long moduleId, int retentionDays, CancellationToken ct);
}

/// <summary>待清除的批次；<paramref name="RowVersion"/> 是列出當下的版本。</summary>
public sealed record PurgeCandidate(long BatchId, string RowVersion);

/// <summary>一批的成員：模組 → 記錄編號。</summary>
public sealed record PurgeMembers(IReadOnlyDictionary<long, List<long>> ByModule);
