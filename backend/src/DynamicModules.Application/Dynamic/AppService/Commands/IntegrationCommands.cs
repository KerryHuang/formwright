using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Audit;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.AppService.Commands;

/// <summary>重試安裝或恢復整合：缺的補建、相同的沿用、定義被改過的標 Blocked（不覆寫）。可重複呼叫，結果相同。</summary>
public record RetryIntegrationRequest(string AppKey, string Code)
    : IRequest<ServiceResult>, ITransactionalRequest, IDesignerRequest, ISystemAdminRequest, IAuditedRequest
{
    public AuditAction Audit => AuditAction.For("app.integrationRetry", AuditTargets.Integration, $"{AppKey}:{Code}");
    public PermissionAction RequiredDesignerAction => PermissionAction.Edit;
}

/// <summary>啟用或停用整合（只改狀態，不改定義）。</summary>
public record SetIntegrationEnabledRequest(string AppKey, string Code, bool Enabled)
    : IRequest<ServiceResult>, ITransactionalRequest, IDesignerRequest, ISystemAdminRequest, IAuditedRequest
{
    public AuditAction Audit => AuditAction.For(Enabled ? "app.integrationEnable" : "app.integrationDisable", AuditTargets.Integration, $"{AppKey}:{Code}");
    public PermissionAction RequiredDesignerAction => PermissionAction.Edit;
}

/// <summary>
/// 調整整合事件的變更通知群組（#576）：整份換掉，空清單是不通知任何人；停用、暫停中也可以改。只動通知群組，不改其他定義。
/// GroupIds 是 null（沒帶或寫成 null）回 400，不當成清空。
/// </summary>
public record SetIntegrationNotifyRequest(string AppKey, string Code, string Event, List<long>? GroupIds)
    : IRequest<ServiceResult>, ITransactionalRequest, IDesignerRequest, ISystemAdminRequest, IAuditedRequest
{
    public AuditAction Audit => AuditAction.For("app.integrationNotify", AuditTargets.Integration, $"{AppKey}:{Code}");
    public PermissionAction RequiredDesignerAction => PermissionAction.Edit;
}

public class IntegrationCommandHandlers(IAppRepository apps, IUnitOfWork uow, IntegrationReconciler reconciler, AppResponseBuilder builder)
    : IRequestHandler<RetryIntegrationRequest, ServiceResult>, IRequestHandler<SetIntegrationEnabledRequest, ServiceResult>
{
    public Task<ServiceResult> Handle(RetryIntegrationRequest request, CancellationToken ct) =>
        RunAsync(request.AppKey, request.Code, null, retry: true, ct);

    public Task<ServiceResult> Handle(SetIntegrationEnabledRequest request, CancellationToken ct) =>
        RunAsync(request.AppKey, request.Code, request.Enabled, retry: false, ct);

    private async Task<ServiceResult> RunAsync(string appKey, string code, bool? enabled, bool retry, CancellationToken ct)
    {
        var app = await apps.GetByKeyAsync(appKey, ct);
        if (app is null) return ServiceResult.NotFound(AppMessages.NotFound);
        var row = (await apps.ListIntegrationsAsync(ct)).FirstOrDefault(r => r.AppId == app.Id && r.Code == code);
        if (row is null) return ServiceResult.NotFound("整合不存在");
        if (enabled is { } on)
        {
            row.Enabled = on;
            await uow.CommitAsync(ct);
        }
        var warnings = await reconciler.ReconcileAsync(ct, (appKey, code), retry);
        app = await apps.GetByKeyAsync(appKey, ct);
        return ServiceResult.Success(await builder.BuildAsync(app!, withDependents: false, warnings, ct));
    }
}

public class SetIntegrationNotifyHandler(
    IAppRepository apps, IEventRepository events, IPermissionRepository permissions, IUnitOfWork uow, ICurrentUser user, IBusinessTime time,
    AuditContext audit, AppResponseBuilder builder)
    : IRequestHandler<SetIntegrationNotifyRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(SetIntegrationNotifyRequest request, CancellationToken ct)
    {
        var app = await apps.GetByKeyAsync(request.AppKey, ct);
        if (app is null) return ServiceResult.NotFound(AppMessages.NotFound);
        var row = (await apps.ListIntegrationsAsync(ct)).FirstOrDefault(r => r.AppId == app.Id && r.Code == request.Code);
        if (row is null) return ServiceResult.NotFound("整合不存在");
        if (IntegrationRegistry.Read(app, row) is not { Decl: { } decl, Items: { } items }) return ServiceResult.Conflict(IntegrationRegistry.Unreadable(app, row));
        // 只有宣告了通知、已經裝好的事件可以調整
        if (IntegrationNotify.Declared(decl, items).FirstOrDefault(e => e.Code == request.Event) is not { } declared
            || await events.GetByKeyAsync(declared.Code, ct) is not { } ev || IntegrationNotify.AmendOf(ev) is not { } amend)
            return ServiceResult.NotFound(MessageRef.Of(MessageText.EventNotFound));

        if (request.GroupIds is null) return ServiceResult.Invalid("groupIds", MessageRef.Of(MessageText.IntegrationNotifyGroupsRequired));
        var living = (await permissions.ListGroupsAsync(ct)).Select(g => g.Id).ToHashSet();
        var groups = request.GroupIds.Distinct().ToList();
        foreach (var id in groups)
            if (!living.Contains(id)) return ServiceResult.Invalid("groupIds", MessageRef.Of(MessageText.EventAmendNotifyGroup, id));

        audit.Detail("event", ev.Key);
        audit.Detail("before", amend.NotifyGroupIds ?? []);
        audit.Detail("after", groups);
        ev.Definition = ev.Definition with { Amend = amend with { NotifyGroupIds = groups } };
        ev.StampModified(user.UserId, time.Now);

        // 存回宣告目前對應的群組就是不再自訂，之後新版改通知對象照套；空的分不出是「照宣告」還是「不要通知」，當成客戶的決定（#586）
        var map = await apps.GetBaselineAsync(app.Id, ct) is { } baseline ? JsonSerializer.Deserialize<Dictionary<string, long?>>(baseline.GroupMapJson) ?? [] : [];
        var restored = groups.Count > 0 && IntegrationReconciler.DeclaredNotify(declared, map, living).ToHashSet().SetEquals(groups);
        items.NotifyEdited.Remove(ev.Key);
        if (restored) items.NotifyGroups[ev.Key] = groups;
        else items.NotifyEdited.Add(ev.Key);
        IntegrationRegistry.Save(row, items);
        await uow.CommitAsync(ct);
        return ServiceResult.Success(await builder.BuildAsync(app, withDependents: false, null, ct));
    }
}

/// <summary>整合裡可以調整通知群組的事件（#576）：清單與寫入用同一個判斷。</summary>
internal static class IntegrationNotify
{
    /// <summary>宣告了變更通知、而且裝好的。</summary>
    public static IEnumerable<AppEvent> Declared(AppIntegrationDecl decl, IntegrationItems items) =>
        decl.Events.Where(e => e.Amend?.Notify is not null && items.Events.Contains(e.Code));

    /// <summary>事件現在的變更調和；有調和模式的不能帶通知群組（同 <c>IntegrationReconciler</c> 的 WithNotify），回 null。</summary>
    public static EventAmend? AmendOf(ModuleEvent ev) => ev.Definition.Amend is { Mode: null } amend ? amend : null;
}
