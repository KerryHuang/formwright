using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Audit;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.FieldService;
using DynamicModules.Application.Dynamic.Rollups;
using DynamicModules.Application.Dynamic.TaskService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Formulas;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.RecordService.Deleted;

/// <summary>還原一個批次的全部成員（一個交易）；清空的參照由 <see cref="RestoreDeletedBatchHandler"/> 在它提交之後逐筆接回。不直接對外開放。</summary>
public sealed record RestoreBatchRequest(long Id, string? RowVersion) : IRecordWriteRequest, IRequest<ServiceResult>;

public sealed record RestoredBatch(long RecordId, string ModuleKey, IReadOnlyList<ClearedRef> ClearedRefs);

public sealed class RestoreBatchHandler(
    DeletedRecordGate batchGate, RestoreChecks checks, IRecordDeleteBatchRepository batches, IRecordRepository records, ITaskRepository tasks,
    TaskWriter taskWriter, RecordHistoryWriter history, RollupRecalc rollups, IWriteJournal journal, FieldTypeRegistry registry,
    IModuleRepository moduleRepository, FrozenRecordsLoader frozenLoader, FieldLocks locks, IUnitOfWork uow,
    IAuditLog audit, ICurrentUser user, IBusinessTime time, TimeProvider clock) : IRequestHandler<RestoreBatchRequest, ServiceResult>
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
        // 刪除時蓋的修改時間，和欄位的建立時間同樣是營運時區的牆上時間：比它晚建立的欄位當成「刪除後才新增」（#597）；調過時區會不準，只拿來判斷沒有存值的
        var deletedAt = members.ToDictionary(r => r.Id, r => r.ModifiedTime ?? r.CreatedTime);
        foreach (var record in members)
        {
            record.DeleteFlag = false;
            record.DeleteBatchId = null;
            record.RowVersion = Guid.NewGuid().ToString();
            record.StampModified(user.UserId, now);
            history.Restored(record);
            journal.SuppressEvents(record.Id);
        }
        await uow.CommitAsync(ct);   // 判斷固定與讀表頭都只看未刪除的記錄，先存檔
        var frozen = await RecalculateAsync(members, modules, deletedAt, ct);
        // 來源在刪除時被清空的是資料變了、不是定義變了：已固定也要照剩下的來源重算，接不回的才不會留在合計裡
        frozen.ExceptWith(batch.ClearedRefs.Select(c => GetDeletedBatchHandler.IdOf(c.Value)).OfType<long>());
        await uow.CommitAsync(ct);

        foreach (var group in members.GroupBy(r => r.ModuleId))
            await rollups.AfterWriteAsync(modules[group.Key], group.Select(r => ((IReadOnlyDictionary<string, JsonElement?>?)null,
                (IReadOnlyDictionary<string, JsonElement?>?)RecordValueProcessor.Parse(r.ValuesJson))).ToList(), frozen, ct);
        // 刪除期間它們的來源可能變過（刪除的記錄不重算），自己有彙總的再算一次
        await rollups.RecalculateAsync(members.Where(r => modules[r.ModuleId].Blocks.SelectMany(b => b.Fields)
            .Any(f => f is { Type: FieldType.Rollup, Status: FieldStatus.Active })).Select(r => (r.ModuleId, r.Id)).ToList(), frozen, time.Today, ct);
        foreach (var task in await tasks.ListByRecordIdsAsync(members.Select(r => r.Id).ToList(), ct))
            await taskWriter.RestoreByRecordAsync(task, batch.Id, ct);
        audit.Add(new AuditEntry("record.restore", AuditResult.Success, AuditTargets.Record,
            batch.RootRecordId.ToString(System.Globalization.CultureInfo.InvariantCulture), access.Module.Key));
        await taskWriter.FlushAsync(ct);
        return ServiceResult.Success(new RestoredBatch(batch.RootRecordId, access.Module.Key, batch.ClearedRefs));
    }

    /// <summary>
    /// 刪除期間改過或新增的公式不會算到已刪除的記錄：照公式重算的同一套規則補算（<see cref="FormulaBatch"/>，階段 5 設計 §8.6a），再整筆重寫索引。
    /// 表頭先算，引用表頭的明細公式才用得到新值。回傳已固定的記錄：公式保留原值，彙總也不隨定義變更重算。
    /// </summary>
    private async Task<HashSet<long>> RecalculateAsync(
        IReadOnlyList<Record> members, IReadOnlyDictionary<long, Module> modules, IReadOnlyDictionary<long, DateTime> deletedAt, CancellationToken ct)
    {
        var frozen = new HashSet<long>();
        foreach (var group in members.GroupBy(r => r.ModuleId).OrderBy(g => DepthOf(modules[g.Key], modules)))
        {
            var module = modules[group.Key];
            var formulas = await FormulaBatch.CreateAsync(module, group.ToList(), records, rollups, frozenLoader, time.Today, ct, locks, moduleRepository);
            var fields = module.Blocks.SelectMany(b => b.Fields).Where(f => f.Type == FieldType.Formula).ToList();
            var derived = FormulaGraph.TraceDerived(module);
            foreach (var record in group)
            {
                HashSet<long>? keep = null;
                if (formulas.IsFrozen(record))
                {
                    frozen.Add(record.Id);
                    // 已固定的只補刪除後才新增的履約衍生公式（同新增欄位時的重算，s4p D-60）。有存值的一定算過，不看時間、絕不改寫：
                    // 刪除前後調過營運時區時，兩個牆上時間比不準（#597）。沒有存值的才看時間，刪除前就有的是算出空白，不補
                    var stored = RecordValueProcessor.Parse(record.ValuesJson);
                    keep = fields.Where(f => !derived.Contains(f.Id) || stored.GetValueOrDefault(f.Key) is { ValueKind: not JsonValueKind.Null }
                        || f.CreatedTime <= deletedAt[record.Id]).Select(f => f.Id).ToHashSet();
                }
                var values = await formulas.EvaluateAsync(record, keep, ct);
                var json = RecordValueProcessor.Serialize(values);
                if (json != record.ValuesJson)
                {
                    record.ValuesJson = json;
                    journal.MarkSilent(record);   // 只有系統重算的公式會變，同彙總重算：簽核後盾不當成有人改鎖定欄位；取消刪除那次寫入已另外記，照常檢查
                }
                await records.ReplaceIndexAsync(record, RecordIndexer.Build(module, values, registry), ct);
            }
        }
        return frozen;
    }

    /// <summary>往上有幾層表頭模組在同一批裡；表頭 0、明細 1、子表 2。</summary>
    private static int DepthOf(Module module, IReadOnlyDictionary<long, Module> modules)
    {
        var depth = 0;
        for (var at = module; depth < modules.Count && ModuleRelations.ParentKeyOf(at) is { } key
             && modules.Values.FirstOrDefault(m => m.Key == key) is { } parent; at = parent) depth++;
        return depth;
    }
}
