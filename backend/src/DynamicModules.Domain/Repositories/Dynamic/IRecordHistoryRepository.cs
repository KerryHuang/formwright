using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Domain.Repositories.Dynamic;

public interface IRecordHistoryRepository
{
    void Add(RecordHistory h);
    /// <summary>
    /// 指定記錄的歷程，依 ChangedTime 遞減、再依 Id 遞減分頁（不追蹤）；page 從 1 開始。
    /// FieldId 在 hiddenFieldIds 裡的列在分頁前排除，總數才不會洩漏看不到的欄位。
    /// </summary>
    Task<(IReadOnlyList<RecordHistory> Items, int Total)> QueryAsync(
        IReadOnlyCollection<long> recordIds, IReadOnlyCollection<long> hiddenFieldIds, int page, int size, CancellationToken ct);

    /// <summary>每筆記錄這個欄位最後一次改動的時間；這個欄位沒有改動歷程的記錄不在結果裡（呼叫端自己退回建立時間）。排程觸發依「進入目前狀態的時間」排序用（s2g4 C-10）。</summary>
    Task<Dictionary<long, DateTime>> LastChangedAsync(IReadOnlyCollection<long> recordIds, long fieldId, CancellationToken ct);
}
