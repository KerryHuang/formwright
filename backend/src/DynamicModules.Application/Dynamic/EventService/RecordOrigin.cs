using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.EventService;

/// <summary>
/// 記錄來源（s2g1 C-13）：由事件事實推得，不另存欄位。讀者看不到來源記錄時只回 Readable = false，不透露來源在哪個模組。
/// 沖銷記錄的事實列鍵是原記錄，來源改用原記錄的建立事實。
/// </summary>
public class RecordOrigin(
    IEventFactRepository facts, ILedgerRepository ledgers, IRecordRepository records, IModuleRepository modules,
    IDynamicAccessGuard guard, Common.RequestLocale locale, IPlanRepository plans)
{
    public async Task<RecordOriginResponse?> OfAsync(long recordId, CancellationToken ct)
    {
        var reversal = await ledgers.FindReversalByAsync(recordId, ct);
        if (await facts.FirstByTargetAsync(reversal?.OriginalRecordId ?? recordId, ct) is not { } fact) return await PlanAsync(recordId, ct);
        if (await RecordReadGate.ReadAsync(fact.SourceRecordId, records, modules, guard, ct) is not { } source)
            return new RecordOriginResponse(false, null, null, null, null, null, null, null);

        var (record, module, perms) = source;
        var (lineModuleKey, lineId, lineSeq) = await LineAsync(module, record.Id, fact.ItemKey, ct);
        return new RecordOriginResponse(true, module.Key, module.NameI18n.Resolve(locale.Current), record.Id,
            module.TitleVisibleTo(perms) ? record.Title : null, lineModuleKey, lineId, lineSeq);
    }

    /// <summary>計畫產生的單據沒有事件事實，來源是那次執行的紀錄（s4p 設計 §8.3、D-64）。</summary>
    private async Task<RecordOriginResponse?> PlanAsync(long recordId, CancellationToken ct)
    {
        if (await plans.FindByOutputAsync(recordId, ct) is not { } output) return null;
        return await RecordReadGate.ReadAsync(output.RunRecordId, records, modules, guard, ct) is (var record, var module, var perms)
            ? new RecordOriginResponse(true, module.Key, module.NameI18n.Resolve(locale.Current), record.Id, module.TitleVisibleTo(perms) ? record.Title : null, null, null, null)
            : new RecordOriginResponse(false, null, null, null, null, null, null, null);
    }

    /// <summary>事實的列鍵指到來源的某一列明細時，回明細模組、列 Id 與它依 Id 排序的項次（1 起）。</summary>
    private async Task<(string? ModuleKey, long? LineId, int? Seq)> LineAsync(Module source, long sourceId, long itemKey, CancellationToken ct)
    {
        if (itemKey == 0) return default;
        if (await records.GetAsync(itemKey, ct) is not { DeleteFlag: false } line
            || await modules.GetByIdAsync(line.ModuleId, includeChildren: true, ct) is not { } lineModule) return default;
        var detail = lineModule.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Status == FieldStatus.Active
            && f.Config.Relation == ReferenceRelation.Detail && f.Config.RefTarget?.Key == source.Key);
        if (detail is null) return default;
        var rows = (await records.ListByRefAsync(detail.Id, sourceId.ToString(System.Globalization.CultureInfo.InvariantCulture), ct))
            .Select(r => r.Id).Order().ToList();
        var index = rows.IndexOf(itemKey);
        return index < 0 ? default : (lineModule.Key, itemKey, index + 1);
    }
}
