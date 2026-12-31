using DynamicModules.Domain.Authorization;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Domain.Approvals;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.Modules;
using MediatR;

namespace DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord;

public class GetRecordHandler(IRecordGate gate, IDynamicAccessGuard guard,
    ReferenceResolver resolver, DetailReader details, Dynamic.EventService.EventFactLock factLock, ApprovalService.ApprovalReader approvals,
    ApprovalService.ApprovalReadGrant grant, ApprovalService.ApprovalLockService locks, Dynamic.EventService.CatchUp.CatchUpPlanner catchUp, Dynamic.EventService.Manual.RecordActionPlanner actions,
    IRecordAmendmentRepository amendments, IPermissionRepository permissions,
    References.ReferenceLockStage referenceLocks, Dynamic.EventService.RecordOrigin origin, AllocationService.DueMarks dueMarks,
    LookupHints hints, PeriodLockService.PeriodLockIndex periodLocks, WorkflowService.StateEditGate stateEdit, RecordEditAccess editAccess,
    ScaleFromResolver scales, PlanService.PlanOutputText planOutputs)
    : IRequestHandler<GetRecordRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(GetRecordRequest request, CancellationToken ct)
    {
        // 不存在、模組 Draft／Inactive、是明細：回同一個 404（#15）
        if (await gate.LocateAsync(request.Id, ct) is not { } located) return RecordReadGate.NotFound();
        var module = located.Module;
        var access = await guard.AuthorizeAsync(module, PermissionAction.Read, ct);
        var p = access.Permissions;
        // 一般讀取權時，回應的值只採範圍判斷那一次查詢讀到的（#539）；臨時讀取權不看範圍，改用授權後比對過版本的那次讀取
        var seen = p is null ? null : await gate.With(module, p).ReadAsync(located, ct);
        var outOfScope = p is not null && seen is null;
        // 授權判斷用的定位；要輸出的一律是 seen
        var record = seen?.SourceRow ?? located.SourceRow;
        var granted = false;
        // 可動作者經一般權限讀這張單時，彙總照臨時讀取的來源檢查（#171）；有放寬時前端要改拿指定記錄的表單結構
        var rollupsRelaxed = false;
        if (p is not null)
        {
            var widened = await grant.WithRollupsAsync(module, record, p, PermissionAction.Read, ct);
            (p, rollupsRelaxed) = (widened, !ReferenceEquals(widened, p));
            // 放寬只多看得到幾個彙總欄位，值還是範圍判斷那一次查詢讀到的
            if (rollupsRelaxed) seen = seen?.As(gate.With(module, p));
        }
        if (p is null || outOfScope)
        {
            // 簽核人的臨時讀取權（簽核設計 §10.1）：只對這一筆。沒有時：參與過這筆簽核的人（看得到簽核歷程）沒有 Read 維持 403，
            // 前端靠它改顯示簽核歷程；其他人與範圍外一律回和不存在相同的 404，不洩漏存在性（a3d 審查修正）
            if (await grant.ForRecordAsync(module, record, ct) is not { } g)
                return p is null && await approvals.ParticipatesAsync(module, record, ct) ? access.Denied! : ServiceResult.NotFound(RecordMapper.RecordNotFound);
            // 臨時讀取只輸出授權成立時的版本（#539 修正第一輪）：授權判斷之後版本變了就當讀不到
            if (await gate.With(module, g).SameVersionAsync(located, ct) is not { } current) return ServiceResult.NotFound(RecordMapper.RecordNotFound);
            (p, granted, seen, record) = (g, true, current, current.SourceRow);
        }
        if (seen is null) return ServiceResult.NotFound(RecordMapper.RecordNotFound);
        // 臨時讀取時，參照欄位照樣顯示對方標題，簽核人才看得出在簽什麼（§10.1）
        Func<Module, CancellationToken, Task<EffectivePermissions?>>? referenceAccess = granted ? grant.ForReferenceTitleAsync : null;
        var frozen = !AmendService.AmendGate.IsAmending(module.Workflow, RecordValueProcessor.Parse(record.ValuesJson)) && await factLock.IsFrozenAsync(record.Id, ct);
        var refs = referenceAccess is null
            ? await resolver.ResolveAsync(module, p, [record], ct)
            : await resolver.ResolveAsync(module, p, [record], referenceAccess, ct);
        var loss = new ScopeLoss();
        var response = (await planOutputs.ApplyAsync(module, p, [record], [seen.ToResponse(refs.GetValueOrDefault(record.Id))], ct))[0]
            with
            {
                Details = await details.ReadAsync(seen, PermissionAction.Read, ct,
                    granted ? child => grant.ForDetailAsync(module, child, ct) : null, referenceAccess, loss: loss), FrozenByEffects = frozen,
                Approval = await approvals.SummaryAsync(module, record, ct), ApprovalGrant = granted,
                ApprovalRollups = rollupsRelaxed,
                Amendment = await AmendmentOfAsync(record.Id, ct),
                AmendmentCount = await amendments.CountAsync(record.Id, ct),
                Origin = await origin.OfAsync(record.Id, ct),
                DueState = (await dueMarks.ForAsync(module, [record], p.HiddenFieldIds, ct)).GetValueOrDefault(record.Id),
                ApprovalLock = await LockOfAsync(module, record, p, ct),
                LockedByReference = await LockedByReferenceAsync(module, record, p, ct),
                PeriodLock = await periodLocks.RecordHitAsync(module, RecordValueProcessor.Parse(record.ValuesJson), ct) is { } locked
                    ? new PeriodLockService.PeriodLockRecordDto(locked.Hit.Group.Code, locked.Hit.Group.NameI18n, locked.Hit.Group.LockedThrough!.Value, locked.Header is not null)
                    : null,
                Hints = await hints.ForAsync(module, RecordValueProcessor.Parse(record.ValuesJson), p, ct),
                PlanOutputs = await planOutputs.LinksAsync(module, p, record.Id, ct),
                // 狀態的可修改群組（gr1 設計 §7.1）：後端算好，前端不自己推群組與範圍；有修改權或刪除權、被鎖時才帶（S-02），只是旗標、不帶狀態或原因（P1-05）
                StateEditLocked = !granted && (p.Can(PermissionAction.Edit) || p.Can(PermissionAction.Delete)) && await stateEdit.LockedAsync(module, record, ct) ? true : null,
                // 編輯等級（fl1 I-17）：後端算好、只給等級不帶原因；沒有修改權、簽核臨時讀取不給（審查 R5、R6）
                EditAccess = await editAccess.ForAsync(module, record, p, frozen, granted, ct),
                // 臨時讀取權不帶補連動（授權看的是觸發操作本身的權限）
                CatchUp = granted ? null : await catchUp.AvailableAsync(record, module, ct) is { Count: > 0 } options ? options : null,
                Actions = granted ? null : await actions.AvailableAsync(record, module, ct) is { Count: > 0 } runnable ? runnable : null
            };
        response = await scales.WithAmountScalesAsync(module, record, response, null, ct);
        // 組好整份回應（表頭、明細、子表）之後再確認一次（#539 修正第二輪），不成立就不回已組好的內容、當讀不到：
        // 表頭仍在範圍內（組回應途中移出範圍時明細已經少了）；臨時讀取權仍成立、彙總放寬的依據（可動作者）仍成立，且版本和輸出的相同。
        // 組回應途中有明細列因表頭當下不在範圍內被排除，表頭之後移回範圍也一樣不回（修正第三輪）
        if (loss.Lost) return ServiceResult.NotFound(RecordMapper.RecordNotFound);
        var bound = granted || rollupsRelaxed;
        if (granted ? await grant.ForRecordAsync(module, record, ct) is null : rollupsRelaxed && !await grant.StillOpenActorAsync(record, ct))
            return ServiceResult.NotFound(RecordMapper.RecordNotFound);
        if (!await seen.View.StillReadableAsync(seen, bound, ct))
            return ServiceResult.NotFound(RecordMapper.RecordNotFound);
        return ServiceResult.Success(response);
    }

    private async Task<IReadOnlyList<string>?> LockedByReferenceAsync(Module module, Record record, EffectivePermissions p, CancellationToken ct)
    {
        var locked = await referenceLocks.LockedFieldsAsync(module, record.Id, ct);
        var keys = module.Blocks.SelectMany(b => b.Fields).Where(f => locked.Contains(f.Id) && p.CanSee(f)).Select(f => f.Key).ToList();
        return keys.Count == 0 ? null : keys;
    }

    private async Task<ApprovalService.RecordApprovalLock?> LockOfAsync(Module module, Record record, EffectivePermissions p, CancellationToken ct)
    {
        // 先用純函式判斷狀態，非鎖定狀態（最常被讀）不用付算鎖定欄位的查詢成本
        if (module.Workflow is not { } wf || !ApprovalTopology.IsLocked(wf, wf.StateOf(RecordValueProcessor.Parse(record.ValuesJson)))) return null;
        var locked = await locks.ForModuleAsync(module, null, ct);
        var keys = module.Blocks.OrderBy(b => b.Sequence).ThenBy(b => b.Id)
            .SelectMany(b => b.Fields.Where(f => f.Status == FieldStatus.Active).OrderBy(f => f.Sequence).ThenBy(f => f.Id))
            .Where(f => locked.FieldIds.Contains(f.Id) && p.CanSee(f)).Select(f => f.Key).ToList();
        return new(keys, locked.DetailRowsLocked);
    }

    private async Task<AmendService.Data.AmendmentSummary?> AmendmentOfAsync(long recordId, CancellationToken ct)
    {
        if (await amendments.GetOpenAsync(recordId, ct) is not { } open) return null;
        var name = (await permissions.ListUsersAsync(ct)).FirstOrDefault(u => u.UserId == open.OpenedUserId)?.DisplayName ?? open.OpenedUserId;
        return new AmendService.Data.AmendmentSummary(open.Seq, open.Reason, open.OpenedUserId, name, open.OpenedTime);
    }
}
