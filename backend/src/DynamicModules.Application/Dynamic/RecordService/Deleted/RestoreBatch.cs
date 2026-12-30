using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Audit;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.Rollups;
using DynamicModules.Application.Dynamic.TaskService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.RecordService.Deleted;

/// <summary>還原一個批次的全部成員（一個交易）；清空的參照由 <see cref="RestoreDeletedBatchHandler"/> 在它提交之後逐筆接回。不直接對外開放。</summary>
public sealed record RestoreBatchRequest(long Id, string? RowVersion) : IRecordWriteRequest, IRequest<ServiceResult>;

public sealed record RestoredBatch(long RecordId, string ModuleKey, IReadOnlyList<ClearedRef> ClearedRefs);

public sealed class RestoreBatchHandler(
    DeletedRecordGate batchGate, RestoreChecks checks, IRecordDeleteBatchRepository batches, IRecordRepository records, ITaskRepository tasks,
    TaskWriter taskWriter, RecordHistoryWriter history, RollupRecalc rollups, IWriteJournal journal, FieldTypeRegistry registry,
    IUnitOfWork uow, IAuditLog audit, ICurrentUser user, IBusinessTime time, TimeProvider clock) : IRequestHandler<RestoreBatchRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(RestoreBatchRequest request, CancellationToken ct)
    {
        var (access, failure) = await batchGate.OpenAsync(request.Id, ct);
        if (access is null) return failure!;
        var batch = access.Batch;
        if (await batchGate.RejectClosedAsync(batch, ct) is { } closed) return closed;
        if (batch.RowVersion != request.RowVersion) return ServiceResult.Stale();

        var members = await batches.ListMembersAsync(batch.Id, ct);
        var (modules, blocked) = await checks.RunAsync(access, members, ct);
        if (blocked is not null) return blocked;

        // 先以 RowVersion 條件更新取得批次：和清理、沖銷標記互斥（D-26），搶輸的在這裡就回 409
        batch.RestoredUtc = clock.GetUtcNow().UtcDateTime;
        batch.RestoredUserId = user.UserId;
        batch.TouchRowVersion();
        await uow.CommitAsync(ct);

        var now = time.Now;
        foreach (var record in members)
        {
            var values = RecordValueProcessor.Parse(record.ValuesJson);
            record.DeleteFlag = false;
            record.DeleteBatchId = null;
            record.RowVersion = Guid.NewGuid().ToString();
            record.StampModified(user.UserId, now);
            history.Restored(record);
            journal.SuppressEvents(record.Id);
            // 刪除期間改過欄位設定時舊索引可能過時（重建只處理未刪除的），一律整筆重寫
            await records.ReplaceIndexAsync(record, RecordIndexer.Build(modules[record.ModuleId], values, registry), ct);
        }
        await uow.CommitAsync(ct);

        var none = new HashSet<long>();
        foreach (var group in members.GroupBy(r => r.ModuleId))
            await rollups.AfterWriteAsync(modules[group.Key], group.Select(r => ((IReadOnlyDictionary<string, JsonElement?>?)null,
                (IReadOnlyDictionary<string, JsonElement?>?)RecordValueProcessor.Parse(r.ValuesJson))).ToList(), none, ct);
        // 刪除期間它們的來源可能變過（刪除的記錄不重算），自己有彙總的再算一次
        await rollups.RecalculateAsync(members.Where(r => modules[r.ModuleId].Blocks.SelectMany(b => b.Fields)
            .Any(f => f is { Type: FieldType.Rollup, Status: FieldStatus.Active })).Select(r => (r.ModuleId, r.Id)).ToList(), none, time.Today, ct);
        foreach (var task in await tasks.ListByRecordIdsAsync(members.Select(r => r.Id).ToList(), ct))
            await taskWriter.RestoreByRecordAsync(task, batch.Id, ct);
        audit.Add(new AuditEntry("record.restore", AuditResult.Success, AuditTargets.Record,
            batch.RootRecordId.ToString(System.Globalization.CultureInfo.InvariantCulture), access.Module.Key));
        await taskWriter.FlushAsync(ct);
        return ServiceResult.Success(new RestoredBatch(batch.RootRecordId, access.Module.Key, batch.ClearedRefs));
    }
}
