using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.ApprovalService;
using DynamicModules.Application.Dynamic.ConversionService;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Application.Dynamic.LedgerService;
using DynamicModules.Application.Dynamic.PeriodLockService;
using DynamicModules.Application.Dynamic.PlanService;
using DynamicModules.Application.Dynamic.TraceService;
using DynamicModules.Application.Dynamic.WorkflowService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.RecordService.Deleted;

/// <summary>還原時缺少的參照目標；同一筆不重複算；只列使用者看得到的，其餘只算筆數（<see cref="RestoreMissingResponse.HiddenMissing"/>）。</summary>
/// <param name="TargetModuleKey">目標已永久清除、又認不出它屬於哪個模組時是 null，API 省略這個欄位（幾個轉換共用同一個整數追溯欄位）。</param>
public sealed record RestoreMissingRef(string ModuleKey, long RecordId, string FieldLabel, string? TargetModuleKey, long TargetId, string? TargetTitle);

public sealed record RestoreMissingResponse(IReadOnlyList<RestoreMissingRef> Missing, int MissingTotal, int HiddenMissing);

/// <summary>
/// 還原前的檢查（階段 5 設計 §8.3 第 1 到 5 點）：以「還原後的集合」為準，任一不過整批不還原。跨記錄檢查、上游狀態、期間鎖與簽核的後盾在寫入後的
/// 階段跑（<see cref="Common.Behaviors.IWriteStage"/>）。守衛與刪除同一套（U-16），順序同 <c>DeleteRecordChecks</c>。
/// </summary>
public sealed class RestoreChecks(
    IModuleRepository modules, IRecordRepository records, IRecordDeleteBatchRepository batches, IDynamicAccessGuard guard, IRecordGate gate,
    StateEditGate stateEdit, LedgerGate ledgerGate, ApprovalGate approvalGate, EventFactLock factLock, PeriodLockGuard periodLock,
    TraceGraph trace, RequestLocale locale)
{
    private const int MaxListed = 10;

    public async Task<(IReadOnlyDictionary<long, Module> Modules, ServiceResult? Failure)> RunAsync(
        DeletedBatchAccess access, IReadOnlyList<Record> members, CancellationToken ct)
    {
        var byModule = new Dictionary<long, Module>();
        if (await ModuleGate.RejectUnwritableAsync(access.Module, guard, ct) is { } blocked) return (byModule, blocked);
        if (members.Count != access.Batch.MemberCount) return (byModule, DeletedRecordGate.Blocked(MessageText.RestoreIncomplete));
        foreach (var id in members.Select(m => m.ModuleId).Distinct())
        {
            if (await modules.GetByIdAsync(id, includeChildren: true, ct) is not { } module)
                return (byModule, DeletedRecordGate.Blocked(MessageText.RestoreIncomplete));
            // 連帶成員不另查使用者權限（和刪除時相同），只看模組開著
            if (!module.IsWritable()) return (byModule, ServiceResult.Conflict(ModuleGate.Closed));
            byModule[id] = module;
        }
        var root = members.Single(m => m.Id == access.Root.Id);
        return (byModule, await RejectRootAsync(access.Module, root, ct)
            ?? await RejectMembersAsync(members, byModule, root, ct)
            ?? await RejectHostTakenAsync(members, byModule, ct)
            ?? await RejectMissingTargetsAsync(members, byModule, ct));
    }

    private async Task<ServiceResult?> RejectRootAsync(Module module, Record root, CancellationToken ct)
    {
        var values = RecordValueProcessor.Parse(root.ValuesJson);
        if (await stateEdit.RejectAsync(module, root, ct) is { } groupLocked) return groupLocked;
        if (await ledgerGate.RejectWriteAsync(module, ct) is { } ledgerLocked) return ledgerLocked;
        if (PlanRunGuard.IsRunLog(module)) return PlanMessages.Immutable();
        if (await approvalGate.RejectAsync(module, root, values, null, true, ct) is { } approvalBlocked) return approvalBlocked;
        if (await factLock.HasFactsAsync(root.Id, ct)) return ServiceResult.Conflict(MessageRef.Of(MessageText.RestoreBooked));
        // 取消類不占數量，刪除期間才被改成取消類的照樣能還原（T-V29f）；取消類一定是唯讀，所以要先排除
        if (module.Workflow is { } wf && wf.IsLocked(values) && !wf.IsCancelled(values))
            return ServiceResult.Conflict(MessageRef.Of(
                await stateEdit.StatusVisibleAsync(module, root, ct) ? MessageText.RestoreStateLocked : MessageText.RecordReadOnly));
        return await periodLock.RejectLockedAsync(module, root.Id, values, null, ct);
    }

    /// <summary>
    /// 連帶成員逐筆查可修改群組、狀態唯讀、事實鎖；明細與子表看最上層表頭。表頭在同一批裡時由那筆表頭自己那一輪查；
    /// 解析不出表頭一律拒絕（fail closed）；表頭在批次外而且已刪除的，留給參照目標檢查說明要先還原誰。
    /// </summary>
    private async Task<ServiceResult?> RejectMembersAsync(
        IReadOnlyList<Record> members, Dictionary<long, Module> byModule, Record root, CancellationToken ct)
    {
        var unresolved = ServiceResult.Forbidden(MessageRef.Of(MessageText.RestoreStateEditReferenced), StateEditGate.Code);
        var inBatch = members.Select(m => m.Id).ToHashSet();
        var seenHeaders = new HashSet<long> { root.Id };
        foreach (var member in members)
        {
            var (header, headerModule) = (member, byModule[member.ModuleId]);
            var visited = new HashSet<long> { member.Id };
            var skip = false;
            while (ModuleRelations.DetailFieldOf(headerModule) is { } parentField)
            {
                if (GetDeletedBatchHandler.IdOf(RecordValueProcessor.Parse(header.ValuesJson).GetValueOrDefault(parentField.Key)) is not { } parentId
                    || !visited.Add(parentId)) return unresolved;
                if (inBatch.Contains(parentId)) { skip = true; break; }
                if (await records.GetAsync(parentId, ct) is not { } parent)  { skip = true; break; }
                if (await modules.GetByIdAsync(parent.ModuleId, includeChildren: true, ct) is not { } parentModule) return unresolved;
                if (parent.DeleteFlag) { skip = true; break; }
                (header, headerModule) = (parent, parentModule);
            }
            if (skip || !seenHeaders.Add(header.Id)) continue;
            if (await stateEdit.LockedAsync(headerModule, header, ct)) return unresolved;
            var state = RecordValueProcessor.Parse(header.ValuesJson);
            if (headerModule.Workflow is { } wf && wf.IsLocked(state) && !(header.Id == member.Id && wf.IsCancelled(state)))
                return ServiceResult.Conflict(MessageRef.Of(
                    await stateEdit.StatusVisibleAsync(headerModule, header, ct) ? MessageText.RestoreLockedReferenced : MessageText.RecordReadOnly));
            // 還原的記錄自己看全部事實；只多了明細的表頭只看鎖來源的事實（和刪除相同）
            if (header.Id == member.Id ? await factLock.HasFactsAsync(header.Id, ct) : await factLock.IsFrozenAsync(header.Id, ct))
                return ServiceResult.Conflict(MessageRef.Of(
                    await stateEdit.RecordVisibleAsync(headerModule, header, ct) ? MessageText.RestoreBookedReferenced : MessageText.RecordReadOnly));
        }
        return null;
    }

    /// <summary>資料庫的「未刪除才唯一」索引會擋，但那是例外；先查再說明。</summary>
    private async Task<ServiceResult?> RejectHostTakenAsync(IReadOnlyList<Record> members, Dictionary<long, Module> byModule, CancellationToken ct)
    {
        foreach (var member in members.Where(m => m.HostKey is not null && byModule[m.ModuleId].Kind == ModuleKind.Extension))
            if (await records.GetByHostAsync(member.ModuleId, member.HostKey!, ct) is { } taken && taken.Id != member.Id && !taken.DeleteFlag)
                return DeletedRecordGate.Blocked(MessageText.RestoreHostTaken);
        return null;
    }

    private async Task<ServiceResult?> RejectMissingTargetsAsync(
        IReadOnlyList<Record> members, Dictionary<long, Module> byModule, CancellationToken ct)
    {
        var refs = new List<(Record Member, Field Field, long TargetId)>();
        foreach (var group in members.GroupBy(m => m.ModuleId))
        {
            var module = byModule[group.Key];
            // 追溯欄位可能是整數型，要問追溯圖才認得
            var traced = await trace.HeldTraceFieldsAsync(module, ct);
            var fields = module.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active
                && (traced.Contains(f.Id) || f is { Type: FieldType.Reference, Config.RefTarget.Kind: ReferenceTarget.ModuleKind })).ToList();
            foreach (var member in group)
            {
                var values = RecordValueProcessor.Parse(member.ValuesJson);
                foreach (var field in fields)
                {
                    var target = field.Type == FieldType.Reference
                        ? GetDeletedBatchHandler.IdOf(values.GetValueOrDefault(field.Key)) : (long?)ConversionLedger.NumberOf(values, field.Key);
                    if (target is { } id) refs.Add((member, field, id));
                }
            }
        }
        var inBatch = members.Select(m => m.Id).ToHashSet();
        var outside = refs.Where(r => !inBatch.Contains(r.TargetId)).ToList();
        if (outside.Count == 0) return null;
        var found = (await batches.ListAnyAsync(outside.Select(r => r.TargetId).Distinct().ToList(), ct)).ToDictionary(r => r.Id);
        var missing = outside.Where(r => !found.TryGetValue(r.TargetId, out var target) || target.DeleteFlag).ToList();
        if (missing.Count == 0) return null;

        // 一筆目標只算一次，不管有幾列指向它：看得到的依（欄位, 目標）列，看不到的只依目標算（記錄編號全系統不重複，不必再分模組）
        var listed = new List<(RestoreMissingRef Row, Field Field, bool Purged)>();
        var shown = new HashSet<(long FieldId, long TargetId)>();
        var hidden = new HashSet<long>();
        foreach (var (member, field, targetId) in missing)
        {
            var target = found.GetValueOrDefault(targetId);
            var seen = await gate.SeeForMessageAsync(byModule[member.ModuleId], member, ct, includeDeleted: true);
            var seenTarget = target is null ? null : await SeeAsync(target, ct);
            // 欄位看不到，或目標看不到：只算筆數（§8.3「原因裡的記錄標題與欄位名稱照讀取權限過濾」）
            if (seen?.CanSee(field) != true || (target is not null && seenTarget is null))
            {
                hidden.Add(targetId);
                continue;
            }
            if (!shown.Add((field.Id, targetId))) continue;
            listed.Add((new RestoreMissingRef(byModule[member.ModuleId].Key, member.Id, field.LabelI18n.Resolve(locale.Current),
                await TargetKeyAsync(member, byModule[member.ModuleId], field, target, members, ct), targetId, seenTarget?.Title is { Length: > 0 } title ? title : null), field, target is null));
        }
        hidden.ExceptWith(shown.Select(x => x.TargetId));   // 從別的欄位看得到的已經列出來了
        // 已永久清除的再怎麼還原別筆都補不回來：訊息先講，清單也排前面，才不會被筆數上限擠掉
        listed = [.. listed.OrderByDescending(x => x.Purged)];
        var (key, args) = listed.FirstOrDefault(x => x.Purged) is { Field: { } purged } ? (MessageText.RestoreTargetPurged, new object[] { purged.LabelI18n })
            : hidden.Any(id => !found.ContainsKey(id)) ? (MessageText.RestoreTargetPurgedHidden, [])
            : listed.FirstOrDefault() is { Field: { } first } top ? (MessageText.RestoreTargetMissing,
                [first.LabelI18n, top.Row.TargetTitle ?? (object)MessageRef.Of(MessageText.RestoreUntitled, top.Row.TargetId)])
            : (MessageText.RestoreTargetMissingHidden, Array.Empty<object>());
        return ServiceResult.ConflictWith(MessageRef.Of(key, args),
            new RestoreMissingResponse(listed.Take(MaxListed).Select(x => x.Row).ToList(), listed.Count + hidden.Count, hidden.Count),
            key is MessageText.RestoreTargetPurged or MessageText.RestoreTargetPurgedHidden ? MessageText.RestoreTargetPurged : MessageText.RestoreTargetMissing);
    }

    /// <summary>
    /// 目標所在的模組鍵；整數型的追溯欄位沒有參照目標，已清除的目標也查不到所屬模組，改由讀者看得到的表頭問追溯圖（#597）。認不出來是 null。
    /// </summary>
    private async Task<string?> TargetKeyAsync(
        Record member, Module module, Field field, Record? target, IReadOnlyList<Record> members, CancellationToken ct)
    {
        if (field.Config.RefTarget?.Key is { } key) return key;
        if (target is not null && await modules.GetByIdAsync(target.ModuleId, includeChildren: false, ct) is { } owner) return owner.Key;
        return await trace.UpstreamLineModuleKeyAsync(field.Id, async () =>
        {
            // 表頭通常在同一批裡；只刪明細列時在批次外
            var header = ModuleRelations.DetailFieldOf(module) is { } parent
                && GetDeletedBatchHandler.IdOf(RecordValueProcessor.Parse(member.ValuesJson).GetValueOrDefault(parent.Key)) is { } headerId
                    ? members.FirstOrDefault(m => m.Id == headerId) ?? (await batches.ListAnyAsync([headerId], ct)).FirstOrDefault() : null;
            return header is null ? null : await SeeAsync(header, ct);
        }, ct);
    }

    /// <summary>看不看得到只看記錄；標題空白或標題欄位看不到時 <see cref="VisibleRecord.Title"/> 是空的，改用記錄編號說明。</summary>
    private async Task<VisibleRecord?> SeeAsync(Record target, CancellationToken ct) =>
        await modules.GetByIdAsync(target.ModuleId, includeChildren: true, ct) is { } module
            ? await gate.SeeForMessageAsync(module, target, ct, includeDeleted: true) : null;
}
