using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Domain.Repositories.Dynamic;

public interface IModuleRepository
{
    // 交易中的快取（#264）：同一個 scope、同一個交易、定義沒有寫入時，含子表的 GetById／GetByKey 回同一個追蹤實體不重查；
    // ListWithFields、ListIncomingReferenceFields、ListDetailModules、ListDetailParentKeys、ListRollupsBySourceModule
    // 回的實體是共用的唯讀快照（不追蹤），呼叫端不可修改。交易外每次都查資料庫。

    Task<Module?> GetByKeyAsync(string key, bool includeChildren, CancellationToken ct);
    Task<Module?> GetByIdAsync(long id, bool includeChildren, CancellationToken ct);
    Task<bool> KeyExistsAsync(string key, CancellationToken ct);
    /// <summary>以下三個依子層 Id 找出所屬模組（含全部子層，供 TouchVersion 與同模組檢查）。</summary>
    Task<Module?> GetByBlockIdAsync(long blockId, CancellationToken ct);
    Task<Module?> GetByFieldIdAsync(long fieldId, CancellationToken ct);
    /// <summary>以下兩個給權限判斷用：資料庫現在的定義（含全部子層），不追蹤、也不看這個 scope 追蹤中的實體（#638）；呼叫端自己記住，不逐筆查。</summary>
    Task<Module?> ReadByKeyAsync(string key, CancellationToken ct);
    Task<Module?> ReadByFieldIdAsync(long fieldId, CancellationToken ct);
    Task<Module?> GetByOptionIdAsync(long optionId, CancellationToken ct);
    Task<HashSet<string>> ListUserIdsAsync(CancellationToken ct);
    /// <summary>所有模組（含未啟用）中、啟用中且指向該模組的參照欄位；來源模組只載入區塊與欄位。呼叫端自行過濾來源模組狀態。</summary>
    Task<IReadOnlyList<(Module Source, Field Field)>> ListIncomingReferenceFieldsAsync(string targetModuleKey, CancellationToken ct);
    /// <summary>同上，一次看多個目標模組：查詢次數和目標數無關（#613）。</summary>
    Task<IReadOnlyList<(Module Source, Field Field)>> ListIncomingReferenceFieldsAsync(IReadOnlySet<string> targetModuleKeys, CancellationToken ct);
    /// <summary>一次載入多個完整模組（含子項），查詢次數和 id 數無關（#613）；不存在的 id 不在結果裡。</summary>
    Task<IReadOnlyList<Module>> GetByIdsAsync(IReadOnlyCollection<long> ids, CancellationToken ct);
    /// <summary>所有模組（含未啟用）中指向該既有實體的參照欄位（含停用的欄位）；來源模組只載入區塊與欄位。核心部門、班別的刪除守衛用。</summary>
    Task<IReadOnlyList<(Module Source, Field Field)>> ListEntityReferenceFieldsAsync(string entityKey, CancellationToken ct);
    /// <summary>是否有任何參照欄位（含停用的欄位、任何模組、含自己）指向該模組。</summary>
    Task<bool> IsReferencedAsync(string targetModuleKey, CancellationToken ct);
    /// <summary>以 parentKey 為表頭的明細模組及其明細欄位（啟用中）；子模組只載入區塊與欄位。</summary>
    Task<IReadOnlyList<(Module Child, Field ParentField)>> ListDetailModulesAsync(string parentKey, CancellationToken ct);
    /// <summary>所有明細模組鍵對應的表頭模組鍵，供模組清單標示。</summary>
    Task<IReadOnlyDictionary<string, string>> ListDetailParentKeysAsync(CancellationToken ct);
    /// <summary>來源參照欄位屬於 sourceModuleId 的啟用中彙總欄位；Parent 是彙總欄位所在模組，Source 是來源參照欄位。</summary>
    Task<IReadOnlyList<(Module Parent, Field Rollup, Field Source)>> ListRollupsBySourceModuleAsync(long sourceModuleId, CancellationToken ct);
    /// <summary>該既有實體是否已有擴充模組。</summary>
    Task<bool> HostEntityExistsAsync(string hostEntityKey, CancellationToken ct);
    void Add(Module m);
    /// <summary>移除模組的狀態機。</summary>
    void RemoveWorkflow(Workflow w);
    /// <summary>所有模組的狀態機（追蹤，呼叫端可修改後提交）；刪群組時清理狀態的可修改群組用（gr1 設計 §5.5）。</summary>
    Task<List<Workflow>> ListWorkflowsTrackedAsync(CancellationToken ct);
    /// <summary>移除模組；區塊、欄位、選項、規則由級聯刪除，需先載入子層（includeChildren）。</summary>
    void Remove(Module m);
    Task<List<Module>> ListAsync(CancellationToken ct);
    /// <summary>Active 或 Closed（能查閱）的模組，含區塊與欄位。</summary>
    Task<List<Module>> ListReadableAsync(CancellationToken ct);

    /// <summary>所有模組（含停用、草稿）連同區塊與欄位；給不能因模組停用而漏判的守衛用（例：追溯拓撲）。</summary>
    Task<List<Module>> ListWithFieldsAsync(CancellationToken ct);
}
