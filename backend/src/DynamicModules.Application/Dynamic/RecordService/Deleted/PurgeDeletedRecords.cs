using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Audit;
using DynamicModules.Application.Dynamic.AttachmentService;
using DynamicModules.Application.Dynamic.OpsService.Scheduling;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DynamicModules.Application.Dynamic.RecordService.Deleted;

/// <summary>
/// 到期的刪除批次永久清除（階段 5 設計 §8.4）：每批各自的 scope 與交易，一批失敗只記失敗、不擋後面的，下一輪再清。
/// 每次最多 <see cref="MaxBatches"/> 批（技術上限）；沒清完的下一輪接著清。
/// </summary>
public sealed class RecordPurgeJob(IServiceScopeFactory scopes, ILogger<RecordPurgeJob> logger) : IScheduledJob
{
    public const int MaxBatches = 500;

    public string Key => "record.purgedeleted";

    public PolicyDefinition Interval => PolicyCatalog.RecordPurgeIntervalHours;

    public async Task<JobOutcome> RunAsync(JobRunContext context, CancellationToken ct)
    {
        var repository = context.Services.GetRequiredService<IRecordPurgeRepository>();
        var retention = context.Services.GetRequiredService<DeletedRetention>();
        // 以排程器的時鐘為準（與租約同一個時間來源）
        var now = context.Fence().NowUtc;
        var deletedBefore = new Dictionary<long, DateTime>();
        foreach (var moduleId in await repository.ListBatchModulesAsync(ct)) deletedBefore[moduleId] = now.AddDays(-await retention.DaysAsync(moduleId, ct));
        var due = await repository.ListDueAsync(deletedBefore, now, MaxBatches, ct);
        var failed = 0;
        foreach (var candidate in due)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var result = await scope.ServiceProvider.GetRequiredService<ISender>().Send(new PurgeDeletedBatchRequest(candidate, context.Fence()), ct);
                if (result is { IsConflict: true, Code: JobLeaseFence.LostCode }) throw new JobLeaseLostException(Key);
            }
            catch (Exception e) when (e is not JobLeaseLostException && !ct.IsCancellationRequested)
            {
                logger.LogError(e, "刪除批次 {BatchId} 永久清除失敗", candidate.BatchId);
                failed++;
            }
        }
        return failed == 0 ? new JobOutcome(ScheduledJobStatus.Succeeded) : new JobOutcome(ScheduledJobStatus.PartiallyFailed, $"{failed}/{due.Count} 批清除失敗");
    }
}

/// <summary>永久清除一批。列出之後被還原、沖銷標記，或保留天數改長而還沒到期的略過，不算失敗。不直接對外開放。</summary>
public sealed record PurgeDeletedBatchRequest(PurgeCandidate Candidate, JobLeaseFence Fence) : IRequest<ServiceResult>, ITransactionalRequest;

public sealed class PurgeDeletedBatchHandler(
    IScheduledJobRepository jobs, IRecordPurgeRepository purge, IModuleRepository modules, DeletedRetention retention, IAttachmentStore store,
    AfterCommitActions afterCommit, IAuditLog audit, IUnitOfWork uow) : IRequestHandler<PurgeDeletedBatchRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(PurgeDeletedBatchRequest request, CancellationToken ct)
    {
        var fence = request.Fence;
        if (!await jobs.HoldsLeaseAsync(fence.JobKey, fence.Owner, fence.NowUtc, ct)) return ServiceResult.Conflict(null, JobLeaseFence.LostCode);
        if (await purge.ClaimAsync(request.Candidate, ct) is not { } batch || !await retention.ExpiredAsync(batch, ct)) return ServiceResult.Success();
        // 已還原的只剩批次列：記錄是活的，之後又被刪除的也屬於別批
        if (batch.RestoredUtc is null)
        {
            if (await purge.MembersAsync(batch.Id, ct) is not { } members)
                throw new InvalidOperationException($"刪除批次 {batch.Id} 有成員不是已刪除，不清除");
            var ids = await WithRemovedRowsAsync(members, ct);
            foreach (var key in await purge.DeleteRecordsAsync(ids, ct)) afterCommit.Add($"刪除任務留言附件 {key}", () => store.Delete(key));
            // 只記筆數，不記是哪些記錄（D-24）
            audit.Add(new AuditEntry("ops.retention.purge", AuditResult.Success, AuditTargets.Job, fence.JobKey,
                Summary: new AuditSummary().Add("deleted", new Dictionary<string, int> { ["batches"] = 1, ["records"] = ids.Count }).ToJson()));
        }
        await purge.DeleteBatchAsync(batch.Id, ct);
        await uow.CommitAsync(ct);
        return ServiceResult.Success();
    }

    /// <summary>成員加上掛在它們底下、早已移除的明細列與子表列（逐層往下）：沒有批次也沒有到期日，表頭整張清掉時要一起清。</summary>
    private async Task<HashSet<long>> WithRemovedRowsAsync(PurgeMembers members, CancellationToken ct)
    {
        var all = members.ByModule.Values.SelectMany(ids => ids).ToHashSet();
        var pending = new Queue<(long ModuleId, IReadOnlyCollection<long> Ids)>(members.ByModule.Select(m => (m.Key, (IReadOnlyCollection<long>)m.Value)));
        while (pending.TryDequeue(out var level))
        {
            // 模組已被刪除的，它的明細模組也在那時一起清掉了
            if (await modules.GetByIdAsync(level.ModuleId, includeChildren: false, ct) is not { } module) continue;
            foreach (var (child, parentField) in await modules.ListDetailModulesAsync(module.Key, ct))
            {
                var rows = (await purge.ListRemovedRowsAsync(child.Id, parentField.Key, level.Ids, ct)).Where(all.Add).ToList();
                if (rows.Count > 0) pending.Enqueue((child.Id, rows));
            }
        }
        return all;
    }
}
