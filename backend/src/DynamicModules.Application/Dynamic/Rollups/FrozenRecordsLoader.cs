using DynamicModules.Application.Dynamic.ApprovalService;
using DynamicModules.Domain.Approvals;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.Rollups;

/// <summary>
/// 載入整批重算要固定的記錄（<see cref="FrozenRecords"/>）：本模組的事實與進行中實例、鎖定規則；明細模組再加上表頭的事實、
/// 進行中、唯讀與鎖定狀態（只讀 rows 裡出現的表頭，不讀整個表頭模組）。期間鎖定（s3b 設計 §4.9）：落在鎖定期間的記錄、
/// 表頭在鎖定期間的明細列也固定。rows 由呼叫端傳入，避免多讀一次。
/// </summary>
public sealed class FrozenRecordsLoader(
    IEventFactRepository facts, IApprovalInstanceRepository instances, IRecordRepository records, IModuleRepository modules,
    ApprovalLockService locks, PeriodLockService.PeriodLockIndex periodLocks)
{
    public async Task<FrozenRecords> LoadAsync(Module module, IReadOnlyCollection<Record> rows, CancellationToken ct)
    {
        // 變更中的記錄不列入事實凍結（s2f §4.3：公式、內容照常可變）
        var withFacts = await facts.ListSourceIdsInModuleAsync(module.Id, ct);
        if (withFacts.Count > 0 && module.Workflow is { } ownWf)
            withFacts.ExceptWith(rows.Where(r => AmendService.AmendGate.IsAmending(ownWf, RecordService.RecordValueProcessor.Parse(r.ValuesJson))).Select(r => r.Id));
        var frozenHeaders = new HashSet<long>();
        var factHeaders = new HashSet<long>();
        var moduleIds = new List<long> { module.Id };

        Module? header = null;
        if (ModuleRelations.ParentKeyOf(module) is { } headerKey)
        {
            factHeaders.UnionWith(await facts.ListSourceIdsInModuleKeyAsync(headerKey, ct));
            header = await modules.GetByKeyAsync(headerKey, includeChildren: true, ct);
            if (header is not null) moduleIds.Add(header.Id);
        }

        var pending = (await instances.ListPendingByModulesAsync(moduleIds, ct)).Select(p => p.RecordId).ToHashSet();
        if (header is not null && ModuleRelations.DetailFieldOf(module) is { } headerField)
        {
            frozenHeaders.UnionWith(pending);
            var headerIds = rows
                .Select(r => RecordService.RecordValueProcessor.Parse(r.ValuesJson))
                .Select(v => v.TryGetValue(headerField.Key, out var raw) && raw is { ValueKind: System.Text.Json.JsonValueKind.Number } n
                    && n.TryGetInt64(out var id) ? id : (long?)null)
                .OfType<long>().ToHashSet();
            if (headerIds.Count > 0 && header.Workflow is { } wf)
            {
                var headerLock = await locks.ForModuleAsync(header, null, ct);
                foreach (var h in await records.ListByIdsAsync(header.Id, headerIds, ct))
                {
                    var hv = RecordService.RecordValueProcessor.Parse(h.ValuesJson);
                    if (wf.IsLocked(hv) || headerLock.IsLockedState(wf.StateOf(hv))) frozenHeaders.Add(h.Id);
                    if (AmendService.AmendGate.IsAmending(wf, hv)) factHeaders.Remove(h.Id);
                }
            }
            if (headerIds.Count > 0 && await periodLocks.IsCoveredAsync(header, ct))
                foreach (var h in await records.ListByIdsAsync(header.Id, headerIds, ct))
                    if (await periodLocks.RecordHitAsync(header, RecordService.RecordValueProcessor.Parse(h.ValuesJson), ct) is not null)
                        frozenHeaders.Add(h.Id);
        }
        frozenHeaders.UnionWith(factHeaders);
        if (!ModuleRelations.IsDetail(module) && (await periodLocks.MembershipsAsync(module.Id, ct)).Count > 0)
            foreach (var r in rows.Where(r => !r.DeleteFlag))
                if (await periodLocks.HitAsync(module, RecordService.RecordValueProcessor.Parse(r.ValuesJson), ct) is not null)
                    withFacts.Add(r.Id);   // 和事實同樣整筆固定
        return new FrozenRecords(module, withFacts, frozenHeaders, pending, await locks.ForModuleAsync(module, null, ct));
    }
}
