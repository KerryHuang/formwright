using DynamicModules.Application.Dynamic.OpsService.Center;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.WebAPI.Ops;

/// <summary>
/// 已登記的產品路由（審查 M1）：伺服器是實際註冊的端點樣板（事件存的是 <c>RoutePattern.RawText</c>），
/// 前端是 <c>shared/ops-center/client-routes.json</c>。端點在啟動後就固定，第一次用到時算一次。
/// </summary>
public sealed class ProductRouteCatalog(EndpointDataSource endpoints) : IProductRouteCatalog
{
    private readonly Lazy<HashSet<string>> server = new(() => endpoints.Endpoints.OfType<RouteEndpoint>()
        .Select(e => e.RoutePattern.RawText).OfType<string>().ToHashSet(StringComparer.Ordinal));

    public bool IsProductRoute(IncidentSource source, string route) => source switch
    {
        IncidentSource.Server => server.Value.Contains(route),
        IncidentSource.Client => OpsCenterClientRoutes.Templates.Contains(route),
        _ => false,
    };
}
