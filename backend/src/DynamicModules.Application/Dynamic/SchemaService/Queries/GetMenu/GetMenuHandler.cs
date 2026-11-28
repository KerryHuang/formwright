using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.SchemaService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.Domain.Modules;
using MediatR;

namespace DynamicModules.Application.Dynamic.SchemaService.Queries.GetMenu;

public class GetMenuHandler(
    IModuleRepository modules, IAppRepository apps, IDynamicAccessGuard guard, DynamicModules.Application.Common.RequestLocale requestLocale)
    : IRequestHandler<GetMenuRequest, List<MenuItem>>
{
    public async Task<List<MenuItem>> Handle(GetMenuRequest request, CancellationToken ct)
    {
        var readable = new List<MenuItem>();
        var appNames = await apps.ModuleNamesAsync(ct);
        // 只列有 Read 的模組（§11.2）；Program 未啟用或沒授權都由 guard 擋下
        foreach (var m in (await modules.ListReadableAsync(ct)).Where(m => !ModuleRelations.IsDetail(m))) // 明細模組不進選單
            if ((await guard.AuthorizeAsync(m, PermissionAction.Read, ct)).Permissions is not null)
                readable.Add(new MenuItem(m.Key, m.NameI18n, m.Icon, m.SectionText(), m.Status == ModuleStatus.Closed,
                    appNames.GetValueOrDefault(m.Id)));
        return readable
            .OrderBy(m => m.Name.Resolve(requestLocale.Current), StringComparer.Ordinal)
            .ThenBy(m => m.Key, StringComparer.Ordinal)
            .ToList();
    }
}
