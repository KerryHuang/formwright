using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Domain.Repositories.Dynamic;

public interface IEventRepository
{
    Task<ModuleEvent?> GetByKeyAsync(string key, CancellationToken ct);
    /// <summary>全部事件（含停用的），依 Key 排序，不追蹤。</summary>
    Task<List<ModuleEvent>> ListAsync(CancellationToken ct);
    /// <summary>全部事件（含停用的），依 Key 排序，追蹤（刪除群組時清通知對象用）。</summary>
    Task<List<ModuleEvent>> ListTrackedAsync(CancellationToken ct);
    /// <summary>以該模組為來源的事件（含停用的），依 Key 排序，不追蹤。</summary>
    Task<List<ModuleEvent>> ListBySourceAsync(long sourceModuleId, CancellationToken ct);
    /// <summary>以該模組為來源的啟用事件，不追蹤。</summary>
    Task<List<ModuleEvent>> ListActiveBySourceAsync(long sourceModuleId, CancellationToken ct);
    void Add(ModuleEvent e);
    void Remove(ModuleEvent e);
}

public interface IEventFactRepository
{
    Task<EventFact?> FindAsync(string eventKey, string effectCode, long sourceRecordId, long itemKey, CancellationToken ct);
    /// <summary>某事件的某效果為這筆來源記錄新增（或沖銷）的全部事實，依 Id 遞增，不追蹤。</summary>
    Task<List<EventFact>> ListByEffectAsync(string eventKey, string effectCode, long sourceRecordId, CancellationToken ct);
    /// <summary>這筆記錄作為來源的全部事實（含其他請求產生的），依 Id 遞增，不追蹤。</summary>
    Task<List<EventFact>> ListBySourceAsync(long sourceRecordId, CancellationToken ct);
    /// <summary>這筆記錄是否已有任何事實（含不鎖來源的，刪除守衛用，每次都查）。</summary>
    Task<bool> AnyBySourceAsync(long sourceRecordId, CancellationToken ct);
    /// <summary>這筆記錄是否已有鎖來源的事實（事實鎖：修改與重算，s4p3 K-10；每次都查）。</summary>
    Task<bool> AnyLockingBySourceAsync(long sourceRecordId, CancellationToken ct);
    /// <summary>這個事件的這個效果代號留過事實（不分來源）；升級預覽判斷 firedEffect 用（套件更新設計 T49）。</summary>
    Task<bool> AnyByEffectAsync(string eventKey, string effectCode, CancellationToken ct);
    /// <summary>這個事件留過的事實筆數（不分效果與來源）；整合卸除判斷有沒有歷史資料用（s2e §4.15）。</summary>
    Task<int> CountByEventAsync(string eventKey, CancellationToken ct);
    /// <summary>
    /// ids 之中，在這個請求之前就已經有鎖來源事實的記錄 Id（寫入後盾用；不鎖來源的事實不算，K-10）。「這個請求」指這個 repository 實例（每請求一個 scope）
    /// 經 <see cref="Add"/> 加入的事實；不用 OperationId 判斷，因為 Idempotency-Key 是客戶端給的，別的請求可以帶同一個值。
    /// </summary>
    Task<HashSet<long>> ListFrozenBeforeAsync(IReadOnlyCollection<long> sourceRecordIds, CancellationToken ct);
    /// <summary>某模組（以代號指定）內有鎖來源事實的來源記錄 Id；明細模組用它查表頭模組（K-10：不鎖來源的事實不算）。</summary>
    Task<HashSet<long>> ListSourceIdsInModuleKeyAsync(string moduleKey, CancellationToken ct);
    /// <summary>事實的目標記錄 Id 為 targetRecordId 的事實（連動結果的反查）。</summary>
    Task<List<EventFact>> ListByTargetAsync(long targetRecordId, CancellationToken ct);
    /// <summary>目標是這筆記錄的事實裡 Id 最小的一筆（記錄來源 C-13）。</summary>
    Task<EventFact?> FirstByTargetAsync(long targetRecordId, CancellationToken ct);
    /// <summary>某模組裡有鎖來源事實的來源記錄 Id（定義變更的整批重算要跳過它們，設計 §10.4；K-10：不鎖來源的事實不算）。</summary>
    Task<HashSet<long>> ListSourceIdsInModuleAsync(long moduleId, CancellationToken ct);
    void Add(EventFact fact);
}

public interface ICheckRepository
{
    Task<ModuleCheck?> GetByKeyAsync(string key, CancellationToken ct);
    Task<List<ModuleCheck>> ListAsync(CancellationToken ct);
    Task<List<ModuleCheck>> ListByModuleAsync(long moduleId, CancellationToken ct);
    Task<List<ModuleCheck>> ListActiveByModuleAsync(long moduleId, CancellationToken ct);
    void Add(ModuleCheck c);
    void Remove(ModuleCheck c);
}

public interface ILedgerRepository
{
    /// <summary>該模組的分錄設定，有追蹤。</summary>
    Task<ModuleLedger?> GetByModuleAsync(long moduleId, CancellationToken ct);
    Task<List<ModuleLedger>> ListAsync(CancellationToken ct);
    /// <summary>該模組是否設定為分錄（不載入實體，寫入路徑每次都問）。</summary>
    Task<bool> IsLedgerModuleAsync(long moduleId, CancellationToken ct);
    Task<LedgerReversal?> FindReversalOfAsync(long originalRecordId, CancellationToken ct);
    Task<LedgerReversal?> FindReversalByAsync(long reversalRecordId, CancellationToken ct);
    /// <summary>這些記錄裡哪些是沖銷單（#639：清單類的呼叫端一次查完）。</summary>
    Task<List<long>> ListReversalIdsAsync(IReadOnlyCollection<long> recordIds, CancellationToken ct);
    void AddReversal(LedgerReversal r);
    void Add(ModuleLedger l);
    void Remove(ModuleLedger l);
}

public interface IOperationRepository
{
    Task<OperationRecord?> GetAsync(string userId, string key, CancellationToken ct);
    void Add(OperationRecord record);
    /// <summary>刪除建立時間早於 cutoff 的紀錄（單句 DELETE，CreatedTime 有索引）。</summary>
    Task PurgeOlderThanAsync(DateTime cutoff, CancellationToken ct);
}
