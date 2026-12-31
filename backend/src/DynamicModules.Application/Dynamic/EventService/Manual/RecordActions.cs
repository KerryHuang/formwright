using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.Rules;
using DynamicModules.Domain.ValueObjects;
using MediatR;
using System.Text.Json;

namespace DynamicModules.Application.Dynamic.EventService.Manual;

/// <summary>記錄回應的手動動作（s2g4 C-09）：記錄頁的按鈕。</summary>
public sealed record RecordActionOption(string Event, I18nText Name);

/// <summary>
/// 手動動作（s2g4 C-09，設計 §11、D-26）：來源模組上啟用中、觸發是 action 的自動動作。權限＝對這筆記錄有修改權
/// （模組 Edit 且在資料範圍內，讀不到權限輸入當沒有）；記錄目前的狀態要在 from 裡（省略＝任一不是取消類的狀態），when 對目前值成立（審查 B2）。
/// </summary>
public class RecordActionPlanner(
    IEventRepository events, IDynamicAccessGuard guard, EventWhen eventWhen, IRecordRepository records, AppService.Integrations.IntegrationEventGate integrationGate)
{
    /// <summary>來源模組上的手動動作；夥伴是範本的整合登記的不算（同 EventStage）。</summary>
    public async Task<List<ModuleEvent>> ForModuleAsync(long moduleId, CancellationToken ct) =>
        (await events.ListActiveBySourceAsync(moduleId, ct)).Where(e => e.Definition.Trigger.On == EventTrigger.ActionOn)
            .OrderBy(e => e.Key, StringComparer.Ordinal).ToList();

    public async Task<bool> AuthorizedAsync(Record record, Module module, CancellationToken ct) =>
        (await guard.AuthorizeAsync(module, PermissionAction.Edit, ct)).Permissions is { } perms && await records.InScopeAsync(perms, record, ct);

    public static bool StateAllows(ModuleEvent ev, Record record, Module module)
    {
        if (module.Workflow is not { } wf) return true;
        var state = wf.StateOf(RecordValueProcessor.Parse(record.ValuesJson)) ?? wf.InitialOptionId;
        return ev.Definition.Trigger.FromStates is { Count: > 0 } from ? from.Contains(state) : !wf.IsCancelledState(state);
    }

    /// <summary>狀態在 from 裡、when 對目前值成立（解析不了不成立）。手動動作與排程共用。</summary>
    public async Task<bool> AllowsAsync(ModuleEvent ev, Record record, Module module, CancellationToken ct) =>
        StateAllows(ev, record, module) && await eventWhen.HoldsAsync(ev.Definition, module, RecordValueProcessor.Parse(record.ValuesJson), ct);

    /// <summary>整合不可信或受阻時回不能執行的原因（#578），否則 null。手動動作與排程共用，套用效果前一定要問。</summary>
    public Task<MessageRef?> RejectAsync(ModuleEvent ev, CancellationToken ct) => integrationGate.RejectAsync(ev, ct);

    /// <summary>記錄回應用：呼叫者有權執行、記錄狀態與條件也允許的手動動作。</summary>
    public async Task<List<RecordActionOption>> AvailableAsync(Record record, Module module, CancellationToken ct)
    {
        var list = await ForModuleAsync(module.Id, ct);
        if (list.Count == 0 || !module.IsWritable() || !await AuthorizedAsync(record, module, ct)) return [];
        var options = new List<RecordActionOption>();
        foreach (var e in list)
            if (await RejectAsync(e, ct) is null && await AllowsAsync(e, record, module, ct)) options.Add(new RecordActionOption(e.Key, e.NameI18n));
        return options;
    }
}

/// <summary>執行一筆記錄的手動動作。寫入請求：守衛、事件連鎖、履約、檢查照常跑；警告要確認時同樣回 409。</summary>
public record RunRecordActionRequest(long Id, string Event) : IRequest<ServiceResult>, IRecordWriteRequest;

public record RecordActionResult(string Event);

public class RunRecordActionHandler(
    RecordActionPlanner planner, EffectApplier applier, IRecordRepository records, IModuleRepository modules, IUnitOfWork uow,
    IDynamicAccessGuard guard, IRecordGate gate)
    : IRequestHandler<RunRecordActionRequest, ServiceResult>
{
    public static readonly MessageRef NotFound = MessageRef.Of(MessageText.EventActionNotFound);

    public async Task<ServiceResult> Handle(RunRecordActionRequest request, CancellationToken ct)
    {
        // 先判斷記錄再查事件（vg1 設計 §7.6）：看不到也不能改的人，事件代碼對不對都是同一個 404
        if (await RecordReadGate.ForActionAsync(request.Id, PermissionAction.Edit, records, modules, guard, ct) is not { } found) return RecordReadGate.NotFound();
        var (record, module, _) = found;
        if ((await planner.ForModuleAsync(module.Id, ct)).FirstOrDefault(e => e.Key == request.Event) is not { } ev || !module.IsWritable())
            return ServiceResult.NotFound(NotFound);
        if (!await planner.AuthorizedAsync(record, module, ct)) return ServiceResult.Forbidden();
        if (await planner.RejectAsync(ev, ct) is { } damaged) return ServiceResult.Conflict(damaged);
        if (!await planner.AllowsAsync(ev, record, module, ct))
            return await ReasonVisibleAsync(ev, record, module, ct)
                ? ServiceResult.Conflict(MessageRef.Of(MessageText.EventActionNotAllowed, ev.NameI18n), MessageText.EventActionNotAllowed)
                : ServiceResult.Conflict(MessageRef.Of(MessageText.EventActionUnavailable, ev.NameI18n));
        var run = new EffectRun(ev, module, record.Id, record.OwnerUserId, RecordValueProcessor.Parse(record.ValuesJson), 1);
        if (await applier.ApplyAsync(run, ct) is { } failure) return failure;
        await uow.CommitAsync(ct);
        return ServiceResult.Success(new RecordActionResult(ev.Key));
    }

    /// <summary>不能執行的原因是狀態或 when 條件：兩者用到的欄位操作者都看得到，才說是「目前的狀態」擋的。</summary>
    private async Task<bool> ReasonVisibleAsync(ModuleEvent ev, Record record, Module module, CancellationToken ct)
    {
        if (await gate.SeeForMessageAsync(module, record, ct) is not { } seen || module.Workflow is not null && !seen.StatusVisible) return false;
        if (ev.Definition.When is not { ValueKind: JsonValueKind.Object } when) return true;
        var used = RuleReferences.ConditionFieldIdsOf(when);
        return module.Blocks.SelectMany(b => b.Fields).Where(f => used.Contains(f.Id)).All(seen.CanSee);
    }
}
