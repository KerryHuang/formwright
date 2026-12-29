using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.AccountService.Data;
using DynamicModules.Application.Common;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.AccountService.Queries.GetGroupImpact;

public class GetGroupImpactHandler(IAccountRepository accounts, IPermissionRepository permissions, DynamicModules.Application.Common.RequestLocale requestLocale, IEventRepository events, IModuleRepository modules) : IRequestHandler<GetGroupImpactRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(GetGroupImpactRequest request, CancellationToken ct)
    {
        if (await accounts.GetGroupTrackedAsync(request.GroupId, ct) is null) return ServiceResult.NotFound("群組不存在");
        var i = await accounts.GetGroupImpactAsync(request.GroupId, requestLocale.Current, ct);
        var system = SystemPrivilegeRules.Direct((await permissions.LoadSystemPrivilegeRowsAsync(ct)).Groups.Where(r => r.GroupId == request.GroupId));
        return ServiceResult.Success(new GroupImpactResponse(
            i.MemberCount, i.Modules, i.FieldPermissionCount, i.DataScopeCount, i.BlockingOptions, i.Reports, i.Dashboards, system,
            await SilencedNotificationsAsync(request.GroupId, ct)));
    }

    /// <summary>刪掉這個群組後就沒有任何通知對象的事件通知（#544），「模組：事件」依請求語系；停用的事件也列。</summary>
    private async Task<List<string>> SilencedNotificationsAsync(long groupId, CancellationToken ct)
    {
        var others = (await permissions.ListGroupsAsync(ct)).Select(g => g.Id).Where(id => id != groupId).ToHashSet();
        var list = new List<string>();
        foreach (var e in await events.ListAsync(ct))
            if (e.Definition.Amend?.NotifyGroupIds is { } notify && notify.Contains(groupId) && !notify.Any(others.Contains))
            {
                var module = (await modules.GetByIdAsync(e.SourceModuleId, false, ct))?.NameI18n.Resolve(requestLocale.Current) ?? $"#{e.SourceModuleId}";
                list.Add($"{module}：{e.NameI18n.Resolve(requestLocale.Current)}");
            }
        return list;
    }
}
