using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Domain.Repositories.Dynamic;

public interface IRecordRepository
{
    /// <summary>排除已刪除的記錄。</summary>
    Task<Record?> GetAsync(long id, CancellationToken ct);

    /// <summary>這些 id 裡未刪除的記錄各屬於哪個模組（跨模組一次查，不取值）；不存在或已刪除的不在結果裡。</summary>
    Task<IReadOnlyList<RecordLocation>> LocateAsync(IReadOnlyCollection<long> ids, CancellationToken ct);
    /// <summary>模組全部記錄（含已刪除、追蹤中），供重算 Title；POC 量小全載，上線時要分批。</summary>
    Task<List<Record>> ListAllByModuleAsync(long moduleId, CancellationToken ct);
    /// <summary>模組全部記錄（含已刪除）的 ValuesJson，逐筆串流、不追蹤、只取這一欄；列舉完之前不可在同一個 scope 再發查詢。</summary>
    IAsyncEnumerable<string> StreamAllValuesAsync(long moduleId, CancellationToken ct);
    /// <summary>模組是否有任何記錄，含已刪除的。</summary>
    Task<bool> AnyByModuleAsync(long moduleId, CancellationToken ct);
    /// <summary>模組內未刪除記錄的 Id 與 ValuesJson（不追蹤、只取這兩欄），依 Id 遞增；供守衛逐筆判斷狀態與欄位值。</summary>
    Task<IReadOnlyList<RecordValues>> ListLiveValuesAsync(long moduleId, CancellationToken ct);

    /// <summary>模組裡未刪除、而且這個欄位鍵沒有值的記錄數（缺鍵、null、空白字串、空陣列都算沒有值）；資料庫端計數，不讀出內容。</summary>
    Task<int> CountLiveMissingValueAsync(long moduleId, string fieldKey, CancellationToken ct);
    /// <summary>模組內未刪除記錄的筆數。</summary>
    Task<int> CountByModuleAsync(long moduleId, CancellationToken ct);
    /// <summary>擴充模組中、host 鍵為 hostKey 的未刪除記錄。</summary>
    Task<Record?> GetByHostAsync(long moduleId, string hostKey, CancellationToken ct);
    void Add(Record r);
    /// <summary>報表用：未刪除、在範圍物件內的記錄，依 Id 遞增、不追蹤、不分頁，最多 limit 筆。</summary>
    Task<IReadOnlyList<Record>> ListForReportAsync(long moduleId, RecordScope scope, int limit, CancellationToken ct);
    /// <summary>模組的未刪除記錄，依記錄 JSON 的欄位值過濾（全部條件都要符合；值清單空的回空），再套範圍物件。可手選明細追溯的表頭候選用。</summary>
    Task<IReadOnlyList<Record>> ListWhereValuesInAsync(long moduleId, IReadOnlyList<FieldValueIn> filters, RecordScope scope, CancellationToken ct);
    /// <summary>ids 中屬於該模組且未刪除的記錄（不追蹤、不看資料範圍），供報表帶出參照目標的欄位。</summary>
    Task<IReadOnlyList<Record>> ListByIdsAsync(long moduleId, IReadOnlyCollection<long> ids, CancellationToken ct);
    /// <summary>ids 中屬於該模組、未刪除、且在範圍物件內的記錄 Id。</summary>
    /// <remarks>
    /// 只判斷可見性的單筆檢查走這裡（主控決定 T-02）；<paramref name="includeDeleted"/> 為 true 時已刪除的也算（只判斷範圍，刪除由呼叫端另判）。
    /// 判斷完還要用那筆記錄的值回應讀者時，不能再另外不帶範圍取值，改用 <see cref="ListInScopeAsync"/> 一次查（#525）。
    /// </remarks>
    Task<IReadOnlySet<long>> ListVisibleIdsAsync(long moduleId, IReadOnlyCollection<long> ids, RecordScope scope, CancellationToken ct, bool includeDeleted = false);
    /// <summary>
    /// ids 中屬於該模組、在範圍物件內的記錄（含已刪除，不追蹤）。範圍判斷與取值在同一次查詢：對讀者回應的判斷不可先查可見、
    /// 再另外不帶範圍取值，否則兩次查詢之間記錄改主體就會讀到範圍外的值（#525 修正第一輪）。
    /// </summary>
    Task<IReadOnlyList<Record>> ListInScopeAsync(long moduleId, IReadOnlyCollection<long> ids, RecordScope scope, CancellationToken ct);
    /// <summary>
    /// 模組內未刪除、在範圍物件內的全部記錄（不追蹤），並在同一次查詢帶出每筆有沒有進行中的簽核（#539 修正第二、三輪）：
    /// 回給讀者的筆數要讓集合、值、範圍與簽核狀態來自同一個讀取時間點，不能用另一次查詢的 Id 清單或簽核清單對照。
    /// </summary>
    Task<IReadOnlyList<RecordWithPending>> ListInScopeWithPendingAsync(long moduleId, RecordScope scope, CancellationToken ct);
    /// <summary>ids 中屬於該模組且未刪除的記錄（不看資料範圍），供判斷參照是 missing 還是 restricted。</summary>
    Task<IReadOnlyList<RecordStub>> ListExistingAsync(long moduleId, IReadOnlyCollection<long> ids, CancellationToken ct);
    /// <summary>
    /// 未刪除、在範圍物件內、Title 含 keyword（null 不限）的記錄，依 Title 排序分頁。
    /// <paramref name="filters"/> 不是 null 時只列每個條件都符合的記錄（欄位鍵的值在清單內；任一條件的清單是空的就一筆都不列）。
    /// </summary>
    Task<(IReadOnlyList<RecordStub> items, int total)> QueryLightAsync(
        long moduleId, string? keyword, RecordScope scope, int page, int size, CancellationToken ct,
        IReadOnlyList<FieldValueIn>? filters = null, IReadOnlyCollection<long>? ids = null, IReadOnlyCollection<long>? excludeIds = null);
    /// <summary>依 RecordQuery 篩選、排序、分頁（不追蹤），排除已刪除的記錄；最後一律以 Id 遞減定序。</summary>
    Task<(List<Record> items, int total)> QueryAsync(RecordQuery q, CancellationToken ct);
    /// <summary>
    /// 看板的每欄計數：和 <see cref="QueryAsync"/> 同一套條件（分頁欄位不用），依 groupBy 欄位的值分組；
    /// 值空白的記錄 Key 為 null。groupBy 只能是單選、使用者或參照欄位。
    /// </summary>
    Task<IReadOnlyList<GroupCount>> GroupCountAsync(RecordQuery q, Field groupBy, CancellationToken ct);
    /// <summary>
    /// 看板分頁的資料版本：和 <see cref="QueryAsync"/> 同一套條件下的筆數、Id 總和、最後修改時間。
    /// 有卡片移進、移出、刪除或被改過時至少一項會變，分頁據此判斷位移式的下一頁還接不接得上。
    /// </summary>
    Task<RecordSetVersion> VersionAsync(RecordQuery q, CancellationToken ct);
    /// <summary>參照欄位 fieldId 的值等於 refKey、未刪除、在範圍物件內的記錄，依 Id 遞減分頁（不追蹤）。</summary>
    Task<(IReadOnlyList<Record> Items, int Total)> QueryByRefAsync(
        long fieldId, string refKey, RecordScope scope, int page, int size, CancellationToken ct);
    /// <summary>參照欄位 fieldId 的值等於 refKey、未刪除的記錄（追蹤中、不套資料範圍、不分頁），供刪除規劃。</summary>
    Task<IReadOnlyList<Record>> ListByRefAsync(long fieldId, string refKey, CancellationToken ct);
    /// <summary>
    /// 參照欄位 fieldId 的值等於 refKey、未刪除、在範圍物件內的記錄（不追蹤、依 Id 遞增）。讀者要拿表頭底下明細列的值回應時用（#539）：
    /// 範圍（通常是經明細欄位回到表頭的範圍）與取值同一次查詢，免得表頭判斷完範圍、再讀明細之間表頭移出範圍。
    /// 同一次查詢另回 <see cref="ScopedRows.AnyOutside"/>：有沒有連到 refKey、未刪除、但不在範圍內的列（#539 修正第三輪），
    /// 呼叫端據此分辨「真的沒有明細」與「查明細當下表頭不在範圍內」；範圍外列的值不回給呼叫端。
    /// </summary>
    Task<ScopedRows> ListByRefInScopeAsync(long fieldId, string refKey, RecordScope scope, CancellationToken ct);
    /// <summary>參照欄位 fieldId 的值在 refKeys 之中、未刪除的記錄（追蹤中、不套資料範圍、依 Id 遞增），一次查多個鍵（轉換帳本的明細追溯）。</summary>
    Task<IReadOnlyList<Record>> ListByRefKeysAsync(long fieldId, IReadOnlyCollection<string> refKeys, CancellationToken ct);
    /// <summary>
    /// <see cref="ListByRefKeysAsync"/> 但每列附實際命中的索引鍵（#589）：判斷一列屬於哪個鍵用它，不用保存值猜——兩者不一致時，結果和逐鍵查詢相同。
    /// 一列只回一次。
    /// </summary>
    Task<IReadOnlyList<RefMatch>> ListByRefKeyMatchesAsync(long fieldId, IReadOnlyCollection<string> refKeys, CancellationToken ct);
    /// <summary><see cref="ListByRefInScopeAsync"/> 的多鍵版（#589），每列附命中的索引鍵。</summary>
    Task<ScopedMatches> ListByRefKeysInScopeAsync(long fieldId, IReadOnlyCollection<string> refKeys, RecordScope scope, CancellationToken ct);
    /// <summary>模組裡參照欄位有值（有索引列）的未刪除記錄數。</summary>
    Task<int> CountByRefFieldAsync(long moduleId, long fieldId, CancellationToken ct);
    /// <summary>明細欄位 detailFieldId 指向 parentKey 的明細列 Id（含已刪除：軟刪除不清索引），供讀歷程。</summary>
    Task<IReadOnlyList<long>> ListDetailRowIdsAsync(long detailFieldId, string parentKey, CancellationToken ct);
    /// <summary>刪除某筆記錄在某欄位的索引列（欄位值被清空時用）。</summary>
    Task RemoveFieldIndexAsync(long recordId, long fieldId, CancellationToken ct);
    /// <summary>新記錄（Id == 0）設定 record.Index；既有記錄先刪舊列再加新列。</summary>
    Task ReplaceIndexAsync(Record record, IReadOnlyList<RecordIndex> rows, CancellationToken ct);
    /// <summary>刪除某欄位的全部索引列，再加入 rows（rows 的 RecordId 須已填）。</summary>
    Task ReplaceFieldIndexAsync(long fieldId, IReadOnlyList<RecordIndex> rows, CancellationToken ct);
    /// <summary>
    /// 未刪除記錄中 Id 大於 afterId 的前 take 筆（依 Id 遞增，追蹤中），供分批處理。<paramref name="withDeletedBatches"/>：
    /// 連同已刪除但還能還原的（有刪除批次）；只有資料範圍要用的索引回填可以開。
    /// </summary>
    Task<List<Record>> ListBatchByModuleAsync(long moduleId, long afterId, int take, CancellationToken ct, bool withDeletedBatches = false);
    /// <summary>刪除某欄位的全部索引列（一句 DELETE），並讓 change tracker 忘記已追蹤的舊列；分批回填的第一步。</summary>
    Task ClearFieldIndexAsync(long fieldId, CancellationToken ct);
    void AddIndexRows(IReadOnlyList<RecordIndex> rows);
    /// <summary>分批回填存檔後，讓 change tracker 忘記這批記錄與它們的索引列，記憶體才不隨批次累積。</summary>
    void ReleaseTracked(IReadOnlyList<Record> batch);
    /// <summary>
    /// 該欄位的 ScaledValue 是否需要重建：有數值卻沒有 ScaledValue（升級前建立的索引），或 ScaledValue 不是依目前 scale 算的
    /// （欄位改過小數位數；改的當下沒有檢查引用它，所以舊列沒被重算）。
    /// </summary>
    Task<bool> NeedsScaledBackfillAsync(long fieldId, int scale, CancellationToken ct);
    /// <summary>
    /// 跨記錄驗證的聚合（設計 §5.2）：同一模組內未刪除、符合組鍵與條件的記錄。SQLite 整數加總溢位時丟
    /// <see cref="AggregateOverflowException"/>。呼叫端要先把變更存進資料庫（同一個交易內）。
    /// </summary>
    Task<AggregateResult> AggregateAsync(AggregateQuery query, CancellationToken ct);
    /// <summary>餘額與佔用的分組加總（s2g4 C-06），走索引的 ScaledValue。</summary>
    Task<List<BalanceSumRow>> SumBalanceAsync(BalanceSumQuery query, CancellationToken ct);
    /// <summary>
    /// 改營運時區前的邊界檢查：日期時間欄位的索引（DateValue 不為 null）平移 <paramref name="delta"/> 後會超出 DateTime 範圍的筆數，
    /// 與這些列的最小、最大索引值；沒有超界時 Count 是 0、Min／Max 是 null。
    /// </summary>
    Task<(int Count, DateTime? Min, DateTime? Max)> DateTimeIndexOutOfShiftRangeAsync(TimeSpan delta, CancellationToken ct);
    /// <summary>
    /// 改營運時區時把日期時間欄位的索引平移 <paramref name="delta"/>（日期欄位不動）；回傳更新的列數。
    /// 交易內的 ExecuteUpdate，呼叫端要先用 <see cref="DateTimeIndexOutOfShiftRangeAsync"/> 確認不會超界。
    /// </summary>
    Task<int> ShiftDateTimeIndexAsync(TimeSpan delta, CancellationToken ct);
}

public sealed class AggregateOverflowException(Exception inner) : Exception("加總超出可計算範圍", inner);

/// <summary>一筆未刪除的記錄屬於哪個模組；只用來定位，不帶任何值。</summary>
public sealed record RecordLocation(long Id, long ModuleId);

public record RecordStub(long Id, string Title, string OwnerUserId);

/// <summary>記錄值篩選：欄位鍵 <paramref name="FieldKey"/> 的文字值在 <paramref name="Values"/> 內。</summary>
/// <summary>欄位值（JSON 文字）在 Values 內；IncludeMissing 時沒有這個鍵或值為 null 的記錄也算符合（布林欄位「否」）。</summary>
public record FieldValueIn(string FieldKey, IReadOnlyList<string> Values, bool IncludeMissing = false);

/// <summary>看板每欄的筆數：Key 是單選的選項值（opt_&lt;id&gt;）或使用者、參照的鍵；null 是沒有值。</summary>
public sealed record GroupCount(string? Key, int Count);

/// <summary>一批記錄的版本（見 <see cref="IRecordRepository.VersionAsync"/>）；LastModified 是資料庫回的文字，只拿來比對。</summary>
public sealed record RecordSetVersion(long Count, long IdSum, string? LastModified);

/// <summary>記錄的 Id 與值（ValuesJson），不帶其他欄位。</summary>
public record RecordValues(long Id, string ValuesJson);

/// <summary>同一次查詢讀到的範圍內記錄，與有沒有被範圍排除的記錄（見 <see cref="IRecordRepository.ListByRefInScopeAsync"/>）。</summary>
public sealed record ScopedRows(IReadOnlyList<Record> Rows, bool AnyOutside);

/// <summary>依參照索引查到的一列與它命中的索引鍵。</summary>
public sealed record RefMatch(Record Record, string RefKey);

/// <summary><see cref="ScopedRows"/> 的多鍵版。</summary>
public sealed record ScopedMatches(IReadOnlyList<RefMatch> Matches, bool AnyOutside);

/// <summary>記錄的 Id、值，與同一次查詢讀到的「有沒有進行中的簽核」（見 <see cref="IRecordRepository.ListInScopeWithPendingAsync"/>）。</summary>
public sealed record RecordWithPending(long Id, string ValuesJson, bool PendingApproval);
