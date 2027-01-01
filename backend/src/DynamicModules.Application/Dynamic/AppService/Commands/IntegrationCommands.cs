using System.Security.Cryptography;
using System.Text;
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
/// GroupIds 是 null（沒帶或寫成 null）回 400，不當成清空。Token 是詳細頁給這個事件的版本，必帶；之後有人改過就回 409，不覆寫。
/// </summary>
public record SetIntegrationNotifyRequest(string AppKey, string Code, string Event, List<long>? GroupIds, string? Token)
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
        if (IntegrationRegistry.Read(app, row) is not { Decl: not null, Items: { } items }) return ServiceResult.Conflict(IntegrationRegistry.Unreadable(app, row));
        var living = (await permissions.ListGroupsAsync(ct)).Select(g => g.Id).ToHashSet();
        if ((await IntegrationNotify.TargetsAsync(app, row, living, apps, events, ct)).FirstOrDefault(t => t.Event.Key == request.Event) is not { } target)
            return ServiceResult.NotFound(MessageRef.Of(MessageText.EventNotFound));
        var (ev, amend) = (target.Event, target.Amend);

        if (request.GroupIds is null) return ServiceResult.Invalid("groupIds", MessageRef.Of(MessageText.IntegrationNotifyGroupsRequired));
        if (string.IsNullOrWhiteSpace(request.Token)) return ServiceResult.Invalid("token", MessageRef.Of(MessageText.IntegrationNotifyTokenRequired));
        if (request.Token != target.Token) return ServiceResult.Conflict(MessageRef.Of(MessageText.IntegrationNotifyStale), AppMessages.IntegrationNotifyStaleCode);
        var groups = request.GroupIds.Distinct().ToList();
        foreach (var id in groups)
            if (!living.Contains(id)) return ServiceResult.Invalid("groupIds", MessageRef.Of(MessageText.EventAmendNotifyGroup, id));

        audit.Detail("event", ev.Key);
        audit.Detail("before", amend.NotifyGroupIds ?? []);
        audit.Detail("after", groups);
        ev.Definition = ev.Definition with { Amend = amend with { NotifyGroupIds = groups } };
        ev.StampModified(user.UserId, time.Now);

        // 存回宣告目前對應的群組就是不再自訂，之後新版改通知對象照套；空的分不出是「照宣告」還是「不要通知」，當成客戶的決定（#586）
        var restored = groups.Count > 0 && target.DeclaredGroups.ToHashSet().SetEquals(groups);
        items.NotifyEdited.Remove(ev.Key);
        if (restored) items.NotifyGroups[ev.Key] = groups;
        else items.NotifyEdited[ev.Key] = groups;
        IntegrationRegistry.Save(row, items);
        await uow.CommitAsync(ct);
        return ServiceResult.Success(await builder.BuildAsync(app, withDependents: false, null, ct));
    }
}

/// <summary>一個可以調整通知群組的整合事件。</summary>
/// <param name="DeclaredGroups">宣告的通知群組照目前的對應解析成的權限群組。</param>
/// <param name="Token">畫面看到的版本：事件本身、現在通知誰、客戶指定的群組、宣告與它目前的對應，任何一個變了就不同。</param>
internal sealed record IntegrationNotifyTarget(ModuleEvent Event, EventAmend Amend, List<long> DeclaredGroups, string Token);

/// <summary>整合裡可以調整通知群組的事件（#576）：清單與寫入用同一個判斷。</summary>
internal static class IntegrationNotify
{
    /// <summary>
    /// 已安裝的整合裡（停用、暫停、受阻也算），登記過、宣告了變更通知或客戶指定過通知群組（新版可能已經不宣告了）、而且真的是這個整合裝的事件：
    /// 事件可以刪掉再用同一個代號另外建，所以來源模組要等於宣告的來源；來源認不出來（夥伴已刪除）不算。宣告或登記讀不出來是空的。
    /// 有調和模式的事件不能帶通知群組（同 <c>IntegrationReconciler</c> 的 WithNotify），不列。
    /// </summary>
    public static async Task<List<IntegrationNotifyTarget>> TargetsAsync(App app, AppIntegration row, IReadOnlySet<long> living,
        IAppRepository apps, IEventRepository events, CancellationToken ct)
    {
        var targets = new List<IntegrationNotifyTarget>();
        if (!row.Installed || IntegrationRegistry.Read(app, row) is not { Decl: { } decl, Items: { } items }) return targets;
        Dictionary<string, long?>? map = null;
        foreach (var e in decl.Events.Where(e => items.Events.Contains(e.Code) && (e.Amend?.Notify is not null || items.NotifyEdited.ContainsKey(e.Code))))
        {
            if (await events.GetByKeyAsync(e.Code, ct) is not { Definition.Amend: { Mode: null } amend } ev || await SourceIdAsync(app, e.Source, apps, ct) != ev.SourceModuleId) continue;
            map ??= await apps.GetBaselineAsync(app.Id, ct) is { } baseline ? JsonSerializer.Deserialize<Dictionary<string, long?>>(baseline.GroupMapJson) ?? [] : [];
            var declared = IntegrationReconciler.DeclaredNotify(e, map, living);
            targets.Add(new IntegrationNotifyTarget(ev, amend, declared, TokenOf(ev, amend, items.NotifyEdited.GetValueOrDefault(e.Code), e.Amend?.Notify is null ? null : declared)));
        }
        return targets;
    }

    /// <summary>宣告的來源符號（自己的模組代號，或 <c>夥伴/模組代號</c>）現在是哪個模組；認不出來是 null。</summary>
    private static async Task<long?> SourceIdAsync(App app, string source, IAppRepository apps, CancellationToken ct)
    {
        var slash = source.IndexOf('/');
        var holder = slash < 0 ? app : await apps.GetByKeyAsync(source[..slash], ct);
        return holder?.Modules.FirstOrDefault(m => m.Code == source[(slash + 1)..])?.ModuleId;
    }

    /// <summary>沒有（null）與空的分開記：一個是照宣告，一個是不通知任何人。</summary>
    private static string TokenOf(ModuleEvent ev, EventAmend amend, List<long>? chosen, List<long>? declared)
    {
        static string List(List<long>? groups) => groups is null ? "-" : $"[{string.Join(",", groups.Order())}]";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{ev.Id}|{List(amend.NotifyGroupIds)}|{List(chosen)}|{List(declared)}")));
    }
}
