using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.EventService;

public class CreateEventHandler(
    IEventRepository events, IModuleRepository modules, EventValidator validator, IUnitOfWork uow, ICurrentUser user, IBusinessTime time,
    PermissionAdminGate permissionAdmin)
    : IRequestHandler<CreateEventRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(CreateEventRequest request, CancellationToken ct)
    {
        if (await HiddenSourceGate.RejectAsync(request.Input, permissionAdmin, ct) is { } denied) return denied;
        var input = request.Input;
        var (invalid, warnings) = await validator.ValidateCoreAsync(input, ct);
        if (invalid is not null) return invalid;
        if (await events.GetByKeyAsync(input.Key, ct) is not null) return ServiceResult.Conflict("自動動作代碼已存在");

        var source = (await modules.GetByKeyAsync(input.SourceModuleKey, includeChildren: false, ct))!;
        var e = new ModuleEvent
        {
            Key = input.Key, NameI18n = input.Name, SourceModuleId = source.Id, Active = input.Active, Definition = input.Definition
        };
        e.StampCreated(user.UserId, time.Now);
        events.Add(e);
        await uow.CommitAsync(ct);
        return ServiceResult.Created(e.ToResponse(source.Key, warnings));
    }
}

public class UpdateEventHandler(
    IEventRepository events, IModuleRepository modules, EventValidator validator, IUnitOfWork uow, ICurrentUser user, IBusinessTime time,
    PermissionAdminGate permissionAdmin)
    : IRequestHandler<UpdateEventRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(UpdateEventRequest request, CancellationToken ct)
    {
        if (await HiddenSourceGate.RejectAsync(request.Input, permissionAdmin, ct) is { } denied) return denied;
        var e = await events.GetByKeyAsync(request.Key, ct);
        if (e is null) return ServiceResult.NotFound(MessageRef.Of(MessageText.EventNotFound));
        var input = request.Input;
        if (input.Key != e.Key) return ServiceResult.Invalid(new Dictionary<string, string[]> { ["key"] = ["自動動作代碼不能更改"] });
        var source = (await modules.GetByIdAsync(e.SourceModuleId, includeChildren: false, ct))!;
        if (input.SourceModuleKey != source.Key)
            return ServiceResult.Invalid(new Dictionary<string, string[]> { ["sourceModuleKey"] = ["來源模組不能更改"] });
        if (!request.FromPackage)
        {
            var (kept, lockedKey) = EventPackageKeys.Keep(e.Definition, input.Definition);
            if (lockedKey is not null) return ServiceResult.Invalid("definition", MessageRef.Of(lockedKey));
            input = input with { Definition = kept };
        }
        var (invalid, warnings) = await validator.ValidateCoreAsync(input, ct, e.NameI18n);
        if (invalid is not null) return invalid;

        e.NameI18n = input.Name;
        e.Active = input.Active;
        e.Definition = input.Definition;
        e.StampModified(user.UserId, time.Now);
        await uow.CommitAsync(ct);
        return ServiceResult.Success(e.ToResponse(source.Key, warnings));
    }
}

public class DeleteEventHandler(IEventRepository events, IUnitOfWork uow) : IRequestHandler<DeleteEventRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(DeleteEventRequest request, CancellationToken ct)
    {
        var e = await events.GetByKeyAsync(request.Key, ct);
        if (e is null) return ServiceResult.NotFound(MessageRef.Of(MessageText.EventNotFound));
        var user = (await events.ListAsync(ct)).FirstOrDefault(o => o.Key != e.Key && o.Definition.Effects.Any(x => x is { Kind: "reverse" } && x.OfEvent == e.Key));
        if (user is not null) return ServiceResult.Conflict($"自動動作「{user.Key}」的沖銷效果引用了這個自動動作，請先移除該效果");
        events.Remove(e);
        await uow.CommitAsync(ct);
        return ServiceResult.Success();
    }
}

public class GetEventsHandler(IEventRepository events, IModuleRepository modules, IAppRepository apps) : IRequestHandler<GetEventsRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(GetEventsRequest request, CancellationToken ct)
    {
        List<ModuleEvent> list;
        if (request.Key is not null)
        {
            var one = await events.GetByKeyAsync(request.Key, ct);
            if (one is null) return ServiceResult.NotFound(MessageRef.Of(MessageText.EventNotFound));
            list = [one];
        }
        else if (request.SourceModuleKey is not null)
        {
            var source = await modules.GetByKeyAsync(request.SourceModuleKey, includeChildren: false, ct);
            list = source is null ? [] : await events.ListBySourceAsync(source.Id, ct);
        }
        else list = await events.ListAsync(ct);

        var keys = new Dictionary<long, string>();
        foreach (var id in list.Select(e => e.SourceModuleId).Distinct())
            if (await modules.GetByIdAsync(id, includeChildren: false, ct) is { } m) keys[id] = m.Key;
        var owners = await IntegrationOwnersAsync(ct);
        var items = list.Select(e => e.ToResponse(keys.GetValueOrDefault(e.SourceModuleId, "")) with { IntegrationApp = owners.GetValueOrDefault(e.Key) }).ToList();
        return ServiceResult.Success(request.Key is not null ? items[0] : (IReadOnlyList<EventResponse>)items);
    }

    /// <summary>已安裝整合建立的事件 → 擁有者積木包名稱（取自整合的 ItemsJson）。</summary>
    private async Task<Dictionary<string, DynamicModules.Domain.ValueObjects.I18nText>> IntegrationOwnersAsync(CancellationToken ct)
    {
        var map = new Dictionary<string, DynamicModules.Domain.ValueObjects.I18nText>(StringComparer.Ordinal);
        var appList = await apps.ListAsync(ct);
        foreach (var row in await apps.ListIntegrationsAsync(ct))
        {
            if (!row.Installed || appList.FirstOrDefault(a => a.Id == row.AppId) is not { } owner) continue;
            // 登記讀不出來時照宣告的代號標（#578）；兩者都讀不出來就不標，積木包頁會列出這個整合讀不出來
            foreach (var key in AppService.Integrations.IntegrationItems.TryParse(row.ItemsJson)?.Events
                                ?? AppService.Integrations.IntegrationDeclarations.TryFind(owner, row.Code).Decl?.Events.Select(e => e.Code).ToList() ?? [])
                map.TryAdd(key, owner.NameI18n);
        }
        return map;
    }
}

/// <summary>
/// 「允許複製被隱藏的值」歸授權（權限軸設計 M5、T8）：內容只要有任一個對應勾了，就在任何驗證之前要權限設定；
/// 只看請求內容、不比對既有定義，已勾旗標的事件連改其他地方也會被擋。旗標存在 JSON 定義裡，寫入邊界看不到，只靠這裡。
/// </summary>
internal static class HiddenSourceGate
{
    public static async Task<ServiceResult?> RejectAsync(EventInput? input, PermissionAdminGate gate, CancellationToken ct)
    {
        if (input?.Definition?.Effects?.Any(fx => fx?.Set?.Any(s => s is { AllowHiddenSource: true }) == true) != true) return null;
        var check = await gate.CheckAsync(ct);
        return check == PermissionAdminCheck.Allowed
            ? null
            : PermissionAdminGate.Denied(check, MessageText.EventHiddenSourceNeedsPermissionAdmin, "eventHiddenSourceNeedsPermissionAdmin");
    }
}
