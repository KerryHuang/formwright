using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Audit;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Application.Dynamic.Rollups;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.Modules;
using MediatR;

namespace DynamicModules.Application.Dynamic.RecordService.Commands.DeleteRecord;

public class DeleteRecordHandler(
    IModuleRepository modules, IRecordRepository records, ICurrentUser user, IBusinessTime time,
    RollupRecalc rollups, RecordHistoryWriter history, DeleteRecordChecks checks, PeriodLockService.PeriodLockGuard periodLock,
    IRecordDeleteBatchRepository batches, IUnitOfWork uow, IAuditLog audit, TimeProvider clock, HistoryCause cause)
    : IRequestHandler<DeleteRecordRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(DeleteRecordRequest request, CancellationToken ct)
    {
        var (check, failure) = await checks.RunAsync(request.Id, request.RowVersion, ct);
        if (check is null) return failure!;
        var (record, module, plan) = check;
        // 期間鎖定第一道（s3b 設計 §4.5）：所屬期間已鎖定不能刪；連帶刪除、清空的其他記錄由後盾判斷
        if (await periodLock.RejectLockedAsync(module, RecordValueProcessor.Parse(record.ValuesJson), null, ct) is { } periodLocked) return periodLocked;

        // 交易由 TransactionBehavior 包住（ITransactionalRequest）：軟刪、清空、索引、彙總重算一起提交或回滾。
        var now = time.Now;
        var deleted = plan.ToDelete.Prepend(record).ToList();
        var deletedIds = deleted.Select(r => r.Id).ToHashSet();
        var clearing = plan.ToClear.Where(c => !deletedIds.Contains(c.Record.Id)).ToList();
        var batch = await AddBatchAsync(request, record, deleted.Count, clearing, ct);
        // 彙總重算（決策 8）：刪除的記錄是 (寫入前, null)，清空的記錄是 (寫入前, 清空後)
        var changes = deleted.Select(r => (r.ModuleId, Before: RecordValueProcessor.Parse(r.ValuesJson), After: (Dictionary<string, JsonElement?>?)null))
            .ToList();
        var cleared = new List<(Record Record, Dictionary<string, JsonElement?> Before, Dictionary<string, JsonElement?> After)>();
        foreach (var (source, field) in clearing)
        {
            var values = RecordValueProcessor.Parse(source.ValuesJson);
            var before = new Dictionary<string, JsonElement?>(values);
            values.Remove(field.Key);
            changes.Add((source.ModuleId, before, values));
            cleared.Add((source, before, values));
            source.ValuesJson = RecordValueProcessor.Serialize(values);
            await records.RemoveFieldIndexAsync(source.Id, field.Id, ct);
            Touch(source, now);
        }
        foreach (var r in deleted)
        {
            r.DeleteFlag = true;
            r.DeleteBatchId = batch.Id;
            Touch(r, now);
            history.Deleted(r);
        }
        // MCP 刪除已有自己的稽核列；事件沖銷是系統動作，記在事實裡
        if (request.Origin == RecordDeleteBatch.UserOrigin && batch.Channel != AuditChannel.Mcp)
            audit.Add(new AuditEntry("record.delete", AuditResult.Success, AuditTargets.Record,
                record.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), module.Key));
        // AfterWriteAsync 負責提交；changes 至少有根記錄，所以一定會呼叫到
        foreach (var group in changes.GroupBy(c => c.ModuleId))
        {
            // 清空的來源記錄要依欄位型別判斷寫哪些歷程，所以載入欄位
            var source = group.Key == module.Id ? module : (await modules.GetByIdAsync(group.Key, includeChildren: true, ct))!;
            // 沒有外層來由（變更調和等）時記成「參照的記錄被刪除」，和人改的分得出來
            using (cause.Current is null ? cause.Enter(new HistoryCauseInfo(HistoryCauses.RefCleared, null, record.Id)) : null)
                foreach (var c in cleared.Where(c => c.Record.ModuleId == group.Key)) history.Updated(c.Record, source, c.Before, c.After);
            await rollups.AfterWriteAsync(source,
                group.Select(c => ((IReadOnlyDictionary<string, JsonElement?>?)c.Before, (IReadOnlyDictionary<string, JsonElement?>?)c.After)),
                deletedIds, ct);
        }
        return ServiceResult.Success();
    }

    /// <summary>刪除批次（階段 5 設計 §8.1）：先存檔取得編號，成員才記得到同一批；清空的參照連原值一起記，還原時逐筆接回。</summary>
    private async Task<RecordDeleteBatch> AddBatchAsync(DeleteRecordRequest request, Record root, int members,
        IEnumerable<(Record Record, Field Field)> clearing, CancellationToken ct)
    {
        var batch = new RecordDeleteBatch
        {
            RootRecordId = root.Id, ModuleId = root.ModuleId, DeletedUserId = user.UserId, DeletedUtc = clock.GetUtcNow().UtcDateTime,
            Channel = AuditOrigin.Channel, Origin = request.Origin, MemberCount = members,
            ClearedRefs = clearing.Select(c => (c.Record, c.Field, Value: RecordValueProcessor.Parse(c.Record.ValuesJson).GetValueOrDefault(c.Field.Key)))
                .Where(c => c.Value is { ValueKind: not JsonValueKind.Null })
                .Select(c => new ClearedRef(c.Record.Id, c.Field.Id, c.Value!.Value.Clone())).ToList(),
        };
        batch.TouchRowVersion();
        batches.Add(batch);
        await uow.CommitAsync(ct);
        return batch;
    }

    private void Touch(Record r, DateTime now)
    {
        r.RowVersion = Guid.NewGuid().ToString();
        r.StampModified(user.UserId, now);
    }
}
