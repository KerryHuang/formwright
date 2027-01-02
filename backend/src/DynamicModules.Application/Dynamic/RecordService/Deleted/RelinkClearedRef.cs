using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.ApprovalService;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Application.Dynamic.LedgerService;
using DynamicModules.Application.Dynamic.PeriodLockService;
using DynamicModules.Application.Dynamic.PlanService;
using DynamicModules.Application.Dynamic.Rollups;
using DynamicModules.Application.Dynamic.WorkflowService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using MediatR;

namespace DynamicModules.Application.Dynamic.RecordService.Deleted;

/// <summary>
/// 接回一筆刪除時清空的參照（階段 5 設計 §8.3、D-28）：自己一個交易，擋住就只回滾這一筆。不直接對外開放。
/// 和刪除時清空它對稱：不要求那筆記錄的修改權限，但狀態的可修改群組以按下還原的人判斷，其他守衛都查；寫入後的後盾照跑。
/// </summary>
public sealed record RelinkClearedRefRequest(long RestoredRecordId, ClearedRef Ref) : IRecordWriteRequest, IRequest<ServiceResult>;

public sealed class RelinkClearedRefHandler(
    IModuleRepository modules, IRecordRepository records, StateEditGate stateEdit, LedgerGate ledgerGate, ApprovalGate approvalGate, EventFactLock factLock,
    FieldLocks locks, PeriodLockGuard periodLock, RecordHistoryWriter history, HistoryCause cause, RollupRecalc rollups, IWriteJournal journal,
    FieldTypeRegistry registry, ICurrentUser user, IBusinessTime time) : IRequestHandler<RelinkClearedRefRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(RelinkClearedRefRequest request, CancellationToken ct)
    {
        var (recordId, fieldId, value) = request.Ref;
        var gone = ServiceResult.Conflict(MessageRef.Of(MessageText.RelinkGone));
        if (await records.GetAsync(recordId, ct) is not { DeleteFlag: false } record
            || await modules.GetByIdAsync(record.ModuleId, includeChildren: true, ct) is not { } module
            || module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == fieldId) is not { Type: FieldType.Reference, Status: FieldStatus.Active } field
            || GetDeletedBatchHandler.IdOf(value) is not { } targetId || await records.GetAsync(targetId, ct) is not { DeleteFlag: false } target
            || field.Config.RefTarget is not { Kind: ReferenceTarget.ModuleKind } to
            || (await modules.GetByIdAsync(target.ModuleId, includeChildren: false, ct))?.Key != to.Key
            || await HeaderAsync(record, module, ct) is not var (header, headerModule))
            return gone;
        if (!module.IsWritable() || !headerModule.IsWritable()) return ServiceResult.Conflict(ModuleGate.Closed);
        var before = RecordValueProcessor.Parse(record.ValuesJson);
        if (before.GetValueOrDefault(field.Key) is { ValueKind: not JsonValueKind.Null }) return ServiceResult.Conflict(MessageRef.Of(MessageText.RelinkOccupied));

        var input = new Dictionary<string, JsonElement?> { [field.Key] = value };
        var headerValues = RecordValueProcessor.Parse(header.ValuesJson);
        var ofDetail = header.Id != record.Id;
        if (await stateEdit.RejectAsync(headerModule, header, ct) is { } groupLocked) return groupLocked;
        if (await ledgerGate.RejectWriteAsync(module, ct) is { } ledgerLocked) return ledgerLocked;
        if (PlanRunGuard.IsRunLog(headerModule)) return PlanMessages.Immutable();
        if (await approvalGate.RejectAsync(headerModule, header, headerValues, ofDetail ? null : input, false, ct, ofDetail) is { } approvalBlocked) return approvalBlocked;
        if (await factLock.IsFrozenAsync(header.Id, ct)) return ServiceResult.Conflict(EventFactLock.EditMessage);
        if (headerModule.Workflow is { } wf && wf.IsLocked(headerValues)) return ServiceResult.Conflict(MessageRef.Of(MessageText.RecordReadOnly));
        if ((await locks.FrozenAsync(module, ct)).TryGetValue(field.Id, out var owner)) return ServiceResult.Conflict(FrozenFieldException.MessageOf(field, owner));
        if (await periodLock.RejectLockedAsync(module, record.Id, before, input, ct) is { } periodLocked) return periodLocked;

        var values = new Dictionary<string, JsonElement?>(before) { [field.Key] = value };
        record.ValuesJson = RecordValueProcessor.Serialize(values);
        record.RowVersion = Guid.NewGuid().ToString();
        record.StampModified(user.UserId, time.Now);
        using (cause.Enter(new HistoryCauseInfo(HistoryCauses.RestoreRelink, null, request.RestoredRecordId)))
            history.Updated(record, module, before, values);
        journal.SuppressEvents(record.Id);
        await records.ReplaceIndexAsync(record, RecordIndexer.Build(module, values, registry), ct);
        await rollups.AfterWriteAsync(module, [(before, values)], new HashSet<long>(), ct);
        return ServiceResult.Success();
    }

    /// <summary>最上層表頭（不是明細就是自己）；解析不出、已刪除或繞回自己回 null。</summary>
    private async Task<(Record Header, Module Module)?> HeaderAsync(Record record, Module module, CancellationToken ct)
    {
        var visited = new HashSet<long> { record.Id };
        while (ModuleRelations.DetailFieldOf(module) is { } parentField)
        {
            if (GetDeletedBatchHandler.IdOf(RecordValueProcessor.Parse(record.ValuesJson).GetValueOrDefault(parentField.Key)) is not { } parentId
                || !visited.Add(parentId) || await records.GetAsync(parentId, ct) is not { DeleteFlag: false } parent
                || await modules.GetByIdAsync(parent.ModuleId, includeChildren: true, ct) is not { } parentModule) return null;
            (record, module) = (parent, parentModule);
        }
        return (record, module);
    }
}
