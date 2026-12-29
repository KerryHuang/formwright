using DynamicModules.Domain.Authorization;
using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.Modules;

namespace DynamicModules.Application.Dynamic.RecordService.Commands.DeleteRecord;

/// <summary>刪除前檢查通過的結果：根記錄、所屬模組、連帶刪除與清空參照的計畫。</summary>
public sealed record DeleteRecordCheck(Record Record, Module Module, DeletePlan Plan);

/// <summary>
/// 刪除記錄的前置檢查（從 <see cref="DeleteRecordHandler"/> 抽出，mcp2b）：刪除與 MCP <c>delete_record</c> 的預演共用同一份，
/// 預演看到的串聯結果與被擋的原因就是實際刪除會遇到的（設計 MCP §7.2「預演＝刪除前檢查的串聯結果」）。只讀取，不寫入。
/// <paramref name="rowVersion"/> 是 null 時不比對版本（預演還不一定拿到版本）。
/// </summary>
public sealed class DeleteRecordChecks(
    IModuleRepository modules, IRecordRepository records, IDynamicAccessGuard guard, ReferenceDeletePlanner planner,
    Dynamic.LedgerService.LedgerGate ledgerGate, Dynamic.EventService.EventFactLock factLock, FieldLocks locks,
    Dynamic.ApprovalService.ApprovalGate approvalGate, DeleteSourceDisclosure disclosure,
    Dynamic.TraceService.TraceGraph traceGraph, Dynamic.TraceService.TraceMessages traceMessages, Dynamic.WorkflowService.StateEditGate stateEdit)
{
    /// <param name="requireDisclosable">
    /// 預演（要把影響列給 AI）時為 true：連帶刪除或清空的來源有任一筆使用者看不到，就在其他會帶出來源資訊的檢查（凍結欄位）之前整次拒絕、請改用畫面（複審 N2）。
    /// </param>
    public async Task<(DeleteRecordCheck? Check, ServiceResult? Failure)> RunAsync(long id, string? rowVersion, CancellationToken ct,
        bool requireDisclosable = false)
    {
        // 看不到這筆（也沒有刪除權限）就和不存在相同（#15）；看得到之後才回 Closed 的 409、缺權限的 403
        if (await RecordReadGate.ForActionAsync(id, PermissionAction.Delete, records, modules, guard, ct) is not { } gate)
            return (null, RecordReadGate.NotFound());
        var (record, module, access) = gate;
        if (await ModuleGate.RejectUnwritableAsync(module, guard, ct) is { } blocked) return (null, blocked);
        if (access.Permissions is not { } perms) return (null, access.Denied!);
        if (!await records.InScopeAsync(perms, record, ct)) return (null, RecordReadGate.NotFound());
        // 狀態的可修改群組也管刪除（gr1 設計 U-02）：不在清單就不能改也不能刪，排在所有 409 類的鎖之前
        if (await stateEdit.RejectAsync(module, record, ct) is { } stateLocked) return (null, stateLocked);
        if (await ledgerGate.RejectWriteAsync(module, ct) is { } ledgerLocked) return (null, ledgerLocked);
        if (PlanService.PlanRunGuard.IsRunLog(module)) return (null, PlanService.PlanMessages.Immutable());
        if (await approvalGate.RejectAsync(module, record, RecordValueProcessor.Parse(record.ValuesJson), null, true, ct) is { } approvalBlocked)
            return (null, approvalBlocked);
        // 刪除看全部事實（s4p3 K-10：不鎖來源的佔用事實也擋，否則佔用帳會指到不存在的記錄）
        if (await factLock.HasFactsAsync(record.Id, ct)) return (null, ServiceResult.Conflict(Dynamic.EventService.EventFactLock.DeleteMessage));
        if (rowVersion is not null && record.RowVersion != rowVersion) return (null, ServiceResult.Stale());

        // 狀態看不到的人收到不帶原因的通用訊息（#546）
        if (module.Workflow is { } wf && wf.IsLocked(RecordValueProcessor.Parse(record.ValuesJson)))
            return (null, ServiceResult.Conflict(MessageRef.Of(
                await stateEdit.StatusVisibleAsync(module, record, ct) ? MessageText.WorkflowLockedDelete : MessageText.RecordReadOnly)));

        // 追溯守衛（s2e §4.7）：有任何下游（含已取消的）就不能刪，排在一般參照限制之前，訊息才列得出下游單據
        if (await traceGraph.DownstreamAsync(record, module, ct) is { Count: > 0 } downstream)
            return (null, ServiceResult.Conflict(await traceMessages.DownstreamExistsDeleteAsync(downstream, ct)));

        var plan = await planner.PlanAsync(record, module, ct);
        if (plan.DepthExceeded) return (null, ServiceResult.Conflict(MessageRef.Of(MessageText.DeleteTooDeep))); // 提早停止時 Blocking 不完整，先判深度
        if (plan.Blocking.Count > 0)
            return (null, ServiceResult.ConflictWith(MessageRef.Of(MessageText.DeleteReferenced),
                new DeleteBlockedResponse(await WithTitlesAsync(plan.Blocking.Take(MaxListed), ct), plan.BlockingTotal)));

        var deletedIds = plan.ToDelete.Select(r => r.Id).Append(record.Id).ToHashSet();
        var cleared = plan.ToClear.Where(c => !deletedIds.Contains(c.Record.Id)).ToList();
        // 對外摘要只能列使用者看得到的（審查 R3）：規劃器跨所有來源查詢供完整性檢查，結果不能直接公開；有任一筆看不到就整次拒絕、請改用畫面
        if (requireDisclosable && !await disclosure.AllVisibleAsync((plan.DeletedVia ?? []).Concat(cleared), ct))
            return (null, ServiceResult.Forbidden(MessageRef.Of(MessageText.DeletePreviewRestricted)));

        // 連帶刪除（Cascade）或清空參照（SetNull）的記錄也要守狀態機的唯讀與狀態的可修改群組：在任何寫入之前檢查，有一筆被鎖就整個不做
        if (await TouchesLockedRecordAsync(plan, record, ct) is { } locked) return (null, locked);

        // 清空參照也算寫入：要清空的是凍結的貢獻欄位（貢獻者已關閉）就整筆不刪（共用主檔設計 §7 凍結第 5 點）；
        // 來源使用者看不到時只回通用訊息，不帶欄位標籤與應用程式名稱（複審 N2），鎖本身照擋
        if (await locks.RejectClearAsync(cleared, (r, f) => disclosure.VisibleAsync(r, f, ct), ct) is { } frozenMessage)
            return (null, ServiceResult.Conflict(frozenMessage));
        return (new DeleteRecordCheck(record, module, plan), null);
    }

    /// <summary>
    /// 連帶刪除或清空的記錄（去重，清空的排除已在刪除清單的）裡，有沒有目前使用者因狀態的可修改群組不能改的（403，gr1 P1-04）、
    /// 處於狀態機唯讀狀態、或已記帳（事實鎖，設計 §4.7）的（409；使用者看不到那張單據或它的狀態時用通用訊息，#549）；有就回拒絕，沒有回 null。每個模組只載入一次。
    /// 明細列與子表列沒有自己的狀態機也沒有自己的事實，要看單據：沿明細欄位一路往上找到最上層表頭（表頭 → 明細 → 子表，gr1 修正第二輪），
    /// 用表頭模組的狀態機與表頭的事實判斷。表頭已在刪除清單或就是被刪的根記錄時不重複查（它們本來就會被檢查）；已刪除的表頭略過；
    /// 明細欄位沒有值、表頭記錄不存在、或繞回自己（循環）時解析不出應有的表頭，一律拒絕（fail closed）。
    /// </summary>
    private async Task<ServiceResult?> TouchesLockedRecordAsync(DeletePlan plan, Record root, CancellationToken ct)
    {
        var checkedIds = plan.ToDelete.Select(r => r.Id).Append(root.Id).ToHashSet();
        var deleting = plan.ToDelete.Select(r => r.Id).ToHashSet();
        var affected = plan.ToDelete.Concat(plan.ToClear.Select(c => c.Record).Where(r => !checkedIds.Contains(r.Id))).DistinctBy(r => r.Id);
        var byModule = new Dictionary<long, Module?>();
        async Task<Module?> ModuleOf(long id)
        {
            if (!byModule.TryGetValue(id, out var m)) byModule[id] = m = await modules.GetByIdAsync(id, includeChildren: true, ct);
            return m;
        }
        var unresolved = ServiceResult.Forbidden(MessageRef.Of(MessageText.DeleteStateEditReferenced), Dynamic.WorkflowService.StateEditGate.Code);
        var seenHeaders = new HashSet<long>();
        foreach (var r in affected)
        {
            var (header, headerModule) = (r, await ModuleOf(r.ModuleId));
            if (headerModule is null) continue;
            var visited = new HashSet<long> { r.Id };
            var skip = false;
            while (ModuleRelations.IsDetail(headerModule))
            {
                if (ModuleRelations.DetailFieldOf(headerModule) is not { } parentField
                    || RecordValueProcessor.Parse(header.ValuesJson).GetValueOrDefault(parentField.Key) is not { ValueKind: JsonValueKind.Number or JsonValueKind.String } v
                    || !long.TryParse(Domain.FieldTypes.Handlers.ReferenceHandler.KeyOf(v), NumberStyles.None, CultureInfo.InvariantCulture, out var parentId)
                    || !visited.Add(parentId))
                    return unresolved;
                // 上層已在刪除清單或就是根記錄：它本來就會被檢查
                if (checkedIds.Contains(parentId)) { skip = true; break; }
                if (await records.GetAsync(parentId, ct) is not { } parent || await ModuleOf(parent.ModuleId) is not { } parentModule) return unresolved;
                if (parent.DeleteFlag) { skip = true; break; }
                (header, headerModule) = (parent, parentModule);
            }
            if (skip || (header.Id != r.Id && !seenHeaders.Add(header.Id))) continue;
            if (await stateEdit.RejectAffectedAsync(headerModule, header, ct) is { } groupLocked) return groupLocked;
            // 那張單據或它的狀態使用者看不到時只回通用訊息，不揭露它處於唯讀狀態或已記帳（#549）；擋下的條件與 409 不變
            if (headerModule.Workflow is { } wf && wf.IsLocked(RecordValueProcessor.Parse(header.ValuesJson)))
                return ServiceResult.Conflict(MessageRef.Of(
                    await stateEdit.StatusVisibleAsync(headerModule, header, ct) ? MessageText.DeleteLockedReferenced : MessageText.RecordReadOnly));
            // 連帶被刪的記錄本身看全部事實；只被清空參照、或明細被刪的表頭只看鎖來源的事實（K-10）
            if (header.Id == r.Id && deleting.Contains(r.Id) ? await factLock.HasFactsAsync(header.Id, ct) : await factLock.IsFrozenAsync(header.Id, ct))
                return ServiceResult.Conflict(MessageRef.Of(
                    await stateEdit.RecordVisibleAsync(headerModule, header, ct) ? MessageText.DeleteBookedReferenced : MessageText.RecordReadOnly));
        }
        return null;
    }

    private const int MaxListed = 10;

    /// <summary>使用者有來源模組的 Read、來源記錄在資料範圍內、標題欄位看得到，才帶標題；否則 null。</summary>
    private async Task<List<BlockingRef>> WithTitlesAsync(IEnumerable<BlockingRef> refs, CancellationToken ct)
    {
        var result = new List<BlockingRef>();
        foreach (var group in refs.GroupBy(r => r.ModuleKey))
        {
            var source = await modules.GetByKeyAsync(group.Key, includeChildren: true, ct);
            var perms = source is null ? null : (await guard.AuthorizeAsync(source, PermissionAction.Read, ct)).Permissions;
            var readable = perms is not null && source!.TitleVisibleTo(perms);
            foreach (var b in group)
            {
                // 標題只採範圍判斷那一次查詢讀到的（#539）
                var seen = readable && await records.GetAsync(b.RecordId, ct) is { } located ? await records.ReadInScopeAsync(perms, located, ct) : null;
                result.Add(b with { Title = seen?.Title });
            }
        }
        return result;
    }
}
