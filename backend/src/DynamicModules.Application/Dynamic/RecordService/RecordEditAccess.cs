using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.RecordService;

/// <summary>
/// 單筆讀取與修改回應的 <c>editAccess</c>（fl1 設計 I-17）：後端依權限算好這位讀者對這筆能做的編輯，前端詳細頁、表單、儲存按鈕、欄位元件共用，
/// 不自己推狀態或鎖的原因。只回等級、不回原因，狀態欄位看不到的人也看不出是哪一種鎖。
/// <list type="bullet">
/// <item><see cref="Full"/>：沒有整單鎖（唯讀狀態、已記帳、所屬期間已鎖定、狀態的可修改群組都不成立），照一般欄位權限編輯。</item>
/// <item><see cref="Limited"/>：一般內容鎖住，但還有使用者實際能寫的入帳後仍可補欄位，或能做的狀態轉移（不在可修改群組時只算轉移，gr1 K-01）。</item>
/// <item><see cref="None"/>：沒有任何可執行的編輯。</item>
/// </list>
/// 沒有修改權、經簽核臨時讀取的讀者回 null（不給任何編輯資訊）。
/// </summary>
public sealed class RecordEditAccess(
    PeriodLockService.PeriodLockGuard periodLock, WorkflowService.StateEditGate stateEdit, WorkflowService.WorkflowEnforcer workflow,
    IModuleRepository modules, FieldTypeRegistry registry, IBusinessTime time)
{
    public const string Full = "full";
    public const string Limited = "limited";
    public const string None = "none";

    /// <param name="frozen">這筆已記帳（有事件事實、不在變更狀態），呼叫端已算好。</param>
    /// <param name="granted">讀取權來自簽核臨時授權。</param>
    public async Task<string?> ForAsync(Module module, Record record, EffectivePermissions perms, bool frozen, bool granted, CancellationToken ct)
    {
        if (granted || !perms.Can(PermissionAction.Edit)) return null;
        var values = RecordValueProcessor.Parse(record.ValuesJson);
        var wf = module.Workflow;
        var groupLocked = await stateEdit.LockedAsync(module, record, ct);
        var periodLocked = await periodLock.IsLockedAsync(module, values, ct);
        if (!groupLocked && wf?.IsLocked(values) != true && !frozen && !periodLocked) return Full;

        var writable = RecordValueProcessor.WritablePredicate(module, values, perms, registry, await modules.ListUserIdsAsync(ct), time.Today);
        var fields = module.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active).ToList();
        bool CanWrite(Field f) => !perms.Frozen.ContainsKey(f.Id) && writable(f);
        // 取消類狀態與不在可修改群組時照鎖入帳後仍可補欄位（D-05 B'）
        var annotations = EventService.EventFactLock.AnnotationKeysOf(module);
        if (!groupLocked && wf?.IsCancelled(values) != true && fields.Any(f => annotations.Contains(f.Key) && CanWrite(f))) return Limited;
        // 期間鎖定的單不能改狀態；轉移只算使用者能從選單做的（不需簽核、不進變更狀態）
        if (periodLocked || wf is null || fields.FirstOrDefault(f => f.Id == wf.StatusFieldId) is not { } status || !CanWrite(status)) return None;
        var from = wf.StateOf(values) ?? wf.InitialOptionId;
        var transitions = await workflow.PermittedTransitionsAsync(module, perms, ct) ?? [];
        return transitions.Any(t => t.From == from && t.Approval is not { Required: true } && !wf.IsAmendingState(t.To)) ? Limited : None;
    }
}
