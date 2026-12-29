using FluentAssertions;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace DynamicModules.WebAPITests;

/// <summary>SessionMiddleware 只保護 /api/v3/dynamic 底下的路徑；新增的端點若落在別處就沒有登入檢查。</summary>
public class EndpointRoutesTests
{
    /// <summary>
    /// 不需登入的公開路徑，明確列舉（health、版本；AI 服務連接器的 OAuth metadata 與授權伺服器端點，mcp4 設計 §6，協定規定不帶登入、
    /// 可用條件與參數檢查在各自的端點）；其餘一律要在 /api/v3/dynamic 底下。
    /// </summary>
    private static readonly string[] PublicRoutes =
    [
        "/api/health", "/api/health/live", "/api/health/ready", "/api/version",
        "/.well-known/oauth-protected-resource", "/.well-known/oauth-protected-resource/mcp", "/.well-known/oauth-authorization-server",
        "/oauth/authorize", "/oauth/token", "/oauth/revoke",
    ];

    /// <summary>不在 SessionMiddleware 範圍、由別的閘門保護的路徑：/mcp 由 McpGateMiddleware 保護（只收 Bearer 權杖，mcp1a 判斷 11、26）。</summary>
    private static readonly string[] SeparatelyGuardedRoutes = ["/mcp"];

    [Fact]
    public void AllEndpoints_AreUnderDynamicApi_OrHealth()
    {
        using var app = new TestApp();
        var routes = app.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Select(e => "/" + e.RoutePattern.RawText!.TrimStart('/'))
            .ToList();

        routes.Should().NotBeEmpty();
        routes.Where(r => !r.StartsWith("/api/v3/dynamic/", StringComparison.OrdinalIgnoreCase)
                          && !r.Equals("/api/v3/dynamic", StringComparison.OrdinalIgnoreCase)
                          && !PublicRoutes.Contains(r, StringComparer.OrdinalIgnoreCase)
                          && !SeparatelyGuardedRoutes.Contains(r.TrimEnd('/'), StringComparer.OrdinalIgnoreCase))
            .Should().BeEmpty("所有端點都要在 SessionMiddleware 的保護範圍內");
    }

    /// <summary>#571：<c>apps/{key}</c> 同一層的固定字會蓋掉同名的積木包，全部要列進保留代號；新增這種路由時這裡會紅。</summary>
    [Fact]
    public void FixedSegmentsBesideAppKey_AreReservedPackageIds()
    {
        const string prefix = "api/v3/dynamic/apps/";
        using var app = new TestApp();
        var literals = app.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Select(e => e.RoutePattern.RawText!.TrimStart('/'))
            .Where(r => r.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(r => r[prefix.Length..].Split('/')[0])
            .Where(s => !s.StartsWith('{'))
            .Distinct(StringComparer.OrdinalIgnoreCase);

        literals.Should().BeEquivalentTo(DynamicModules.Application.Dynamic.AppService.ReservedPackageIds.All);
    }
}
