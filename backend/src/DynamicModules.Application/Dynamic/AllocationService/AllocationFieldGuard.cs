using DynamicModules.Application.Common;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.AllocationService;

/// <summary>
/// 餘額與佔用定義的依賴守衛（審查 R3，設計 §15.3 D-58）：定義引用的欄位（數量、維度、單位、排除條件的維度與旗標、依序建議的排序鍵、自動分配、次數量）
/// 不能停用；數量與次數量欄位另外不能取消可篩選與可排序（加總走索引）。刪除由 EffectReferences 擋。資料完整性守衛，寫死。
/// </summary>
public class AllocationFieldGuard(ILedgerRepository ledgers, IModuleRepository modules, IEventRepository events)
{
    /// <summary>定義引用的欄位；Indexed＝執行期靠索引加總，必須保持有索引。</summary>
    public static IEnumerable<(long FieldId, bool Indexed)> FieldsOf(LedgerDefinition d)
    {
        if (d.Balance is { } b)
        {
            yield return (b.QtyFieldId, true);
            foreach (var x in b.Dims) yield return (x, false);
            if (b.UnitFieldId is { } u) yield return (u, false);
            foreach (var x in b.Exclude)
            {
                yield return (x.ViaFieldId, false);
                yield return (x.FieldId, false);
                if (x.OnlyIf is { } o) { yield return (o.RefFieldId, false); yield return (o.FieldId, false); }
                if (x.SoonDays is { } sd) { yield return (sd.RefFieldId, false); yield return (sd.FieldId, false); }
            }
            // 依序建議的排序鍵（s2g5 審查 R12）：維度與排序欄位都不能停用或刪除；成立前提的欄位也一樣（審查 R8）
            foreach (var k in b.Suggest?.Order ?? [])
            {
                yield return (k.ViaFieldId, false);
                yield return (k.FieldId, false);
                if (k.OnlyIf is { } o) { yield return (o.RefFieldId, false); yield return (o.FieldId, false); }
            }
            // 存檔時自動分配（§10.4，最終審查 A-C1）：子表的維度與數量、需要量、前面維度與成立條件的欄位
            foreach (var f in b.Suggest?.Fill ?? [])
            {
                yield return (f.DimFieldId, false);
                yield return (f.QtyFieldId, false);
                yield return (f.NeedFieldId, false);
                foreach (var x in f.Dims) yield return (x, false);
                foreach (var w in f.When) yield return (w.FieldId, false);
            }
        }
        if (d.Allocation is { } a)
        {
            yield return (a.QtyFieldId, true);
            foreach (var x in a.Dims) yield return (x, false);
            if (a.AltFieldId is { } alt) yield return (alt, true);   // 釋放時靠索引加總次數量（#535）
        }
    }

    /// <summary>停用：另擋排程 orderBy 與變更調和 releaseSet 引用的欄位（s2g4b 審查 B5，排序與釋放列不能靜默落空）。</summary>
    public async Task<ServiceResult?> RejectDeactivateAsync(Field field, CancellationToken ct)
    {
        if (await RejectAsync(field, indexedOnly: false, ct) is { } ledgerLocked) return ledgerLocked;
        foreach (var e in await events.ListAsync(ct))
            if (EventService.EffectReferences.SettingFieldsOf(e).Contains(field.Id))
                return ServiceResult.Conflict(MessageRef.Of(MessageText.EventSettingFieldInUse, e.NameI18n), MessageText.EventSettingFieldInUse);
        return null;
    }

    public async Task<ServiceResult?> RejectConfigAsync(Field field, FieldConfig newConfig, CancellationToken ct)
    {
        var stillIndexed = newConfig.IsFilterable || newConfig.IsSortable || field.Type is FieldType.MultiEnum or FieldType.Reference;
        return stillIndexed ? null : await RejectAsync(field, indexedOnly: true, ct);
    }

    private async Task<ServiceResult?> RejectAsync(Field field, bool indexedOnly, CancellationToken ct)
    {
        foreach (var l in await ledgers.ListAsync(ct))
            if (FieldsOf(l.Definition).Any(x => x.FieldId == field.Id && (x.Indexed || !indexedOnly)))
            {
                var owner = await modules.GetByIdAsync(l.ModuleId, includeChildren: false, ct);
                return ServiceResult.Conflict(MessageRef.Of(MessageText.LedgerFieldInUse, (object?)owner?.NameI18n ?? l.ModuleId), MessageText.LedgerFieldInUse);
            }
        return null;
    }
}
