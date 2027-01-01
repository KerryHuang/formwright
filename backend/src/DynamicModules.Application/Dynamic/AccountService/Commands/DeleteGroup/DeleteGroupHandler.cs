using DynamicModules.Application.Dynamic.AccountService.SystemPrivileges;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Application.Dynamic.WorkflowService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.AccountService.Commands.DeleteGroup;

public class DeleteGroupHandler(IAccountRepository accounts, IApprovalFlowRepository approvalFlows, ISystemSettingRepository settings, IModulePolicyRepository modulePolicies, IModuleRepository modules, IUnitOfWork uow, SystemPrivilegeHolders holders, IPeriodLockRepository periodLocks, IPermissionRepository permissions, DynamicModules.Application.Common.RequestLocale requestLocale, IEventRepository events, IAppRepository apps) : IRequestHandler<DeleteGroupRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(DeleteGroupRequest request, CancellationToken ct)
    {
        var group = await accounts.GetGroupTrackedAsync(request.GroupId, ct);
        if (group is null) return ServiceResult.NotFound("群組不存在");

        // 選項範圍移除後該選項可能變成所有人可選，等於放寬權限，所以擋下
        var impact = await accounts.GetGroupImpactAsync(group.Id, requestLocale.Current, ct);
        if (impact.BlockingOptions.Count > 0)
            return ServiceResult.ConflictWith("有欄位選項範圍還指定這個群組，請先到模組權限移除", new { impact.BlockingOptions });

        // 簽核流程的目前版本或進行中實例用的版本引用這個群組：刪了關卡就找不到人（簽核設計 §8.6）
        var flowKeys = await approvalFlows.ListFlowKeysReferencingGroupAsync(group.Id, ct);
        if (flowKeys.Count > 0) return ServiceResult.Conflict($"群組被簽核流程使用：{string.Join("、", flowKeys)}");

        // 收件人政策（全系統值與模組覆寫）引用這個群組：先拆成項目再比對，group:1 不會誤中 group:12
        var codes = PolicyCatalog.All.Where(d => d.Kind == PolicyKind.Recipients).ToList();
        var token = $"group:{group.Id}";
        var referenced = new List<string>();
        bool Uses(PolicyDefinition d, string raw) => PolicyDefinition.RecipientItems(d.Normalize(raw) ?? raw.Replace(" ", "")).Contains(token);
        var system = await settings.ListByPrefixAsync("policy.", ct);
        referenced.AddRange(codes.Where(d => system.TryGetValue(d.SettingKey, out var v) && Uses(d, v)).Select(d => d.Code));
        var overrides = await modulePolicies.ListByCodesAsync(codes.Select(d => d.Code).ToList(), ct);
        foreach (var o in overrides.Where(o => Uses(codes.First(d => d.Code == o.Code), o.Value)))
        {
            var key = (await modules.GetByIdAsync(o.ModuleId, false, ct))?.Key ?? $"#{o.ModuleId}";
            referenced.Add($"{o.Code}（{key}）");
        }
        if (referenced.Count > 0) return ServiceResult.Conflict(PolicyMessages.GroupUsedByPolicies(referenced.Distinct()));

        // 狀態轉移的可推進群組（#534）：空清單代表有修改權限的人都能推進，移除後會變空就等於放寬權限，所以擋下。
        // 只算仍存在的群組：以前刪群組留下的舊 Id 不算，移除時順便清掉
        var workflows = await modules.ListWorkflowsTrackedAsync(ct);
        var others = (await permissions.ListGroupsAsync(ct)).Select(g => g.Id).Where(id => id != group.Id).ToHashSet();
        var onlyGroup = new List<string>();
        foreach (var wf in workflows)
        {
            var transitions = wf.Transitions.Where(t => t.GroupIds.Contains(group.Id) && !t.GroupIds.Any(others.Contains)).ToList();
            if (transitions.Count > 0) onlyGroup.AddRange(await TransitionNamesAsync(wf, transitions, ct));
        }
        if (onlyGroup.Count > 0) return ServiceResult.Conflict(WorkflowMessages.OnlyGroupOfTransitions(onlyGroup));

        var holdersBefore = await holders.SnapshotAsync(ct);
        // 期間鎖定的授權跟著群組刪除：少一個人有權，不會被之後重用同一個 Id 的群組繼承（s3b 設計 §4.7）
        await periodLocks.RemoveGrantsOfUserGroupAsync(group.Id, ct);
        // 狀態的可修改群組同理（gr1 設計 §5.5）：同一交易裡從清單移除，清單可能因此變空＝只有系統管理員能改；只會收緊，不擋刪除
        foreach (var wf in workflows)
        {
            if (wf.States.Any(s => s.EditGroupIds?.Contains(group.Id) == true))
                wf.States = wf.States.Select(s => s.EditGroupIds?.Contains(group.Id) == true
                    ? s with { EditGroupIds = s.EditGroupIds.Where(g => g != group.Id).ToList() } : s).ToList();
            if (wf.Transitions.Any(t => t.GroupIds.Contains(group.Id)))
                wf.Transitions = wf.Transitions.Select(t => t.GroupIds.Contains(group.Id)
                    ? t with { GroupIds = t.GroupIds.Where(others.Contains).ToList() } : t).ToList();
        }
        // 事件「不能自動調整時通知的群組」（#544，使用者裁決 2026-12-24）：一併移除。清空後留空清單，不是 null，
        // 事件照常可存檔，之後不能自動調整時照舊提示沒有通知對象
        foreach (var e in await events.ListTrackedAsync(ct))
            if (e.Definition.Amend is { NotifyGroupIds: { } notify } amend && notify.Contains(group.Id))
                e.Definition = e.Definition with { Amend = amend with { NotifyGroupIds = notify.Where(others.Contains).ToList() } };
        // 整合登記裡記著的通知群組同理：事件補建時會照它還原（#586）
        IntegrationRegistry.ForgetGroup(await apps.ListIntegrationsAsync(ct), group.Id);
        await accounts.DeleteGroupAsync(group, ct);
        await uow.CommitAsync(ct);
        holders.Report(holdersBefore, await holders.SnapshotAsync(ct));
        return ServiceResult.Success();
    }

    /// <summary>「模組：起 → 迄」，名稱依請求語系。</summary>
    private async Task<IEnumerable<string>> TransitionNamesAsync(Workflow wf, IEnumerable<WorkflowTransition> transitions, CancellationToken ct)
    {
        var module = await modules.GetByIdAsync(wf.ModuleId, true, ct);
        var options = module?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == wf.StatusFieldId)?.Options ?? [];
        string Label(long id) => options.FirstOrDefault(o => o.Id == id)?.LabelI18n.Resolve(requestLocale.Current) ?? $"#{id}";
        var name = module?.NameI18n.Resolve(requestLocale.Current) ?? $"#{wf.ModuleId}";
        return transitions.Select(t => $"{name}：{Label(t.From)} → {Label(t.To)}").ToList();
    }
}
