using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Application.Dynamic.ReportService.Data;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Reports;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.ReportService;

/// <summary>存檔與預覽共用的驗證流程：名稱、結構、模組授權、欄位與條件；通過時回傳條件值正規化後的定義。</summary>
public class ReportDefinitionValidator(
    ReportModuleLoader loader, IModuleRepository modules, FieldTypeRegistry registry, ReportLimitReader limitReader, CachedSystemPolicy systemPolicy,
    RequiredTextGuard requiredText)
{
    /// <summary>不檢查名稱（預覽、另存）。</summary>
    /// <param name="existingTopN">另存時來源報表的前 N 名 N：複製不算把 N 加大，政策調低後仍可另存。</param>
    public Task<(ReportDefinition? Definition, ServiceResult? Failure)> ValidateAsync(
        ReportDefinition definition, CancellationToken ct, int? existingTopN = null, int? existingLines = null) =>
        ValidateCoreAsync(false, null, null, definition, existingTopN, existingLines, ct);

    /// <param name="stored">修改前的名稱（新增傳 null），沒改就不檢查新增的必填語系。</param>
    /// <param name="existingTopN">修改前的前 N 名 N（新增傳 null）：調低政策後只擋這次把 N 加大的存檔。</param>
    /// <param name="existingLines">修改前的列結構列數（新增傳 null）：調低政策後只擋這次把列數增加的存檔。</param>
    public Task<(ReportDefinition? Definition, ServiceResult? Failure)> ValidateAsync(
        I18nText? name, I18nText? stored, ReportDefinition definition, CancellationToken ct, int? existingTopN = null, int? existingLines = null) =>
        ValidateCoreAsync(true, name, stored, definition, existingTopN, existingLines, ct);

    private async Task<(ReportDefinition? Definition, ServiceResult? Failure)> ValidateCoreAsync(
        bool checkName, I18nText? name, I18nText? stored, ReportDefinition definition, int? existingTopN, int? existingLines, CancellationToken ct)
    {
        definition = ReportRules.DropIgnoredConditions(definition);
        var errors = new Dictionary<string, MessageRef[]>();
        if (checkName && ReportRules.CheckName(requiredText, name, stored) is { } nameError) errors["name"] = [nameError];
        var limits = await limitReader.GetAsync(ct);
        var maxDays = limits.MaxRangeDays;
        var shape = ReportRules.CheckShape(definition, maxDays, limits.MaxTopN, existingTopN, limits.MaxStatementLines, existingLines);
        if (shape.Count > 0) errors["definition"] = shape.ToArray();
        if (errors.Count > 0) return (null, ServiceResult.Invalid(errors));

        var (set, denied) = await loader.LoadAsync(definition, PermissionAction.Read, ct);
        if (set is null) return (null, denied);
        var (checkErrors, normalized) = ReportRules.Check(definition, set, registry, await modules.ListUserIdsAsync(ct), maxDays, systemPolicy.BusinessOffset);
        if (normalized is null) return (null, ServiceResult.Invalid(ReportRules.ToErrors("definition", checkErrors.Distinct().ToList())));
        if (ReportRules.CheckOthers(normalized, set) is { } othersError)
            return (null, ServiceResult.Invalid(ReportRules.ToErrorRefs("definition", [othersError])));
        return (normalized, null);
    }
}
