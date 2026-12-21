using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Common.Security;

/// <summary>
/// 單筆是否在資料範圍內（HRM 設計 §8.4、主控決定 T-02）：只判斷可見性，經 <see cref="IRecordRepository.ListVisibleIdsAsync"/> 用同一個範圍述詞在資料庫判斷；
/// 判斷完還要用那筆的值回應讀者的，不用這裡再另外取值，改用 <see cref="IRecordRepository.ListInScopeAsync"/> 一次查（#525）。
/// 不在記憶體比建立者；範圍不限時不查。權限是 null（沒有權限）一律不在範圍內（fail closed）。
/// 只判斷範圍、不看刪除旗標（和舊的記憶體判斷一致，刪除由呼叫端另判）。
/// </summary>
public static class RecordScopeCheck
{
    /// <summary>
    /// 套在 <paramref name="module"/> 記錄上的範圍：明細模組的權限範圍是以表頭表達的（動作與範圍取表頭），經明細欄位回到表頭判斷；
    /// 子表的中間層沒有記錄主體，主體條件不成立（fail closed，hr1b 已知限制）。
    /// </summary>
    public static RecordScope RowsScope(this EffectivePermissions perms, Module module) =>
        ModuleRelations.DetailFieldOf(module) is { } link ? perms.Records.ThroughParent(link.Id) : perms.Records;

    public static async Task<bool> InScopeAsync(
        this IRecordRepository records, EffectivePermissions? perms, Module module, Record record, CancellationToken ct)
    {
        if (perms is null || record.ModuleId != module.Id) return false;
        return await records.InScopeAsync(perms.RowsScope(module), record.ModuleId, record.Id, ct);
    }

    /// <summary>表頭（非明細）模組的記錄；明細列請用帶 <see cref="Module"/> 的多載。</summary>
    public static Task<bool> InScopeAsync(this IRecordRepository records, EffectivePermissions? perms, Record record, CancellationToken ct) =>
        perms is null ? Task.FromResult(false) : records.InScopeAsync(perms.Records, record.ModuleId, record.Id, ct);

    public static async Task<bool> InScopeAsync(this IRecordRepository records, RecordScope scope, long moduleId, long recordId, CancellationToken ct)
    {
        if (scope.IsAll) return true;
        return (await records.ListVisibleIdsAsync(moduleId, [recordId], scope, ct, includeDeleted: true)).Contains(recordId);
    }
}
