using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Application.Dynamic.OpsService.Incidents;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Ops;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic.Hr1a;

/// <summary>
/// T-HR08 組織管理權限（HRM 設計 §7.3，H-06）：持有 SYS00002 的人能增改部門、換主管、調動使用者、維護工作日曆，並記稽核；
/// 不能改群組權限、不能授予任何人（含自己）組織管理；系統管理員授予時發安全事件 organization.granted。
/// 雙跑：持有者快照與授權列查詢走 repository。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class OrganizationAdminTests : IDisposable
{
    private const string Departments = Base + "/departments";
    private const string Holder = "hr-t08";
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public OrganizationAdminTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private static object Privileges(bool organizationAdmin, bool permissionAdmin = false) => new
    {
        designer = new { read = false, add = false, edit = false, delete = false }, permissionAdmin, organizationAdmin,
    };

    private static object Dept(string code, long? parentId = null, string? managerUserId = null) => new
    {
        code, name = new Dictionary<string, string> { ["zh-TW"] = code }, parentId, managerUserId, sortOrder = 0, active = true,
    };

    private T Db<T>(Func<DynamicDbContext, T> read)
    {
        using var scope = _app.Services.CreateScope();
        return read(scope.ServiceProvider.GetRequiredService<DynamicDbContext>());
    }

    private OpsIncident? Incident(string code) =>
        Db(db => db.Set<OpsIncident>().AsNoTracking().SingleOrDefault(i => i.Code == code));

    private int AuditCount(string action) => Db(db => db.Set<AuditLogEntry>().Count(a => a.Action == action));

    private static async Task Expect(HttpResponseMessage res, HttpStatusCode status) =>
        res.StatusCode.Should().Be(status, await res.Content.ReadAsStringAsync());

    /// <summary>直接寫庫建帳號（經 API 建的帳號要先改密碼）。</summary>
    private Task CreateHolderAsync()
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        db.Set<AppUser>().Add(new AppUser { UserId = Holder, DisplayName = "人資測試" });
        db.SaveChanges();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task THR08_HolderMaintainsOrganization_CannotGrantOrEditPermissions_GrantRaisesOrganizationGranted()
    {
        await CreateHolderAsync();
        var plain = _app.AsUser(Holder);
        // 授予前：一般帳號不能動組織、讀不到人員清單
        await Expect(await plain.PostAsJsonAsync(Departments, Dept("t08-pre")), HttpStatusCode.Forbidden);
        await Expect(await plain.GetAsync($"{Departments}/people"), HttpStatusCode.Forbidden);
        Incident(SecurityIncidents.OrganizationGrantedCode).Should().BeNull();

        // 系統管理員授予：稽核有持有者明細、發 organization.granted；不發設計器／權限設定的 privilege.changed
        var privilegeEvents = Incident(SecurityIncidents.PrivilegeChangedCode)?.OccurrenceCount ?? 0;
        await Expect(await _admin.PutAsJsonAsync($"{Base}/admin/users/{Holder}/system-privileges", Privileges(true)), HttpStatusCode.OK);
        Incident(SecurityIncidents.OrganizationGrantedCode).Should().NotBeNull();
        (Incident(SecurityIncidents.PrivilegeChangedCode)?.OccurrenceCount ?? 0).Should().Be(privilegeEvents);
        var audit = Db(db => db.Set<AuditLogEntry>().AsNoTracking().Where(a => a.Action == "user.systemPrivileges").OrderByDescending(a => a.Id).First());
        var holders = JsonDocument.Parse(audit.SummaryJson!).RootElement.GetProperty("privilegeHolders").GetProperty("items")[0];
        holders.GetProperty("after").GetProperty("organizationAdmin").GetBoolean().Should().BeTrue();

        var me = await JsonOf(await plain.GetAsync($"{Base}/me"));
        me.GetProperty("organizationAdmin").GetBoolean().Should().BeTrue();
        me.GetProperty("isSystemAdmin").GetBoolean().Should().BeFalse();

        // 1. 新增部門、換主管、調動使用者：成功並記稽核
        var creates = AuditCount("department.create");
        var created = await plain.PostAsJsonAsync(Departments, Dept("t08-sales"));
        await Expect(created, HttpStatusCode.Created);
        var id = (await JsonOf(created)).GetProperty("id").GetInt64();
        AuditCount("department.create").Should().Be(creates + 1);
        var updates = AuditCount("department.update");
        await Expect(await plain.PutAsJsonAsync($"{Departments}/{id}", Dept("t08-sales", managerUserId: "manager01")), HttpStatusCode.OK);
        AuditCount("department.update").Should().Be(updates + 1);
        var moves = AuditCount("department.setUser");
        await Expect(await plain.PutAsJsonAsync($"{Base}/admin/users/sales01/department", new { departmentId = id }), HttpStatusCode.OK);
        AuditCount("department.setUser").Should().Be(moves + 1);
        var people = await JsonOf(await plain.GetAsync($"{Departments}/people"));
        people.EnumerateArray().Single(p => p.GetProperty("userId").GetString() == "sales01").GetProperty("departmentId").GetInt64().Should().Be(id);
        people.EnumerateArray().First().TryGetProperty("groupIds", out _).Should().BeFalse("人員清單不帶帳號管理資訊");

        // 工作日曆與班別的維護也開放（§6.2）
        await Expect(await plain.PutAsJsonAsync($"{Base}/work-calendar/days/2031-01-02", new { kind = "holiday", name = new Dictionary<string, string> { ["zh-TW"] = "測試假" } }),
            HttpStatusCode.OK);

        // 2. 不能管帳號、改群組權限、授予任何人（含自己）組織管理
        await Expect(await plain.GetAsync($"{Base}/admin/users"), HttpStatusCode.Forbidden);
        var module = await CreateModule(_admin);
        await Activate(_admin, module);
        var perms = await (await _admin.GetAsync($"{Base}/modules/{module}/permissions")).Content.ReadAsStringAsync();
        var put = await plain.PutAsync($"{Base}/modules/{module}/permissions", new StringContent(perms, System.Text.Encoding.UTF8, "application/json"));
        await Expect(put, HttpStatusCode.Forbidden);
        await Expect(await plain.PutAsJsonAsync($"{Base}/admin/users/sales02/system-privileges", Privileges(true)), HttpStatusCode.Forbidden);
        await Expect(await plain.PutAsJsonAsync($"{Base}/admin/users/{Holder}/system-privileges", Privileges(true)), HttpStatusCode.Forbidden);
        var groupId = (await JsonOf(await _admin.GetAsync($"{Base}/admin/groups"))).EnumerateArray().First().GetProperty("id").GetInt64();
        await Expect(await plain.PutAsJsonAsync($"{Base}/admin/groups/{groupId}/system-privileges", Privileges(true)), HttpStatusCode.Forbidden);
        Db(db => db.Set<UserProgramPrivilege>().Count(p => p.UserId == "sales02")).Should().Be(0);
    }

    [Fact]
    public async Task THR08_MissingFlagOrRevoked_FailsClosed()
    {
        await CreateHolderAsync();
        // 缺 organizationAdmin 鍵：400，不當成 false 存下去
        var missing = await _admin.PutAsJsonAsync($"{Base}/admin/users/{Holder}/system-privileges",
            new { designer = new { read = false, add = false, edit = false, delete = false }, permissionAdmin = false });
        await Expect(missing, HttpStatusCode.BadRequest);
        (await JsonOf(missing)).GetProperty("errors").TryGetProperty("organizationAdmin", out _).Should().BeTrue();

        await Expect(await _admin.PutAsJsonAsync($"{Base}/admin/users/{Holder}/system-privileges", Privileges(true)), HttpStatusCode.OK);
        var plain = _app.AsUser(Holder);
        await Expect(await plain.PostAsJsonAsync(Departments, Dept("t08-ok")), HttpStatusCode.Created);

        // 收回後立即失效（fail closed，判斷不快取）
        await Expect(await _admin.PutAsJsonAsync($"{Base}/admin/users/{Holder}/system-privileges", Privileges(false)), HttpStatusCode.OK);
        await Expect(await plain.PostAsJsonAsync(Departments, Dept("t08-revoked")), HttpStatusCode.Forbidden);
        (await JsonOf(await plain.GetAsync($"{Base}/me"))).GetProperty("organizationAdmin").GetBoolean().Should().BeFalse();
    }
}
