using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic.Hr1a;

/// <summary>
/// T-HR06 部門參照與刪除守衛（HRM 設計 §7.1，H-04）：部門、班別是核心 entity 參照提供者；候選只列啟用中的（部門帶樹狀深度）；
/// 選停用部門 400、已存的停用值照常顯示並標停用、值沒變的存檔不擋；值寫進 RecordIndex.RefKey；被引用時刪除回 409 並列模組與筆數。
/// 雙跑：引用計數與索引走 repository。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class OrganizationReferenceTests : IDisposable
{
    private const string Departments = Base + "/departments";
    private const string Schedules = Base + "/work-calendar/schedules";
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public OrganizationReferenceTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private static object Dept(string code, long? parentId = null, bool active = true) => new
    {
        code, name = new Dictionary<string, string> { ["zh-TW"] = code }, parentId, managerUserId = (string?)null, sortOrder = 0, active,
    };

    private static object Schedule(string code) => new
    {
        code, name = new Dictionary<string, string> { ["zh-TW"] = code }, start = "08:00", end = "17:00",
        breaks = new[] { new { start = "12:00", end = "13:00" } },
        weekPattern = new[] { "work", "work", "work", "work", "work", "rest", "off" }, isDefault = false, active = true, sortOrder = 1,
    };

    private static async Task Expect(HttpResponseMessage res, HttpStatusCode status) =>
        res.StatusCode.Should().Be(status, await res.Content.ReadAsStringAsync());

    private async Task<long> CreateDeptAsync(string code, long? parentId = null, bool active = true)
    {
        var res = await _admin.PostAsJsonAsync(Departments, Dept(code, parentId, active));
        await Expect(res, HttpStatusCode.Created);
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    private async Task<string> RefKeyAsync(long recordId, long fieldId)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        return (await db.Set<RecordIndex>().AsNoTracking().SingleAsync(x => x.RecordId == recordId && x.FieldId == fieldId)).RefKey!;
    }

    [Fact]
    public async Task THR06_DepartmentReference_InactiveRejected_IndexedByRefKey_DeleteBlockedWithModuleCounts()
    {
        var root = await CreateDeptAsync("t06-root");
        var child = await CreateDeptAsync("t06-child", root);
        var closed = await CreateDeptAsync("t06-closed", root, active: false);

        // 候選：只列啟用中的，下級帶深度（挑選器縮排）
        var entities = await JsonOf(await _admin.GetAsync($"{Base}/entities"));
        entities.EnumerateArray().Select(e => e.GetProperty("key").GetString()).Should().Contain(["department", "workSchedule"]);
        var light = await JsonOf(await _admin.GetAsync($"{Base}/entities/department/light?keyword=t06&page=1&size=50"));
        var items = light.GetProperty("items").EnumerateArray().ToList();
        items.Select(i => i.GetProperty("key").GetString()).Should().Equal(root.ToString(), child.ToString());
        items.Single(i => i.GetProperty("key").GetString() == child.ToString()).GetProperty("depth").GetInt32().Should().Be(1);
        items.Single(i => i.GetProperty("key").GetString() == root.ToString()).GetProperty("depth").GetInt32().Should().Be(0);

        var module = await CreateModule(_admin);
        var title = await TitleKey(_admin, module);
        var dept = await AddField(_admin, module, "reference", new { refTarget = new { kind = "entity", key = "department" } });
        await Activate(_admin, module);

        // 選停用部門 400；選啟用部門成功、索引 RefKey 是部門 Id
        await Expect(await _admin.PostAsJsonAsync($"{Base}/modules/{module}/records",
            new { values = new Dictionary<string, object> { [title] = "停用", [dept.Key] = closed.ToString() } }), HttpStatusCode.BadRequest);
        var created = await _admin.PostAsJsonAsync($"{Base}/modules/{module}/records",
            new { values = new Dictionary<string, object> { [title] = "報修一", [dept.Key] = child.ToString() } });
        await Expect(created, HttpStatusCode.Created);
        var recordId = (await JsonOf(created)).GetProperty("id").GetInt64();
        (await RefKeyAsync(recordId, dept.Id)).Should().Be(child.ToString());

        // 部門停用後：已存的值照常顯示並標停用；值沒變的存檔不擋，改成別的停用部門擋
        await Expect(await _admin.PutAsJsonAsync($"{Departments}/{child}", Dept("t06-child", root, active: false)), HttpStatusCode.OK);
        var rec = await JsonOf(await _admin.GetAsync($"{Base}/records/{recordId}"));
        var info = rec.GetProperty("references").GetProperty(dept.Key);
        info.GetProperty("state").GetString().Should().Be("ok");
        info.GetProperty("title").GetString().Should().Contain("t06-child");
        info.GetProperty("inactive").GetBoolean().Should().BeTrue();
        var kept = await _admin.PutAsJsonAsync($"{Base}/records/{recordId}", new
        {
            values = new Dictionary<string, object> { [title] = "報修一（改）", [dept.Key] = child.ToString() }, rowVersion = rec.GetProperty("rowVersion").GetString(),
        });
        await Expect(kept, HttpStatusCode.OK);
        var after = await JsonOf(await _admin.GetAsync($"{Base}/records/{recordId}"));
        await Expect(await _admin.PutAsJsonAsync($"{Base}/records/{recordId}", new
        {
            values = new Dictionary<string, object> { [dept.Key] = closed.ToString() }, rowVersion = after.GetProperty("rowVersion").GetString(),
        }), HttpStatusCode.BadRequest);

        // 刪除被引用的部門：409，列出模組與筆數；沒被引用的照常能刪
        var blocked = await _admin.DeleteAsync($"{Departments}/{child}");
        await Expect(blocked, HttpStatusCode.Conflict);
        var body = await JsonOf(blocked);
        body.GetProperty("code").GetString().Should().Be("organization.department.referenced");
        body.GetProperty("total").GetInt32().Should().Be(1);
        var usage = body.GetProperty("references").EnumerateArray().Single();
        usage.GetProperty("moduleKey").GetString().Should().Be(module);
        usage.GetProperty("count").GetInt32().Should().Be(1);
        body.GetProperty("message").GetString().Should().Contain("1").And.Contain("測試模組");
        await Expect(await _admin.DeleteAsync($"{Departments}/{closed}"), HttpStatusCode.OK);

        // 記錄刪除後不再算引用
        var latest = await JsonOf(await _admin.GetAsync($"{Base}/records/{recordId}"));
        await Expect(await _admin.DeleteAsync($"{Base}/records/{recordId}?rowVersion={latest.GetProperty("rowVersion").GetString()}"), HttpStatusCode.OK);
        await Expect(await _admin.DeleteAsync($"{Departments}/{child}"), HttpStatusCode.OK);
    }

    [Fact]
    public async Task THR06_WorkScheduleReference_DeleteBlockedWhenReferenced()
    {
        var res = await _admin.PostAsJsonAsync(Schedules, Schedule("t06-shift"));
        await Expect(res, HttpStatusCode.Created);
        var shift = (await JsonOf(res)).GetProperty("id").GetInt64();

        var module = await CreateModule(_admin);
        var title = await TitleKey(_admin, module);
        var field = await AddField(_admin, module, "reference", new { refTarget = new { kind = "entity", key = "workSchedule" } });
        await Activate(_admin, module);
        await Expect(await _admin.PostAsJsonAsync($"{Base}/modules/{module}/records",
            new { values = new Dictionary<string, object> { [title] = "排班", [field.Key] = shift.ToString() } }), HttpStatusCode.Created);

        var blocked = await _admin.DeleteAsync($"{Schedules}/{shift}");
        await Expect(blocked, HttpStatusCode.Conflict);
        var body = await JsonOf(blocked);
        body.GetProperty("code").GetString().Should().Be("organization.workSchedule.referenced");
        body.GetProperty("references").EnumerateArray().Single().GetProperty("count").GetInt32().Should().Be(1);
    }
}
