using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Common.Security;

/// <summary>
/// 寫入範圍檢查（HRM 設計 §8.3、主控裁決 U-02）：新增或修改後的記錄必須仍在這次動作的範圍內，否則 400、錯誤鍵指向主體欄位。
/// 在寫入落盤後、交易提交前用同一個範圍述詞查（<see cref="RecordScopeCheck"/>），不另寫記憶體判斷；失敗由 TransactionBehavior 回滾。
/// 沒宣告主體的模組不檢查（建立者永遠是自己）；範圍不限（含系統身分：事件效果、排程、資料來源、自動轉移與簽核完成的轉移）不檢查。
/// 使用者手動執行的單據轉換以操作者自己的權限建單，照樣檢查（HRM 設計 §8.3，主控裁決）。
/// </summary>
public static class WriteScopeCheck
{
    public const string Code = "dynamic.scope.outOfScope";

    public static bool Applies(Module module, EffectivePermissions perms) =>
        (module.SubjectPersonFieldId is not null || module.SubjectDepartmentFieldId is not null) && !perms.Unrestricted;

    /// <returns>不在範圍內的記錄 id；不適用時空集合。</returns>
    public static async Task<IReadOnlySet<long>> OutOfScopeAsync(
        IRecordRepository records, Module module, EffectivePermissions perms, IReadOnlyCollection<long> recordIds, CancellationToken ct)
    {
        if (!Applies(module, perms) || recordIds.Count == 0) return new HashSet<long>();
        var visible = await records.ListVisibleIdsAsync(module.Id, recordIds, perms.Records, ct, includeDeleted: true);
        return recordIds.Where(id => !visible.Contains(id)).ToHashSet();
    }

    public static async Task<ServiceResult?> RejectAsync(
        IRecordRepository records, Module module, EffectivePermissions perms, Record record, CancellationToken ct) =>
        (await OutOfScopeAsync(records, module, perms, [record.Id], ct)).Count == 0 ? null : Error(module, perms);

    /// <summary>錯誤鍵：主體人員欄位，沒有就主體部門欄位；看不到那個欄位時掛在整筆、不說名稱（#637）。<paramref name="prefix"/> 給匯入的列前綴。</summary>
    public static ServiceResult Error(Module module, EffectivePermissions perms, string prefix = "")
    {
        var fieldId = module.SubjectPersonFieldId ?? module.SubjectDepartmentFieldId;
        var field = module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == fieldId);
        if (field is not null && !perms.CanSee(field))
            return ServiceResult.Invalid(prefix + Dynamic.RecordService.RecordValueProcessor.RecordErrorKey,
                MessageRef.Of(MessageText.ScopeOutOfScope, MessageRef.Of(MessageText.HiddenFieldName)), Code);
        return ServiceResult.Invalid(prefix + (field?.Key ?? "subject"),
            MessageRef.Of(MessageText.ScopeOutOfScope, (object?)field?.LabelI18n ?? $"#{fieldId}"), Code);
    }
}
