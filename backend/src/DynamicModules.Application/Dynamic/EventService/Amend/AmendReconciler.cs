using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Behaviors;
using DynamicModules.Application.Dynamic.AmendService;
using DynamicModules.Application.Dynamic.OpsService.RulePause;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Amendments;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.EventService.Amend;

/// <summary>
/// 變更再確認時依差異調和事件已建出的目標（s2f 設計 §6.3）：只看變更前快照裡有、這次差異裡被修改的來源列；
/// 判斷交給 <see cref="AmendDecision"/>，自動調整與歸零取消以系統身分寫入（歷程來由 amend、記變更紀錄 Id），其餘彙整成一則通知。
/// 任何求值或寫入失敗原樣回傳，整個再確認回滾（fail closed，不做部分更新）。
/// </summary>
public sealed class AmendReconciler(
    IEventFactRepository facts, IRecordRepository records, IModuleRepository modules, EffectApplier applier, EffectWriter writer,
    HistoryCause cause, AmendmentHistoryScope amendHistory, IOperationContext operation, IWriteJournal journal,
    TraceService.TraceGuardStage traceGuard, AmendNotifier notifier, AmendmentScope scope, IUnitOfWork uow)
{
    /// <summary>
    /// 調和前（補建之前）已有事實的來源列（ItemKey）。EventStage 在套用效果前先取，調和只處理這些列：
    /// 這次補建的列不混進既有目標的調和（例：外購列改自製並改量，不會把剛補建的拿去比舊快照而誤通知）。
    /// </summary>
    public async Task<IReadOnlySet<long>> ExistingItemsAsync(EffectRun run, CancellationToken ct)
    {
        if (run.Event.Definition.Effects.SingleOrDefault(e => e.Kind == "create" && !string.IsNullOrEmpty(e.Each)) is not { } fx) return new HashSet<long>();
        return (await facts.ListByEffectAsync(run.Event.Key, fx.Code, run.SourceRecordId, ct)).Select(f => f.ItemKey).ToHashSet();
    }

    public async Task<ServiceResult?> ReconcileAsync(EffectRun run, ClosedAmendment amendment, IReadOnlySet<long> existingItems, CancellationToken ct)
    {
        if (run.Event.Definition.Amend is not { } amend) return null;
        // 宣告驗證保證只有一個逐列新增（create＋each）效果
        if (run.Event.Definition.Effects.SingleOrDefault(e => e.Kind == "create" && !string.IsNullOrEmpty(e.Each)) is not { } fx) return null;
        var modified = amendment.Diff.Details.GetValueOrDefault(fx.Each!)?.Modified ?? [];
        var beforeRows = amendment.Before.Details.GetValueOrDefault(fx.Each!) ?? [];
        if (modified.Count == 0) return null;

        var target = await modules.GetByKeyAsync(fx.TargetModuleKey!, includeChildren: true, ct);
        if (target is null || !target.IsWritable())
            return ServiceResult.Conflict($"目標模組「{fx.TargetModuleKey}」未啟用或已關閉", RuleErrorCodes.EffectTargetUnavailable);
        var (child, _) = (await modules.ListDetailModulesAsync(run.SourceModule.Key, ct)).FirstOrDefault(d => d.Child.Key == fx.Each);
        if (child is null) return ServiceResult.Conflict($"來源沒有明細模組「{fx.Each}」", RuleErrorCodes.EffectMissingDetail);
        var lineModule = (await modules.GetByIdAsync(child.Id, includeChildren: true, ct))!;

        var targetFields = target.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id);
        var setFields = amend.SetFieldIds.Where(targetFields.ContainsKey).Select(id => targetFields[id]).ToList();
        var beforeRun = run with { Source = amendment.Before.Header };
        var notices = new List<AmendNotice>();
        var sets = (fx.Set ?? []).ToDictionary(s => s.To);
        var mark = journal.Entries.Count;

        applier.ForgetViaReads();   // 前面的自動動作可能改了參照目標（#587）
        foreach (var fact in (await facts.ListByEffectAsync(run.Event.Key, fx.Code, run.SourceRecordId, ct)).OrderBy(f => f.ItemKey))
        {
            // 只調和變更前就有的列、且補建前就有事實的；這次補建或快照後才加的列不動
            if (!existingItems.Contains(fact.ItemKey)) continue;
            if (beforeRows.FirstOrDefault(r => r.Id == fact.ItemKey) is not { } beforeRow) continue;
            if (modified.FirstOrDefault(m => m.RowId == fact.ItemKey) is not { } change) continue;
            if (await records.GetAsync(fact.ItemKey, ct) is not { DeleteFlag: false } line) continue;
            var lineAfter = RecordValueProcessor.Parse(line.ValuesJson);
            var qtyAfter = amend.CancelWhenZero is { } cz ? Number(lineAfter.GetValueOrDefault($"f_{cz.FieldId}")) : null;

            var targetRecord = await records.GetAsync(fact.TargetRecordId, ct);
            var targetValues = targetRecord is null ? null : RecordValueProcessor.Parse(targetRecord.ValuesJson);
            var gone = targetRecord is null || targetRecord.DeleteFlag || target.Workflow?.IsCancelled(targetValues!) == true;
            if (gone)
            {
                if (AmendDecision.Decide(true, true, qtyAfter, amend.CancelWhenZero is not null, false, false) == AmendAction.NotifyReopen)
                    notices.Add(new AmendNotice(fact.TargetRecordId, new AmendNoticeReopen(change.Seq, AmendInputs.OfLine(amend.CancelWhenZero!.FieldId)),
                        targetValues is null ? null : StateLabel(target, target.Workflow?.StateOf(targetValues) ?? target.Workflow?.InitialOptionId), []));
                continue;
            }

            var (oldValues, oldError) = await applier.BuildSetValuesAsync(beforeRun, fx, target, lineModule, beforeRow.Values, fact.ItemKey, ct);
            if (oldError is not null) return oldError;
            var (newValues, newError) = await applier.BuildSetValuesAsync(run, fx, target, lineModule, lineAfter, fact.ItemKey, ct);
            if (newError is not null) return newError;

            var state = target.Workflow is { } wf ? wf.StateOf(targetValues!) ?? wf.InitialOptionId : (long?)null;
            var inUpdateWhen = state is { } s && amend.UpdateWhenStates.Contains(s);
            var untouched = setFields.All(f => Same(f, targetValues!.GetValueOrDefault(f.Key), oldValues.GetValueOrDefault(f.Key)));
            switch (AmendDecision.Decide(true, false, qtyAfter, amend.CancelWhenZero is not null, inUpdateWhen, untouched))
            {
                case AmendAction.Update:
                    var values = setFields.Where(f => !Same(f, targetValues!.GetValueOrDefault(f.Key), newValues.GetValueOrDefault(f.Key)))
                        .ToDictionary(f => f.Key, f => newValues.GetValueOrDefault(f.Key));
                    if (values.Count > 0 && await WriteAsync(run, amendment, fact.TargetRecordId, values, ct) is { } updateFailed) return updateFailed;
                    break;
                case AmendAction.Cancel:
                    var cancel = new Dictionary<string, JsonElement?>
                    {
                        [target.Workflow!.StatusFieldKey] = JsonSerializer.SerializeToElement($"opt_{amend.CancelWhenZero!.ToState}"),
                    };
                    if (await WriteAsync(run, amendment, fact.TargetRecordId, cancel, ct) is { } cancelFailed) return cancelFailed;
                    break;
                case AmendAction.NotifyChange:
                    var changes = setFields.Where(f => !Same(f, oldValues.GetValueOrDefault(f.Key), newValues.GetValueOrDefault(f.Key)))
                        .Select(f => new AmendNoticeChange(f, Text(oldValues.GetValueOrDefault(f.Key)), Text(newValues.GetValueOrDefault(f.Key)),
                            AmendInputs.Of(sets[f.Id], run.SourceModule, lineModule, [(beforeRun.Source, beforeRow.Values), (run.Source, lineAfter)])))
                        .ToList();
                    if (changes.Count == 0) break;   // 這次的修改不影響目標的欄位，沒有要人工確認的
                    notices.Add(new AmendNotice(fact.TargetRecordId, null, StateLabel(target, state), changes));
                    break;
            }
        }

        // 調和寫入的目標補跑追溯守衛（Order 7 只看使用者的寫入）
        if (journal.Entries.Count > mark && await traceGuard.CheckAsync(JournalView.Merge(journal.Entries.Skip(mark)), ct) is { } guarded) return guarded;

        if (notices.Count > 0 && amend.NotifyGroupIds is { } groups)
        {
            if (!await notifier.NotifyAsync(run.SourceModule, run.SourceRecordId, amendment.Row.Seq, lineModule, target, notices, groups, amendment.Row.Id, ct))
                scope.MarkNotifyGroupsEmpty(run.SourceRecordId);
            await uow.CommitAsync(ct);
        }
        return null;
    }

    private async Task<ServiceResult?> WriteAsync(EffectRun run, ClosedAmendment amendment, long targetId, Dictionary<string, JsonElement?> values, CancellationToken ct)
    {
        using var _ = cause.Enter(new HistoryCauseInfo(HistoryCauses.Amend, operation.OperationId, run.SourceRecordId));
        using var __ = amendHistory.Enter(amendment.Row.Id);
        var result = await writer.UpdateAsync(targetId, values, ct);
        return result.IsSuccess ? null : result;
    }

    private static Domain.ValueObjects.I18nText? StateLabel(Module target, long? state) =>
        state is { } id && target.Workflow is { } wf
            ? target.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == wf.StatusFieldId)?.Options.FirstOrDefault(o => o.Id == id)?.LabelI18n
            : null;

    private static decimal? Number(JsonElement? v) =>
        v is { ValueKind: JsonValueKind.Number } n ? n.GetDecimal()
        : v is { ValueKind: JsonValueKind.String } s && decimal.TryParse(s.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d
        : null;

    /// <summary>兩個值相同：數值欄位以 decimal 比（不看小數位數），字串與陣列比內容（"001" 與 "1" 不同），其餘比原文；沒有值與 null 相同。</summary>
    private static bool Same(Field field, JsonElement? a, JsonElement? b)
    {
        var x = a is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } ? a : null;
        var y = b is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } ? b : null;
        if (x is null || y is null) return x is null && y is null;
        if (TraceService.TraceTotalCalculator.IsNumeric(field) && Number(x) is { } dx && Number(y) is { } dy) return dx == dy;
        if (x.Value.ValueKind == JsonValueKind.String && y.Value.ValueKind == JsonValueKind.String) return x.Value.GetString() == y.Value.GetString();
        if (x.Value.ValueKind == JsonValueKind.Array && y.Value.ValueKind == JsonValueKind.Array) return Domain.FieldTypes.JsonContent.SameArray(x.Value, y.Value);
        return x.Value.GetRawText() == y.Value.GetRawText();
    }

    private static string Text(JsonElement? v) => v switch
    {
        null or { ValueKind: JsonValueKind.Null } => "—",
        { ValueKind: JsonValueKind.Number } n => n.GetDecimal().ToString("0.############", CultureInfo.InvariantCulture),
        { ValueKind: JsonValueKind.String } s => s.GetString() ?? "",
        { } other => other.GetRawText(),
    };
}
