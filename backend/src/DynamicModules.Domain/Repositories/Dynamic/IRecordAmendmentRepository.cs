using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Domain.Repositories.Dynamic;

/// <summary>變更紀錄（s2f 設計 §4.6）。</summary>
public interface IRecordAmendmentRepository
{
    /// <summary>未結束的變更紀錄（追蹤，結束時要改它）；沒有回 null。</summary>
    Task<RecordAmendment?> GetOpenAsync(long recordId, CancellationToken ct);
    /// <summary>這筆記錄的變更紀錄總數（含未結束）。</summary>
    Task<int> CountAsync(long recordId, CancellationToken ct);
    /// <summary>這筆記錄的變更紀錄，依 Seq 遞增（不追蹤）。</summary>
    Task<List<RecordAmendment>> ListAsync(long recordId, CancellationToken ct);
    /// <summary>變更紀錄 Id → 序號（不追蹤；歷程顯示「第 N 次變更」用）。</summary>
    Task<Dictionary<long, int>> SeqByIdsAsync(IReadOnlyCollection<long> amendmentIds, CancellationToken ct);
    void Add(RecordAmendment a);
}
