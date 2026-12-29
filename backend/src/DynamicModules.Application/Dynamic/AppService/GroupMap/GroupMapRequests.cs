using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Audit;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.AccountService.Commands.CreateGroup;
using DynamicModules.Application.Dynamic.AccountService.Data;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.AppService.SharedMasters;
using DynamicModules.Application.Dynamic.PermissionService.Commands.SaveModulePermissions;
using DynamicModules.Domain.Data.Configurations;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using MediatR;

namespace DynamicModules.Application.Dynamic.AppService.GroupMap;

/// <summary>積木包群組目前的對應（唯讀）；門檻同積木包清單，不要求權限設定（看得到、不能調整）。</summary>
public record GetAppGroupMapRequest(string Key) : IRequest<ServiceResult>, IDesignerRequest, ISystemAdminRequest
{
    public PermissionAction RequiredDesignerAction => PermissionAction.Read;
}

public class GetAppGroupMapHandler(IAppRepository apps, IPermissionRepository permissions, GroupMapPlanner planner)
    : IRequestHandler<GetAppGroupMapRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(GetAppGroupMapRequest request, CancellationToken ct)
    {
        if (await apps.GetByKeyAsync(request.Key, ct) is not { } app) return ServiceResult.NotFound(AppMessages.NotFound);
        if (await planner.LoadAsync(app, ct) is not { } source) return ServiceResult.Success(new AppGroupMapResponse(false, []));
        var names = (await permissions.ListGroupsAsync(ct)).ToDictionary(g => g.Id, g => g.NameI18n);
        var rows = new List<AppGroupMapRow>();
        foreach (var g in source.Package.Groups)
        {
            var id = source.Map.GetValueOrDefault(g.Code);
            var name = id is { } mapped ? names.GetValueOrDefault(mapped) : null;
            rows.Add(new AppGroupMapRow(g.Code, g.Name, id is null ? "unmapped" : name is null ? "missing" : "mapped", id, name,
                await planner.SubstitutionsAsync(source, g.Code, ct)));
        }
        return ServiceResult.Success(new AppGroupMapResponse(true, rows));
    }
}

/// <summary>調整對應的預覽（唯讀）：會列出目標群組現有的授權，所以和套用同樣要權限設定。</summary>
public record PreviewGroupMapRequest(string Key, GroupMapPreviewBody Body)
    : IRequest<ServiceResult>, IDesignerRequest, ISystemAdminRequest, IPermissionAdminRequest
{
    public PermissionAction RequiredDesignerAction => PermissionAction.Read;
}

/// <summary>套用（階段 5 設計 §9.3）：權限設定＋系統管理員；內容以交易內重算的為準，只新增或放寬。</summary>
public record SetAppGroupMapRequest(string Key, string GroupCode, GroupMapApplyBody Body)
    : IRequest<ServiceResult>, ITransactionalRequest, IDesignerRequest, ISystemAdminRequest, IPermissionAdminRequest, IAuditedRequest
{
    public AuditAction Audit => AuditAction.For("app.groupMap", AuditTargets.App, Key);
    public PermissionAction RequiredDesignerAction => PermissionAction.Read;
}

public class GroupMapHandlers(
    IAppRepository apps, IPermissionRepository permissions, ISharedMasterRepository shared, IAccountRepository accounts, IUnitOfWork uow,
    GroupMapPlanner planner, MasterGrants grants, MasterFieldRestrictions restrictions, ISender sender, RequestLocale requestLocale,
    ICurrentUser user, IBusinessTime time, AuditContext audit)
    : IRequestHandler<PreviewGroupMapRequest, ServiceResult>, IRequestHandler<SetAppGroupMapRequest, ServiceResult>
{
    public const string StaleCode = "groupMapStale";

    private sealed record Resolved(GroupMapSource Source, AppGroup Group, long Target, I18nText Name, List<PermissionGroup> Groups);

    public async Task<ServiceResult> Handle(PreviewGroupMapRequest request, CancellationToken ct)
    {
        var (resolved, failure) = await ResolveAsync(request.Key, request.Body.Group, new GroupMapChoice(request.Body.Mode, request.Body.GroupId, request.Body.Name), ct);
        return resolved is null ? failure! : ServiceResult.Success((await PlanAsync(resolved, ct)).Preview);
    }

    public async Task<ServiceResult> Handle(SetAppGroupMapRequest request, CancellationToken ct)
    {
        var (resolved, failure) = await ResolveAsync(request.Key, request.GroupCode, new GroupMapChoice(request.Body.Mode, request.Body.GroupId, request.Body.Name), ct);
        if (resolved is null) return failure!;
        var plan = await PlanAsync(resolved, ct);
        if (request.Body.Token != plan.Preview.Token) return ServiceResult.Conflict(MessageRef.Of(MessageText.AppGroupMapStale), StaleCode);

        // 先搶版本：同時調整同一個積木包的另一個請求會在存檔時撞併發權杖
        var app = resolved.Source.App;
        app.TouchRowVersion();
        app.StampModified(user.UserId, time.Now);
        await uow.CommitAsync(ct);

        var target = resolved.Target;
        if (target == GroupMapPlanner.NewGroup)
        {
            var created = await sender.Send(new CreateGroupRequest(resolved.Name.Resolve(requestLocale.Current), null), ct);
            if (!created.IsSuccess) return created;
            target = ((AdminGroupResponse)created.Data!).Id;
        }

        foreach (var write in plan.Writes)
            if (await WriteAsync(app, write, target, ct) is { } blocked) return blocked;

        var map = new SortedDictionary<string, long?>(resolved.Source.Map, StringComparer.Ordinal) { [resolved.Group.Code] = target };
        resolved.Source.Baseline.GroupMapJson = JsonSerializer.Serialize(map);
        apps.UpdateBaseline(resolved.Source.Baseline);
        await uow.CommitAsync(ct);

        Audit(resolved, plan.Preview, target);
        return ServiceResult.Success(plan.Preview with { TargetGroupId = target });
    }

    private Task<GroupMapPlan> PlanAsync(Resolved r, CancellationToken ct) => planner.PlanAsync(r.Source, r.Group, r.Target, r.Name, r.Groups, ct);

    private async Task<(Resolved? Resolved, ServiceResult? Failure)> ResolveAsync(string key, string? code, GroupMapChoice choice, CancellationToken ct)
    {
        if (await apps.GetByKeyAsync(key, ct) is not { } app) return (null, ServiceResult.NotFound(AppMessages.NotFound));
        if (await planner.LoadAsync(app, ct) is not { } source) return (null, ServiceResult.Conflict(MessageRef.Of(MessageText.AppGroupMapUnavailable)));
        if (source.Package.Groups.FirstOrDefault(g => g.Code == code) is not { } group)
            return (null, ServiceResult.NotFound(MessageRef.Of(MessageText.AppGroupMapUnknownGroup, code ?? "")));
        var groups = await permissions.ListGroupsAsync(ct);
        switch (choice.Mode)
        {
            case "map":
                return groups.FirstOrDefault(g => g.Id == choice.GroupId) is { } hit
                    ? (new Resolved(source, group, hit.Id, hit.NameI18n, groups), null)
                    : (null, ServiceResult.Invalid("groupId", MessageRef.Of(MessageText.AppGroupMapTargetMissing)));
            case "create":
                var lc = requestLocale.Current;
                var name = (choice.Name ?? group.Name.Resolve(lc)).Trim();
                if (name.Length is 0 or > PermissionGroup.NameMax)
                    return (null, ServiceResult.Invalid("name", MessageRef.Of(MessageText.AppGroupMapNameInvalid, PermissionGroup.NameMax)));
                if (await accounts.GroupNameExistsAsync(lc.Locale, name, null, ct))
                    return (null, ServiceResult.Invalid("name", MessageRef.Of(MessageText.AppGroupNameTaken, name)));
                return (new Resolved(source, group, GroupMapPlanner.NewGroup, new I18nText([KeyValuePair.Create(lc.Locale, name)]), groups), null);
            default:
                return (null, ServiceResult.Invalid("mode", MessageRef.Of(MessageText.AppGroupMapModeInvalid)));
        }
    }

    /// <summary>寫一個模組；每一步存檔後再做下一步（同一張表的整批替換之間要存檔，否則會撞主鍵）。</summary>
    private async Task<ServiceResult?> WriteAsync(App app, GroupMapWrite write, long target, CancellationToken ct)
    {
        var module = write.Module;
        foreach (var source in write.Sources.GroupBy(s => s.Kind))
            await grants.GrantAsync(source.Key, app.Id, module.Id, source.Select(s => (target, s.Privileges, s.Scope)), ct);
        foreach (var fieldId in write.VisibleFields)
            shared.AddFieldGrant(new FieldGrant { SourceKind = GrantSource.App, FieldId = fieldId, GroupId = target, AppId = app.Id });
        await uow.CommitAsync(ct);

        if (write.Access is not null || write.Fields.Count > 0 || write.Options.Count > 0)
        {
            var rows = await permissions.LoadModuleRowsAsync(module, ct);
            var (privileges, scopes) = (rows.GroupPrivileges, rows.Scopes);
            if (write.Access is { } access)
            {
                privileges = [.. privileges.Where(p => p.GroupId != target), new GroupProgramPrivilege
                {
                    GroupId = target, ProgramCode = module.ProgramCode, CanRead = access.Privileges.Read, CanAdd = access.Privileges.Add,
                    CanEdit = access.Privileges.Edit, CanDelete = access.Privileges.Delete, CanPrint = access.Privileges.PrintExport,
                    CanAmt = access.Privileges.Pricing, CanApprove = access.Privileges.Approve
                }];
                scopes = [.. scopes.Where(s => s.GroupId != target), new ModuleDataScope { ModuleId = module.Id, GroupId = target, Scope = access.Scope }];
            }
            await permissions.ReplaceModuleRowsAsync(module, rows with
            {
                GroupPrivileges = privileges, Scopes = scopes,
                FieldPermissions = [.. rows.FieldPermissions.Where(p => p.GroupId != target || !write.Fields.ContainsKey(p.FieldId)),
                    .. write.Fields.Select(f => new FieldPermission { FieldId = f.Key, GroupId = target, Access = f.Value })],
                OptionScopes = [.. rows.OptionScopes, .. write.Options.Select(o => new FieldOptionScope { OptionId = o, GroupId = target })]
            }, ct);
            await uow.CommitAsync(ct);
        }

        if (write.BaseFields.Count > 0)
        {
            // 規劃時逐欄驗過；一起隱藏多個欄位才會擋的情形在這裡整筆退回
            if (await restrictions.ApplyAsync(app, module, write.BaseFields.Select(f => (f.Key, target, f.Value)).ToList(), ct) is { } error)
                return ServiceResult.Conflict(error);
            await uow.CommitAsync(ct);
        }
        if (write.Sources.Count == 0) return null;
        await grants.RecalcAsync(module.Id, null, ct);
        await uow.CommitAsync(ct);
        return null;
    }

    /// <summary>稽核的格子寫法同權限頁存檔（<see cref="PermissionAuditCells"/>），鍵前面加模組代號。</summary>
    private void Audit(Resolved r, GroupMapPreview preview, long target)
    {
        var cells = new List<PermissionAuditCells.Cell>();
        foreach (var m in preview.Modules)
            foreach (var c in m.Changes)
                foreach (var action in c.Actions)
                {
                    var key = $"{m.ModuleKey}/group:{target}.{CamelEnum.Text(action)}";
                    if (c.Added) cells.Add(new PermissionAuditCells.Cell(key, null, "true"));
                    cells.Add(new PermissionAuditCells.Cell($"{key}.scope", Scopes(c.Before), Scopes(c.After)));
                }
        cells.AddRange(preview.Fields.Select(f => new PermissionAuditCells.Cell($"{f.ModuleKey}/field:{f.FieldId}/group:{target}", f.Before, f.After)));
        cells.AddRange(preview.Options.Select(o => new PermissionAuditCells.Cell($"{o.ModuleKey}/option:{o.OptionId}/group:{target}", null, "true")));

        audit.Target(label: r.Source.App.NameI18n.Resolve(requestLocale.SystemDefault));
        audit.Describe(new { groupId = preview.CurrentGroupId }, new { groupId = (long?)target });
        audit.Detail("packageGroup", r.Group.Code);
        audit.Detail("changeCount", cells.Count);
        audit.Detail("changes", cells.Take(PermissionAuditCells.MaxCells).ToList());
        if (cells.Count > PermissionAuditCells.MaxCells) audit.Detail("truncated", true);
    }

    private static string? Scopes(List<DataScope> scopes) => scopes.Count == 0 ? null : string.Join(",", scopes.Select(CamelEnum.Text));
}
