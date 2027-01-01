using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.EventService;

/// <summary>
/// 記錄來源（s2g1 C-13）：由事件事實推得，不另存欄位。讀者看不到來源記錄時只回 Readable = false，不透露來源在哪個模組。
/// 沖銷記錄的事實列鍵是原記錄，來源改用原記錄的建立事實。
/// </summary>
public class RecordOrigin(
    IEventFactRepository facts, ILedgerRepository ledgers, IRecordGate gate, Common.RequestLocale locale, IPlanRepository plans)
{
    public async Task<RecordOriginResponse?> OfAsync(long recordId, CancellationToken ct)
    {
        var reversal = await ledgers.FindReversalByAsync(recordId, ct);
        if (await facts.FirstByTargetAsync(reversal?.OriginalRecordId ?? recordId, ct) is not { } fact) return await PlanAsync(recordId, ct);
        if (await gate.FindAsync(fact.SourceRecordId, ct) is not { } source) return Hidden;
        // 事實的列鍵指到來源的某一列明細時，回明細模組、列 Id 與它依 Id 排序的項次（1 起）
        var line = fact.ItemKey == 0 ? null : await gate.LineOfAsync(source, fact.ItemKey, ct);
        return Of(source) with { LineModuleKey = line?.Module.Key, LineId = line is null ? null : fact.ItemKey, LineSeq = line?.Seq };
    }

    /// <summary>計畫產生的單據沒有事件事實，來源是那次執行的紀錄（s4p 設計 §8.3、D-64）。</summary>
    private async Task<RecordOriginResponse?> PlanAsync(long recordId, CancellationToken ct)
    {
        if (await plans.FindByOutputAsync(recordId, ct) is not { } output) return null;
        return await gate.FindAsync(output.RunRecordId, ct) is { } run ? Of(run) : Hidden;
    }

    private static readonly RecordOriginResponse Hidden = new(false, null, null, null, null, null, null, null);

    private RecordOriginResponse Of(VisibleRecord source) =>
        new(true, source.View.Module.Key, source.View.Module.NameI18n.Resolve(locale.Current), source.Id, source.Title, null, null, null);
}
