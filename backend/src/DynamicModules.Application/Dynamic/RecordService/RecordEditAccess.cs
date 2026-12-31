using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Domain.Approvals;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.Rules;

namespace DynamicModules.Application.Dynamic.RecordService;

/// <summary>
/// 單筆讀取與修改回應的 <c>editAccess</c>（fl1 設計 I-17）：後端依這位讀者對這筆的修改資格算好，前端詳細頁、表單、儲存按鈕、欄位元件共用，
/// 不自己推狀態或鎖的原因。只回等級、不回原因；定位是畫面提示，守門的是修改入口（使用者裁決 2026-12-23）。
/// <list type="bullet">
/// <item><see cref="Full"/>：沒有整筆限制（唯讀狀態、已記帳、所屬期間已鎖定、狀態的可修改群組、整單唯讀規則、簽核中、模組關閉都不成立），照一般欄位權限編輯。</item>
/// <item><see cref="Limited"/>：一般內容鎖住，但還有實際能寫的入帳後仍可補欄位、已記帳單明細可手記的履約格子，或能做的狀態轉移（不在可修改群組時只算轉移，gr1 K-01）。</item>
/// <item><see cref="None"/>：有模組的修改權，但這筆沒有任何可執行的編輯（含不在修改範圍內）。</item>
/// </list>
/// 沒有修改權、經簽核臨時讀取的讀者回 null（不給任何編輯資訊）。
/// </summary>
public sealed class RecordEditAccess(
    PeriodLockService.PeriodLockGuard periodLock, WorkflowService.StateEditGate stateEdit, WorkflowService.WorkflowEnforcer workflow,
    IModuleRepository modules, IRecordGate gate, IDynamicAccessGuard guard, IApprovalInstanceRepository approvals,
    ApprovalService.ApprovalLockService approvalLocks, References.ReferenceLockStage referenceLocks, LedgerService.LedgerGate ledgers,
    DetailReader details, FieldTypeRegistry registry, IBusinessTime time)
{
    public const string Full = "full";
    public const string Limited = "limited";
    public const string None = "none";

    /// <param name="perms">呼叫端（讀取或修改）已取得的權限，只用來判斷有沒有模組的修改權；實際可寫照修改權另算。</param>
    /// <param name="frozen">這筆已記帳（有事件事實、不在變更狀態），呼叫端已算好。</param>
    /// <param name="granted">讀取權來自簽核臨時授權。</param>
    public async Task<string?> ForAsync(Module module, Record record, EffectivePermissions perms, bool frozen, bool granted, CancellationToken ct)
    {
        if (granted || !perms.Can(PermissionAction.Edit)) return null;
        // 讀取範圍不代表修改範圍（逐動作範圍）：照修改入口的同一套授權與範圍重算（第四次複審 M4）
        if ((await guard.AuthorizeAsync(module, PermissionAction.Edit, ct)).Permissions is not { } edit
            || !await gate.With(module, edit).InScopeAsync(new LocatedRecord(module, record), ct)) return None;
        // 整筆擋下所有修改的條件：模組關閉、分錄模組、簽核中、整單唯讀規則
        if (!module.IsWritable() || await ledgers.IsLedgerAsync(module, ct) || await approvals.GetPendingByRecordAsync(record.Id, ct) is not null) return None;
        var values = RecordValueProcessor.Parse(record.ValuesJson);
        var userIds = await modules.ListUserIdsAsync(ct);
        var rules = RuleEngine.Evaluate(module, values, values, registry, userIds, time.Today);
        if (rules.ReadOnlyAll) return None;
        var wf = module.Workflow;
        var groupLocked = await stateEdit.LockedAsync(module, record, ct);
        var periodLocked = await periodLock.IsLockedAsync(module, values, ct);
        var wfLocked = wf?.IsLocked(values) == true;
        if (!groupLocked && !wfLocked && !frozen && !periodLocked) return Full;

        var writable = RecordValueProcessor.WritablePredicate(module, values, edit, registry, userIds, time.Today);
        var fields = module.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active).ToList();
        // 和前端 annotation-access 同一份欄位條件（M4）：權限、設定與規則唯讀、規則隱藏、關閉的應用程式凍結、參照鎖、簽核鎖、使用者帶值鎖
        var referenceLocked = await referenceLocks.LockedFieldsAsync(module, record.Id, ct);
        var approvalLocked = wf is not null && ApprovalTopology.IsLocked(wf, wf.StateOf(values)) ? await approvalLocks.ForModuleAsync(module, null, ct) : null;
        var followLocked = References.FromUserFields.Of(module)
            .Where(x => x.Config.IsFollow && References.FromUserFields.UserOf(values, x.Basis) is not null).Select(x => x.Field.Id).ToHashSet();
        bool CanWrite(Field f) => !edit.Frozen.ContainsKey(f.Id) && writable(f) && !rules.HiddenFieldIds.Contains(f.Id)
            && !referenceLocked.Contains(f.Id) && approvalLocked?.FieldIds.Contains(f.Id) != true && !followLocked.Contains(f.Id);
        // 取消類狀態與不在可修改群組時照鎖入帳後仍可補欄位（D-05 B'）
        var annotations = EventService.EventFactLock.AnnotationKeysOf(module);
        if (!groupLocked && wf?.IsCancelled(values) != true && fields.Any(f => annotations.Contains(f.Key) && CanWrite(f))) return Limited;
        // 已記帳、狀態不唯讀時明細既有列的履約手記（s2e §4.13，M6）；期間鎖定、可修改群組、簽核鎖住明細時不開
        if (frozen && !wfLocked && !periodLocked && !groupLocked && approvalLocked?.DetailRowsLocked != true
            && await details.ManualTraceOpenAsync(gate.Written(module, edit, record), ct)) return Limited;
        // 期間鎖定的單不能改狀態；轉移只算使用者能從選單做的（不需簽核、不進變更狀態）
        if (periodLocked || wf is null || fields.FirstOrDefault(f => f.Id == wf.StatusFieldId) is not { } status || !CanWrite(status)) return None;
        var from = wf.StateOf(values) ?? wf.InitialOptionId;
        var transitions = await workflow.PermittedTransitionsAsync(module, edit, ct) ?? [];
        return transitions.Any(t => t.From == from && t.Approval is not { Required: true } && !wf.IsAmendingState(t.To)) ? Limited : None;
    }
}
