using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Common.Security;

/// <summary>
/// 單筆是否在資料範圍內（HRM 設計 §8.4、主控決定 T-02）：只判斷可見性，經 <see cref="IRecordRepository.ListVisibleIdsAsync"/> 用同一個範圍述詞在資料庫判斷；
/// 判斷完還要用那筆的值回應讀者的，不用這裡再另外取值，改用 <see cref="ReadInScopeAsync(IRecordRepository, RecordScope, Record, CancellationToken)"/> 或 <see cref="IRecordRepository.ListInScopeAsync"/> 一次查（#525、#539）。
/// 不在記憶體比建立者；範圍不限時不查。權限是 null（沒有權限）一律不在範圍內（fail closed）。
/// 只判斷範圍、不看刪除旗標（和舊的記憶體判斷一致，刪除由呼叫端另判）。
/// </summary>
public static class RecordScopeCheck
{
    /// <summary>
    /// 表頭（非明細）模組的記錄範圍。明細模組的權限範圍是以根表頭表達的，要逐層連回未刪除的根表頭才能套在列上（#547），
    /// 呼叫端改用 <see cref="DetailChain.AuthorizedAsync"/> 的 <see cref="DetailAccess.Rows"/>；拿明細模組來問一律當成一筆都沒有（fail closed）。
    /// </summary>
    public static RecordScope HeaderScope(this EffectivePermissions perms, Module module) =>
        ModuleRelations.IsDetail(module) ? RecordScope.None : perms.Records;

    public static async Task<bool> InScopeAsync(
        this IRecordRepository records, EffectivePermissions? perms, Module module, Record record, CancellationToken ct)
    {
        if (perms is null || record.ModuleId != module.Id) return false;
        return await records.InScopeAsync(perms.HeaderScope(module), record.ModuleId, record.Id, ct);
    }

    /// <summary>表頭（非明細）模組的記錄；明細列用 <see cref="DetailAccess.Rows"/> 帶範圍判斷。</summary>
    public static Task<bool> InScopeAsync(this IRecordRepository records, EffectivePermissions? perms, Record record, CancellationToken ct) =>
        perms is null ? Task.FromResult(false) : records.InScopeAsync(perms.Records, record.ModuleId, record.Id, ct);

    public static async Task<bool> InScopeAsync(this IRecordRepository records, RecordScope scope, long moduleId, long recordId, CancellationToken ct)
    {
        if (scope.IsAll) return true;
        return (await records.ListVisibleIdsAsync(moduleId, [recordId], scope, ct, includeDeleted: true)).Contains(recordId);
    }

    /// <summary>
    /// 讀者要拿這筆的值（標題、欄位值、由值推得的結果）回應時用（#539）：範圍判斷與取值同一次查詢，回那次查到、未刪除的記錄（不追蹤）；
    /// 範圍外、已刪除或不屬於 <paramref name="located"/> 的模組回 null。<paramref name="located"/> 只用來定位（Id 與所屬模組），它的值不回給讀者。
    /// 範圍不限時沒有範圍可以在兩次查詢之間改變，直接用手上那筆（未刪除才回）。權限是 null 一律 null（fail closed）。
    /// </summary>
    /// <remarks>
    /// 範圍不限的捷徑是例外：不另外查詢，回的就是 <paramref name="located"/> 本身（可能是追蹤中的物件），
    /// 也不保證觀察得到定位之後才發生的刪除或改值；讀取時間點就是定位那一次（#539 修正第一輪）。
    /// </remarks>
    public static async Task<Record?> ReadInScopeAsync(this IRecordRepository records, RecordScope scope, Record located, CancellationToken ct)
    {
        if (scope.IsAll) return located.DeleteFlag ? null : located;
        return (await records.ListInScopeAsync(located.ModuleId, [located.Id], scope, ct)).FirstOrDefault(r => !r.DeleteFlag);
    }

    /// <summary>同 <see cref="ReadInScopeAsync(IRecordRepository, RecordScope, Record, CancellationToken)"/>，範圍取自表頭（非明細）模組的權限。</summary>
    public static Task<Record?> ReadInScopeAsync(this IRecordRepository records, EffectivePermissions? perms, Record located, CancellationToken ct) =>
        perms is null ? Task.FromResult<Record?>(null) : records.ReadInScopeAsync(perms.Records, located, ct);

    /// <summary>同上，另確認記錄屬於 <paramref name="module"/>；不屬於、或它是明細模組時回 null（<see cref="HeaderScope"/>）。</summary>
    public static Task<Record?> ReadInScopeAsync(
        this IRecordRepository records, EffectivePermissions? perms, Module module, Record located, CancellationToken ct) =>
        perms is null || located.ModuleId != module.Id ? Task.FromResult<Record?>(null) : records.ReadInScopeAsync(perms.HeaderScope(module), located, ct);

    /// <summary>
    /// 臨時讀取權（簽核設計 §10.1）放行後用（#539 修正第一輪）：重新讀一次（不追蹤、不看範圍），版本（RowVersion）和
    /// <paramref name="located"/> 相同才回那次讀到的記錄。授權判斷前後版本都沒變，表示這個版本在授權成立時就是目前版本；
    /// 版本不同或已刪除回 null，呼叫端當讀不到（fail closed），不輸出授權之前的舊版本。
    /// </summary>
    public static async Task<Record?> SameVersionAsync(this IRecordRepository records, Record located, CancellationToken ct) =>
        (await records.ListInScopeAsync(located.ModuleId, [located.Id], RecordScope.All, ct))
            .FirstOrDefault(r => !r.DeleteFlag && r.RowVersion == located.RowVersion);

    /// <summary>
    /// 單筆讀取、列印把表頭、明細、子表都組好之後用（#539 修正第二輪）：這筆仍未刪除且在 <paramref name="scope"/> 內，
    /// <paramref name="sameVersion"/> 時版本（RowVersion）還要和輸出的 <paramref name="output"/> 相同。不成立時呼叫端不回已組好的內容，當讀不到（404）：
    /// 組回應途中表頭移出範圍時明細已經少了，臨時讀取權或彙總放寬的依據也只對授權當下的版本成立。
    /// </summary>
    public static async Task<bool> StillReadableAsync(this IRecordRepository records, Record output, RecordScope scope, bool sameVersion, CancellationToken ct) =>
        (await records.ListInScopeAsync(output.ModuleId, [output.Id], scope, ct))
            .Any(r => !r.DeleteFlag && (!sameVersion || r.RowVersion == output.RowVersion));
}

/// <summary>
/// 組一份回應（單筆讀取、列印、結構展開）途中，有沒有明細列因上層記錄當下不在範圍內而被排除（#539 修正第三輪）。
/// 明細查詢以 <see cref="IRecordRepository.ListByRefInScopeAsync"/> 在同一次查詢分辨「真的沒有明細」與「表頭當下不在範圍內」；
/// 有排除就是組到一半表頭移出範圍（之後可能又移回），呼叫端不交出內容不完整的成功結果，當讀不到（404）。
/// </summary>
public sealed class ScopeLoss
{
    public bool Lost { get; private set; }

    /// <summary>記下經關卡讀的明細有沒有被排除的列。</summary>
    public void Note(bool anyOutside) => Lost |= anyOutside;

    /// <summary>記下一次明細查詢的結果，回範圍內的列。</summary>
    public IReadOnlyList<Record> Rows(ScopedRows scoped)
    {
        if (scoped.AnyOutside) Lost = true;
        return scoped.Rows;
    }
}
