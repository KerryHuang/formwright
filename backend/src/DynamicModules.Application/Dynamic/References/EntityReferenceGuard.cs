using DynamicModules.Application.Common;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.References;

/// <summary>引用某個核心參照目標的一個模組與筆數。</summary>
public sealed record EntityReferenceUsage(string ModuleKey, I18nText ModuleName, int Count);

/// <summary>409 的額外資料，WebAPI 展開成 { message, code, references, total }。</summary>
public sealed record EntityReferencedResponse(IReadOnlyList<EntityReferenceUsage> References, int Total);

/// <summary>
/// 核心部門、班別的刪除守衛（HRM 設計 §7.1、§7.4）：被任何未刪除記錄引用（任何模組、含未啟用模組與停用欄位，fail closed）就擋，
/// 回 409 並列出模組與筆數。模組名稱與筆數是設計資料，刪部門的人（系統管理員或組織管理）本來就看得到模組清單；不列記錄標題。
/// 完整性照保存值（ValuesJson）算，不靠查詢索引：索引只收啟用欄位，停用欄位的參照在記錄再存檔後會從索引消失（審查 r2 P1）。
/// </summary>
public sealed class EntityReferenceGuard(IModuleRepository modules, IRecordRepository records)
{
    public const string DepartmentCode = "organization.department.referenced";
    public const string WorkScheduleCode = "organization.workSchedule.referenced";

    public async Task<ServiceResult?> BlockIfReferencedAsync(string entityKey, long id, string messageKey, string code, CancellationToken ct)
    {
        var fields = await modules.ListEntityReferenceFieldsAsync(entityKey, ct);
        if (fields.Count == 0) return null;
        var refKey = id.ToString(System.Globalization.CultureInfo.InvariantCulture);

        // 同一筆記錄經多個欄位命中只算一次
        var hits = new Dictionary<long, Domain.Entities.Dynamic.Module>();
        foreach (var (source, field) in fields)
            foreach (var record in await records.ListWhereValuesInAsync(source.Id, [new FieldValueIn(field.Key, [refKey])], null, ct))
                hits[record.Id] = source;
        if (hits.Count == 0) return null;

        var usage = hits.Values.GroupBy(m => m.Id)
            .Select(g => new EntityReferenceUsage(g.First().Key, g.First().NameI18n, g.Count()))
            .OrderBy(u => u.ModuleKey, StringComparer.Ordinal).ToList();
        var total = usage.Sum(u => u.Count);
        var list = usage.Select(u => MessageRef.Of(MessageText.ReferenceUsageItem, u.ModuleName, u.Count)).ToArray();
        return ServiceResult.ConflictWith(MessageRef.Of(messageKey, total, list), new EntityReferencedResponse(usage, total), code);
    }
}
