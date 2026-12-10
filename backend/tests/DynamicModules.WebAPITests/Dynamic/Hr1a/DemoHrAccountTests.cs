using System.Net;
using System.Net.Http.Json;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Persistence.Seed;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic.Hr1a;

/// <summary>
/// Demo 的「人資人員」hr01（HRM 設計 §21 hr1a）：成功路徑是維護組織，失敗分支是開權限頁、授予組織管理被擋。
/// 種子方法與 Demo 產生器（DemoPeopleSeeder）呼叫的是同一組。
/// </summary>
public sealed class DemoHrAccountTests : IDisposable
{
    private readonly TestApp _app = new();

    public void Dispose() => _app.Dispose();

    private async Task<long> SeedAsync()
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        await DemoPeople.EnsureOrganizationAsync(db, new DateTime(2026, 12, 1, 9, 0, 0));
        // 群組權限列是授權資料：Demo 產生器在權限設定請求內寫，測試用測試許可
        await TestPermits.RunForTestsAsync(() => DemoPeople.EnsureHrAsync(db));
        return (await db.Set<PermissionGroup>().AsNoTracking().SingleAsync(g => g.Key == DemoPeople.HrGroup.Key)).Id;
    }

    [Fact]
    public async Task Hr01_MaintainsOrganization_ButPermissionPagesAreBlocked()
    {
        var hrGroup = await SeedAsync();
        var hr = _app.AsUser(DemoPeople.HrUser.Id);

        var me = await JsonOf(await hr.GetAsync($"{Base}/me"));
        me.GetProperty("organizationAdmin").GetBoolean().Should().BeTrue();
        (await hr.GetAsync($"{Base}/departments/people")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await hr.PutAsJsonAsync($"{Base}/admin/users/sales01/department", new { departmentId = (long?)null }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        // 失敗分支：權限頁（群組清單）與授予組織管理都被擋
        (await hr.GetAsync($"{Base}/admin/groups")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var grant = new
        {
            designer = new { read = false, add = false, edit = false, delete = false }, permissionAdmin = false, organizationAdmin = true,
        };
        (await hr.PutAsJsonAsync($"{Base}/admin/groups/{hrGroup}/system-privileges", grant))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
