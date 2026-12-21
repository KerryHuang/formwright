using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.OpsService.RulePause;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.EventService;

// 逐參照記錄的明細同步（s4p2 K-05）：來源上的參照指向的記錄，逐它的明細列，寫進來源自己的明細。
public partial class EffectApplier
{
    /// <summary>
    /// 目標是來源的明細模組。依追溯欄位比對：被參照記錄還有的列更新 set 的欄位、沒有的列刪除（有下游引用的保留）、新列新增；
    /// 追溯空白的列（手加）不動。參照空白時，追溯列全部視為「沒有了」。整批經來源記錄的一次修改寫入（系統身分），不寫事實。
    /// </summary>
    private async Task<ServiceResult?> SyncViaAsync(EffectRun run, EventEffect fx, Module target, CancellationToken ct)
    {
        var parentField = ModuleRelations.DetailFieldOf(target);
        var targetFields = target.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id);
        var viaField = run.SourceModule.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == fx.EachViaFieldId);
        if (parentField is null || ModuleRelations.ParentKeyOf(target) != run.SourceModule.Key || viaField?.Config.RefTarget is not { } viaTarget
            || fx.TraceFieldId is not { } traceId || !targetFields.TryGetValue(traceId, out var trace))
            return ServiceResult.Conflict($"目標模組「{fx.TargetModuleKey}」不是來源的明細模組，或追溯欄位已不存在", RuleErrorCodes.EffectTargetUnavailable);

        var linesModule = await Modules.GetByKeyAsync(fx.EachViaLines ?? "", includeChildren: true, ct);
        var (_, linesParent) = (await Modules.ListDetailModulesAsync(viaTarget.Key, ct)).FirstOrDefault(d => d.Child.Key == fx.EachViaLines);
        if (linesModule is null || linesParent is null)
            return ServiceResult.Conflict($"來源沒有明細模組「{fx.EachViaLines}」", RuleErrorCodes.EffectMissingDetail);

        var rows = ReferenceId(run.Source.GetValueOrDefault(viaField.Key)) is { } viaId
            ? (await Records.ListByRefAsync(linesParent.Id, viaId.ToString(CultureInfo.InvariantCulture), ct)).Where(r => !r.DeleteFlag).OrderBy(r => r.Id).ToList()
            : [];
        var maxEachRows = await Policies.IntAsync(PolicyCatalog.EventMaxEachRows, null, ct);
        if (rows.Count > maxEachRows) return ServiceResult.Conflict(EventMessages.TooManyEachRows(maxEachRows), RuleErrorCodes.EffectTooManyRows);

        var existing = (await Records.ListByRefAsync(parentField.Id, run.SourceRecordId.ToString(CultureInfo.InvariantCulture), ct))
            .Where(r => !r.DeleteFlag).OrderBy(r => r.Id).ToList();
        var traced = new Dictionary<long, Record>();
        foreach (var r in existing)
            if (ReferenceId(RecordValueProcessor.Parse(r.ValuesJson).GetValueOrDefault(trace.Key)) is { } t) traced.TryAdd(t, r);

        var details = new List<DetailRowInput>();
        foreach (var row in rows)
        {
            var (values, error) = await BuildSetsAsync(run, fx.Set ?? [], target, linesModule, RecordValueProcessor.Parse(row.ValuesJson), ct, row.Id);
            if (error is not null) return ServiceResult.Conflict(error);
            values[trace.Key] = JsonSerializer.SerializeToElement(row.Id);
            var keys = values.Keys.ToHashSet();
            details.Add(traced.Remove(row.Id, out var current)
                ? new DetailRowInput(current.Id, values, current.RowVersion, SystemKeys: keys)
                : new DetailRowInput(null, values, null, SystemKeys: keys));
        }
        // 被參照記錄已經沒有的列：有下游（其他模組的一般參照或追溯指向它）就保留，否則刪除（與刪除守衛同一個判斷：被引用的列不刪）
        foreach (var gone in traced.Values)
            if (!await HasDownstreamAsync(target, gone.Id, ct)) details.Add(new DetailRowInput(gone.Id, null, gone.RowVersion, Delete: true));
        if (details.Count == 0) return null;
        var result = await Writer.SyncDetailsAsync(run.SourceRecordId, target.Key, details, ct);
        return result.IsSuccess ? null : result;
    }

    /// <summary>這一列有沒有被其他記錄引用（明細關係以外的參照、追溯；未刪除的記錄）。</summary>
    private async Task<bool> HasDownstreamAsync(Module module, long rowId, CancellationToken ct)
    {
        var key = rowId.ToString(CultureInfo.InvariantCulture);
        foreach (var (_, field) in await Modules.ListIncomingReferenceFieldsAsync(module.Key, ct))
            if (field.Config.Relation != ReferenceRelation.Detail && (await Records.ListByRefAsync(field.Id, key, ct)).Any(r => !r.DeleteFlag))
                return true;
        return false;
    }
}
