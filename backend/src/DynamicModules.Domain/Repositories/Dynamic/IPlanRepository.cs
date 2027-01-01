using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Domain.Repositories.Dynamic;

/// <summary>計畫的客戶設定與產出來源（s4p4 K-06、K-07）。存檔由 IUnitOfWork 負責。</summary>
public interface IPlanRepository
{
    /// <summary>全部設定（不追蹤）。</summary>
    Task<List<PlanSetting>> ListSettingsAsync(CancellationToken ct);
    /// <summary>要修改的設定（追蹤）；一律重讀資料庫，不用已追蹤的舊值。沒有設定過回 null。</summary>
    Task<PlanSetting?> GetSettingAsync(string planKey, CancellationToken ct);
    void AddSetting(PlanSetting setting);

    void AddOutputs(IEnumerable<PlanOutput> outputs);
    /// <summary>這些執行紀錄產出的單據（不追蹤），依 Id 遞增。</summary>
    Task<List<PlanOutput>> ListByRunsAsync(IReadOnlyCollection<long> runRecordIds, CancellationToken ct);
    /// <summary>這張單據從哪一次執行來（不追蹤）。</summary>
    Task<PlanOutput?> FindByOutputAsync(long outputRecordId, CancellationToken ct);
    /// <summary>這個計畫產出、記錄還沒刪除的單據（不追蹤），依 Id 遞增；回收判定用。</summary>
    Task<List<PlanOutput>> ListLiveByPlanAsync(string planKey, CancellationToken ct);
    /// <summary>
    /// 這些記錄目前在資料庫裡的樣子：記錄本身、歷程的筆數與位置、任務與子任務（含參與者、留言、附件）、任務規則套用的紀錄。
    /// 每筆記錄固定順序的幾行文字，只用來比對前後是不是一樣；產出完成時與回收前用同一支（s4p 設計 D-115）。不含到期提醒的戳記。
    /// </summary>
    Task<ILookup<long, string>> ListTraceAsync(IReadOnlyCollection<long> recordIds, CancellationToken ct);
    /// <summary>其中有過簽核（任何狀態）、變更紀錄、事件事實或沖銷關係的記錄：這些不寫在記錄本身，但都是用過的痕跡。</summary>
    Task<HashSet<long>> ListMarkedAsync(IReadOnlyCollection<long> recordIds, CancellationToken ct);
    /// <summary>指向這個模組的全部參照欄位，含停用的。</summary>
    Task<List<PlanReferrerField>> ListReferrerFieldsAsync(string moduleKey, CancellationToken ct);
    /// <summary>有沒有記錄（含已刪除的）用這些欄位指到其中任一筆；<paramref name="exceptIds"/> 的不算。停用的欄位查記錄原值，停用期間索引不更新。</summary>
    Task<bool> AnyReferrerAsync(IReadOnlyCollection<PlanReferrerField> fields, IReadOnlyCollection<long> recordIds, IReadOnlyCollection<long> exceptIds, CancellationToken ct);
    /// <summary>計畫的單據來源依對象分組加總（s4p4 K-06），並逐列核對索引與記錄值；Broken 大於 0 就不能用這次的數字。</summary>
    Task<PlanSourceSums> SumSourceAsync(PlanSourceQuery query, CancellationToken ct);
    /// <summary>會計入的列（條件同 <see cref="SumSourceAsync"/>）的 Id，依 Id 遞增；履約核對用。</summary>
    Task<List<long>> ListSourceRowIdsAsync(PlanSourceQuery query, CancellationToken ct);
    /// <summary>帳的維度（參照）與數量裡，索引和記錄值不一致的列數；餘額加總前先核對。</summary>
    Task<long> CountIndexGapsAsync(long moduleId, IReadOnlyList<long> refFieldIds, long qtyFieldId, int qtyScale, CancellationToken ct);
}

/// <summary>一個參照欄位；Indexed 是啟用中、索引可靠。</summary>
public sealed record PlanReferrerField(long FieldId, long ModuleId, string Key, bool Indexed);

/// <summary>
/// 計畫的單據來源：ModuleId 的每一列用 SubjectFieldId 歸到對象、加總 QtyFieldId。ParentFieldId 不是 null 時狀態看表頭（HeaderModuleId）。
/// States 是計入的狀態、KnownStates 是狀態欄位目前全部的選項（都是記錄裡的寫法 opt_&lt;id&gt;）。
/// </summary>
public sealed record PlanSourceQuery(
    long ModuleId, long SubjectFieldId, long QtyFieldId, int QtyScale, long? ParentFieldId, long HeaderModuleId, long StateFieldId,
    IReadOnlyList<string> States, IReadOnlyList<string> KnownStates);

/// <summary>一個對象的合計；MissingQty 是會計入、但數量空白的列數（那個對象不能建議，空白不能當 0）。</summary>
public sealed record PlanSourceRow(string Subject, long ScaledSum, long MissingQty);

public sealed record PlanSourceSums(IReadOnlyList<PlanSourceRow> Rows, long Broken);
