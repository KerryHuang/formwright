using DynamicModules.Domain.Authorization;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.RecordService.Commands.DeleteRecord;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.References;

/// <summary>引用某個核心參照目標的一個模組與筆數。</summary>
public sealed record EntityReferenceUsage(string ModuleKey, I18nText ModuleName, int Count);

/// <summary>
/// 409 的額外資料，WebAPI 展開成 { message, code, references, total, hidden }。
/// references 與 total 只含呼叫者看得到的引用；hidden 表示另有看不到的引用（不給數量）。
/// </summary>
public sealed record EntityReferencedResponse(IReadOnlyList<EntityReferenceUsage> References, int Total, bool Hidden);

/// <summary>一種參照目標被擋時的三句訊息（全部看得到、部分看不到、全部看不到）與錯誤代碼。</summary>
public sealed record EntityReferenceMessages(string All, string Partly, string Hidden, string Code);

/// <summary>
/// 核心部門、班別的刪除守衛（HRM 設計 §7.1、§7.4）：被任何未刪除記錄引用（任何模組、含未啟用模組與停用欄位，fail closed）就擋，回 409。
/// <list type="bullet">
/// <item>完整性照保存值（ValuesJson）算，不靠查詢索引：索引只收啟用欄位，停用欄位的參照在記錄再存檔後會從索引消失（審查 r2 P1）。</item>
/// <item>對呼叫者只列看得到的引用（模組可讀、有讀取權、記錄在資料範圍內、參照欄位沒被隱藏，判斷同記錄刪除的揭露規則），
/// 看不到的不列模組、不給筆數，只說「還有你沒有權限查看的引用」（審查 r2 P1）。擋不擋仍以全部引用計算。</item>
/// </list>
/// </summary>
public sealed class EntityReferenceGuard(IModuleRepository modules, IRecordRepository records, DeleteSourceDisclosure disclosure)
{
    public const string DepartmentCode = "organization.department.referenced";
    public const string WorkScheduleCode = "organization.workSchedule.referenced";

    public static readonly EntityReferenceMessages Department = new(
        MessageText.DepartmentReferenced, MessageText.DepartmentReferencedPartly, MessageText.DepartmentReferencedHidden, DepartmentCode);

    public static readonly EntityReferenceMessages WorkSchedule = new(
        MessageText.WorkScheduleReferenced, MessageText.WorkScheduleReferencedPartly, MessageText.WorkScheduleReferencedHidden, WorkScheduleCode);

    public async Task<ServiceResult?> BlockIfReferencedAsync(string entityKey, long id, EntityReferenceMessages messages, CancellationToken ct)
    {
        var fields = await modules.ListEntityReferenceFieldsAsync(entityKey, ct);
        if (fields.Count == 0) return null;
        var refKey = id.ToString(System.Globalization.CultureInfo.InvariantCulture);

        // 同一筆記錄經多個欄位命中只算一次；任一命中欄位看得到就算看得到這筆
        var found = new List<(Domain.Entities.Dynamic.Module Module, Domain.Entities.Dynamic.Record Record, Domain.Entities.Dynamic.Field Field)>();
        foreach (var (source, field) in fields)
            found.AddRange((await records.ListWhereValuesInAsync(source.Id, [new FieldValueIn(field.Key, [refKey])], RecordScope.All, ct)).Select(r => (source, r, field)));
        if (found.Count == 0) return null;
        var visible = await disclosure.VisibleAsync(found.Select(f => (f.Record, f.Field)).ToList(), ct);
        var hits = found.GroupBy(f => f.Record.Id)
            .ToDictionary(g => g.Key, g => (g.First().Module, Visible: g.Any(f => visible.Contains((f.Record.Id, f.Field.Id)))));

        var usage = hits.Values.Where(h => h.Visible).GroupBy(h => h.Module.Id)
            .Select(g => new EntityReferenceUsage(g.First().Module.Key, g.First().Module.NameI18n, g.Count()))
            .OrderBy(u => u.ModuleKey, StringComparer.Ordinal).ToList();
        var total = usage.Sum(u => u.Count);
        var hidden = total < hits.Count;
        var list = usage.Select(u => MessageRef.Of(MessageText.ReferenceUsageItem, u.ModuleName, u.Count)).ToArray();
        var message = usage.Count == 0 ? MessageRef.Of(messages.Hidden)
            : hidden ? MessageRef.Of(messages.Partly, total, list)
            : MessageRef.Of(messages.All, total, list);
        return ServiceResult.ConflictWith(message, new EntityReferencedResponse(usage, total, hidden), messages.Code);
    }
}
