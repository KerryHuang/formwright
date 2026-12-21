using DynamicModules.Application.Dynamic.AccountService.SystemPrivileges;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.AccountService.Commands.DeleteGroup;

public class DeleteGroupHandler(IAccountRepository accounts, IApprovalFlowRepository approvalFlows, ISystemSettingRepository settings, IModulePolicyRepository modulePolicies, IModuleRepository modules, IUnitOfWork uow, SystemPrivilegeHolders holders, IPeriodLockRepository periodLocks, DynamicModules.Application.Common.RequestLocale requestLocale) : IRequestHandler<DeleteGroupRequest, ServiceResult>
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

        var holdersBefore = await holders.SnapshotAsync(ct);
        // 期間鎖定的授權跟著群組刪除：少一個人有權，不會被之後重用同一個 Id 的群組繼承（s3b 設計 §4.7）
        await periodLocks.RemoveGrantsOfUserGroupAsync(group.Id, ct);
        // 狀態的可修改群組同理（gr1 設計 §5.5）：同一交易裡從清單移除，清單可能因此變空＝只有系統管理員能改；只會收緊，不擋刪除
        foreach (var wf in await modules.ListWorkflowsTrackedAsync(ct))
            if (wf.States.Any(s => s.EditGroupIds?.Contains(group.Id) == true))
                wf.States = wf.States.Select(s => s.EditGroupIds?.Contains(group.Id) == true
                    ? s with { EditGroupIds = s.EditGroupIds.Where(g => g != group.Id).ToList() } : s).ToList();
        await accounts.DeleteGroupAsync(group, ct);
        await uow.CommitAsync(ct);
        holders.Report(holdersBefore, await holders.SnapshotAsync(ct));
        return ServiceResult.Success();
    }
}
