using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.TraceService;

/// <summary>
/// 整批重算（s2e 設計 §4.4「目標擁有者關閉時」「來源列的增刪」）：對指定模組的每一列重算全部履約欄位並寫回差異，只寫回、不檢查上下限。
/// 模組不可寫（擁有者關閉中）時略過，由重開時的整批重算處理。依賴失效的目標模組不寫回、其他模組照常，回第一個失效原因（重開時整個回 409 回滾；刪除積木包回警告、調和寫 log）。
/// </summary>
public sealed class TraceTotalRecompute(
    ITraceTotalRepository repo, IModuleRepository modules, IRecordRepository records, TraceTotalCalculator calculator,
    TraceTotalStage stage, IUnitOfWork uow)
{
    public async Task<MessageRef?> RecomputeModulesAsync(IEnumerable<long> moduleIds, CancellationToken ct)
    {
        await uow.CommitAsync(ct);
        var all = await repo.ListSourcesAsync(ct);
        MessageRef? firstBroken = null;
        foreach (var moduleId in moduleIds.Distinct().Order())
        {
            if (await modules.GetByIdAsync(moduleId, includeChildren: true, ct) is not { } module || !module.IsWritable()) continue;
            var fields = TraceTotalSnapshot.TraceFields(module);
            if (fields.Count == 0) continue;
            var sources = new List<TraceSource>();
            MessageRef? broken = null;
            foreach (var row in all.Where(s => s.TargetModuleId == moduleId))
            {
                var (source, reason) = await calculator.ResolveAsync(row, ct);
                if (source is null) { broken ??= reason; continue; }
                sources.Add(source);
            }
            // 依賴失效的目標模組整個不寫回（只用部分來源會寫出錯的值），其他模組照常重算；回第一個失效原因給呼叫端（審查建議 2）
            if (broken is not null) { firstBroken ??= broken; continue; }
            var live = (await records.ListAllByModuleAsync(moduleId, ct)).Where(r => !r.DeleteFlag).ToList();
            if (live.Count == 0) continue;
            var ids = live.Select(r => r.Id).ToList();
            var baselines = (await repo.ListBaselinesAsync(ids, fields.Select(f => f.Id).ToList(), ct))
                .ToDictionary(b => (b.RecordId, b.FieldId), b => b.Qty);
            var sums = new Dictionary<long, Dictionary<long, decimal>>();
            foreach (var s in sources) sums[s.Row.Id] = (await calculator.SumsAsync(s, ids, null, ct)).After;
            foreach (var record in live)
            {
                var rows = fields.Select(f =>
                {
                    var mine = sources.Where(s => s.Row.TargetFieldId == f.Id).ToDictionary(s => s.Row.Id, s => sums[s.Row.Id][record.Id]);
                    var b = baselines.GetValueOrDefault((record.Id, f.Id));
                    return new TraceTotalRow(record.Id, module, f, b, b, mine, mine, false);
                }).ToList();
                await stage.WriteBackAsync(record, module, rows, RecordValueProcessor.Parse(record.ValuesJson), ct);
            }
        }
        await uow.CommitAsync(ct);
        return firstBroken;
    }

    /// <summary>某些來源列所屬的目標模組（來源列增刪後要重算的範圍）。</summary>
    public static IEnumerable<long> TargetsOf(IEnumerable<TraceTotalSource> sources) => sources.Select(s => s.TargetModuleId).Distinct();
}
