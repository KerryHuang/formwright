using DynamicModules.Application.Common;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.References;

/// <summary>引用某個核心參照目標的一個模組與筆數。</summary>
public sealed record EntityReferenceUsage(string ModuleKey, I18nText ModuleName, int Count);

/// <summary>409 的額外資料，WebAPI 展開成 { message, code, references, total }。</summary>
public sealed record EntityReferencedResponse(IReadOnlyList<EntityReferenceUsage> References, int Total);

/// <summary>
/// 核心部門、班別的刪除守衛（HRM 設計 §7.1）：被任何未刪除記錄引用（任何模組、含未啟用模組與停用欄位，fail closed）就擋，
/// 回 409 並列出模組與筆數。模組名稱與筆數是設計資料，刪部門的人（系統管理員或組織管理）本來就看得到模組清單；不列記錄標題。
/// </summary>
public sealed class EntityReferenceGuard(IModuleRepository modules, IRecordRepository records)
{
    public const string DepartmentCode = "organization.department.referenced";
    public const string WorkScheduleCode = "organization.workSchedule.referenced";

    public async Task<ServiceResult?> BlockIfReferencedAsync(string entityKey, long id, string messageKey, string code, CancellationToken ct)
    {
        var fields = await modules.ListEntityReferenceFieldsAsync(entityKey, ct);
        if (fields.Count == 0) return null;
        var counts = await records.CountByRefPerModuleAsync(
            fields.Select(f => f.Field.Id).ToList(), id.ToString(System.Globalization.CultureInfo.InvariantCulture), ct);
        if (counts.Count == 0) return null;
        var usage = fields.Select(f => f.Source).DistinctBy(m => m.Id).Where(m => counts.ContainsKey(m.Id))
            .Select(m => new EntityReferenceUsage(m.Key, m.NameI18n, counts[m.Id])).ToList();
        var total = usage.Sum(u => u.Count);
        var list = usage.Select(u => MessageRef.Of(MessageText.ReferenceUsageItem, u.ModuleName, u.Count)).ToArray();
        return ServiceResult.ConflictWith(MessageRef.Of(messageKey, total, list), new EntityReferencedResponse(usage, total), code);
    }
}
