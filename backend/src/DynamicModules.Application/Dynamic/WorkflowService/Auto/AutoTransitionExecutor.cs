using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.ConversionService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using Microsoft.Extensions.DependencyInjection;

namespace DynamicModules.Application.Dynamic.WorkflowService.Auto;

/// <summary>
/// 自動轉移失敗（s2e 設計 §4.9「管線外的失敗傳遞」，複審 R2）：狀態寫入失敗、表頭簽核中、管線外寫入後的檢查違規。
/// 調和的 savepoint 與重開、升級、刪除積木包的外層都不攔它；最外層交易回滾並回 <see cref="Result"/>（409）。
/// </summary>
public sealed class AutoTransitionFailedException(ServiceResult result) : Exception(result.Message ?? "auto transition failed")
{
    public ServiceResult Result { get; } = result;
}

/// <summary>取明細列某個履約欄位的交易後值；null 表示判斷不到（不動狀態）。</summary>
public delegate Task<Dictionary<long, decimal>?> AutoLineValues(Field field, IReadOnlyList<Record> lines, CancellationToken ct);

/// <summary>一筆實際寫入的自動轉移。</summary>
public sealed record AutoTransitionWrite(long RecordId, long ModuleId, long From, long To);

/// <summary>
/// 共用的自動轉移執行器（s2e 設計 §4.9「寫入」，複審 R2）：<see cref="AutoTransitionStage"/> 與管線外的整批重算都呼叫這裡，不各寫一份。
/// 評估一張表頭的自動轉移條件，狀態要改時以系統身分只寫狀態欄位；寫入前設定單筆授權（記錄＋方向）與歷程來由，離開即還原。
/// 不跑檢查（管線內由 Order 11 的檢查、管線外由協調者在整批寫完後檢查）；但資料完整性守衛（被引用鎖、結構，Order 9）看不到這筆寫入，
/// 寫完後在這裡以同一份判斷檢查，管線內外共用（s4p2 修正第一輪）。失敗丟 <see cref="AutoTransitionFailedException"/>。
/// </summary>
public sealed class AutoTransitionExecutor(
    IModuleRepository modules, IRecordRepository records, ISystemIdentity system, AutoTransitionGrant grant, HistoryCause cause,
    IApprovalInstanceRepository instances, IRecordGate gate, IServiceProvider services, IWriteJournal journal,
    PeriodLockService.PeriodLockWriteContext periodLocks)
{
    /// <summary>從保存值取值（管線外：整批重算剛寫回，保存值就是重算結果）。</summary>
    public static AutoLineValues Saved => (field, lines, _) => Task.FromResult<Dictionary<long, decimal>?>(
        lines.ToDictionary(l => l.Id, l => ConversionLedger.NumberOf(RecordValueProcessor.Parse(l.ValuesJson), field.Key) ?? 0));

    /// <summary>評估一張表頭並在需要時寫入；回實際的寫入（沒有變更回 null）。</summary>
    public async Task<AutoTransitionWrite?> ApplyAsync(Module module, long headerId, AutoLineValues lineValues, HistoryCauseInfo info, CancellationToken ct)
    {
        if (module.Workflow is not { } wf || !wf.AutoTransitions.Any() || !module.IsWritable()) return null;
        var record = await records.GetAsync(headerId, ct);
        if (record is null || record.DeleteFlag || record.ModuleId != module.Id) return null;
        var state = wf.StateOf(RecordValueProcessor.Parse(record.ValuesJson)) ?? wf.InitialOptionId;
        var transition = wf.AutoTransitions.FirstOrDefault(t => t.From == state || t.To == state);
        if (transition?.Auto is not { } rule) return null;
        if (await (rule.OnHeader ? HeaderHoldsAsync(rule, module, record, lineValues, ct) : HoldsAsync(rule, headerId, lineValues, ct)) is not { } holds) return null;
        long? target = state == transition.From && holds ? transition.To : state == transition.To && !holds ? transition.From : null;
        if (target is not { } to) return null;   // 狀態已相符：不寫、不記歷程（冪等）

        // 簽核中的表頭：簽核後盾在 Order 9 看不到這筆寫入，由這裡自己擋（fail closed）
        if (await instances.GetPendingByRecordAsync(headerId, ct) is not null)
            throw new AutoTransitionFailedException(await PendingAsync(module, record, ct));

        var handler = services.GetRequiredService<MediatR.IRequestHandler<UpdateRecordRequest, ServiceResult>>();
        var status = wf.StatusFieldKey;
        ServiceResult result;
        var before = journal.Checkpoint;
        using (grant.Enter(headerId, state, to))
        using (cause.Enter(info))
        using (system.Enter(null))
            result = await handler.Handle(new UpdateRecordRequest(headerId,
                new Dictionary<string, JsonElement?> { [status] = JsonSerializer.SerializeToElement($"opt_{to}") },
                record.RowVersion, null, new HashSet<string> { status }), ct);
        // 期間鎖定的豁免（s3b 設計 §4.4 放行第 2 點）：只放行這次寫入、這筆記錄的狀態欄位
        periodLocks.AutoTransition(headerId, status, before, journal.Checkpoint);
        if (!result.IsSuccess)
            throw new AutoTransitionFailedException(result.IsConflict ? result : ServiceResult.Conflict(MessageRef.Literal(
                result.Message ?? string.Join("；", result.Errors.Values.SelectMany(v => v)))));
        var written = JournalView.Merge(journal.Entries.Where(e => e.Seq > before));
        if (await services.GetRequiredService<References.ReferenceLockStage>().EvaluateAsync(written, ct) is { } locked)
            throw new AutoTransitionFailedException(locked);
        if (await services.GetRequiredService<StructureService.StructureStage>().EvaluateAsync(written, ct) is { } structure)
            throw new AutoTransitionFailedException(structure);
        return new AutoTransitionWrite(headerId, module.Id, state, to);
    }

    /// <summary>
    /// 表頭條件（s3c 設計 §10.5 K-05）：本記錄的 FieldId 以 Op 比 CompareFieldId 或 CompareValue；履約欄位取交易後快照，其他欄位取保存值；
    /// 沒有值當 0（同明細條件）。欄位已不在回 null（不動狀態）。
    /// </summary>
    private static async Task<bool?> HeaderHoldsAsync(AutoTransitionRule rule, Module module, Record record, AutoLineValues lineValues, CancellationToken ct)
    {
        var fields = module.Blocks.SelectMany(b => b.Fields).ToList();
        if (fields.FirstOrDefault(f => f.Id == rule.FieldId) is not { } field) return null;
        var compare = rule.CompareFieldId is { } cid ? fields.FirstOrDefault(f => f.Id == cid) : null;
        if (rule.CompareFieldId is not null && compare is null) return null;
        var values = RecordValueProcessor.Parse(record.ValuesJson);
        decimal value;
        if (field.Config.TraceTotal is not null)
        {
            if (await lineValues(field, [record], ct) is not { } got) return null;
            value = got.GetValueOrDefault(record.Id);
        }
        else value = ConversionLedger.NumberOf(values, field.Key) ?? 0;
        var limit = compare is null ? rule.CompareValue ?? 0 : ConversionLedger.NumberOf(values, compare.Key) ?? 0;
        return rule.Holds(value, limit);
    }

    /// <summary>條件成不成立；判斷不到回 null。沒有未刪除的明細列時不成立（空表頭不會被推進）。</summary>
    private async Task<bool?> HoldsAsync(AutoTransitionRule rule, long headerId, AutoLineValues lineValues, CancellationToken ct)
    {
        if (rule.LinesModuleId is not { } linesId || await modules.GetByIdAsync(linesId, includeChildren: true, ct) is not { } lineModule
            || ModuleRelations.DetailFieldOf(lineModule) is not { } parent) return null;
        var fields = lineModule.Blocks.SelectMany(b => b.Fields).ToList();
        if (fields.FirstOrDefault(f => f.Id == rule.FieldId) is not { } field) return null;
        var compare = rule.CompareFieldId is { } cid ? fields.FirstOrDefault(f => f.Id == cid) : null;
        if (rule.CompareFieldId is not null && compare is null) return null;
        var lines = (await records.ListByRefAsync(parent.Id, headerId.ToString(), ct))
            .Where(r => r.ModuleId == lineModule.Id && !r.DeleteFlag).OrderBy(r => r.Id).ToList();
        if (lines.Count == 0) return false;
        if (await lineValues(field, lines, ct) is not { } got) return null;
        var rows = lines.Select(l => (got.GetValueOrDefault(l.Id),
            compare is null ? rule.CompareValue ?? 0 : ConversionLedger.NumberOf(RecordValueProcessor.Parse(l.ValuesJson), compare.Key) ?? 0)).ToList();
        return rule.HoldsFor(rows);
    }

    /// <summary>
    /// 上游正在簽核：操作者看得到它的狀態時寫原因（標題看不到時用「上游單據」），否則是通用的 409（vg1 設計 §7.6）。
    /// </summary>
    private async Task<ServiceResult> PendingAsync(Module module, Record header, CancellationToken ct) =>
        await gate.SeeForMessageAsync(module, header, ct) is { StatusVisible: true } seen
            ? ServiceResult.Conflict(MessageRef.Of(MessageText.AutoTransitionApprovalPending,
                seen.Title is { } title ? title : MessageRef.Of(MessageText.AutoTransitionRecordHidden)), MessageText.AutoTransitionApprovalPending)
            : HiddenReason.Conflict();
}
