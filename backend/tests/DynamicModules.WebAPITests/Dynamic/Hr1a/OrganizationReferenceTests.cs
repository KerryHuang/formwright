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

    /// <summary>
    /// 審查 r2 P1：參照欄位停用後，記錄再存檔會把它從索引拿掉；刪除守衛要照保存值算，表頭與明細都不能因此放行刪除。
    /// </summary>
    [Fact]
    public async Task THR06_DeleteGuard_CountsReferencesInInactiveFields_HeaderAndDetail()
    {
        var headDept = await CreateDeptAsync("t06-inact-head");
        var lineDept = await CreateDeptAsync("t06-inact-line");

        var head = await CreateModule(_admin);
        var headTitle = await TitleKey(_admin, head);
        var headRef = await AddField(_admin, head, "reference", new { refTarget = new { kind = "entity", key = "department" } });
        var line = await CreateModule(_admin);
        var lineTitle = await TitleKey(_admin, line);
        await AddField(_admin, line, "reference", new { refTarget = new { kind = "module", key = head }, relation = "detail" });
        var lineRef = await AddField(_admin, line, "reference", new { refTarget = new { kind = "entity", key = "department" } });
        await Activate(_admin, head);
        await Activate(_admin, line);

        var created = await _admin.PostAsJsonAsync($"{Base}/modules/{head}/records", new
        {
            values = new Dictionary<string, object> { [headTitle] = "表頭", [headRef.Key] = headDept.ToString() },
            details = new Dictionary<string, object[]>
            {
                [line] = [new { values = new Dictionary<string, object> { [lineTitle] = "明細", [lineRef.Key] = lineDept.ToString() } }],
            },
        });
        await Expect(created, HttpStatusCode.Created);
        var body = await JsonOf(created);
        var recordId = body.GetProperty("id").GetInt64();
        var lineRow = body.GetProperty("details").GetProperty(line)[0];

        // 兩個部門參照欄位都停用，再改表頭與明細的其他欄位存檔（記錄被重新索引）
        await Expect(await _admin.PutAsJsonAsync($"{Base}/fields/{headRef.Id}/status", new { status = "inactive" }), HttpStatusCode.OK);
        await Expect(await _admin.PutAsJsonAsync($"{Base}/fields/{lineRef.Id}/status", new { status = "inactive" }), HttpStatusCode.OK);
        await Expect(await _admin.PutAsJsonAsync($"{Base}/records/{recordId}", new
        {
            values = new Dictionary<string, object> { [headTitle] = "表頭（改）" },
            rowVersion = body.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object[]>
            {
                [line] = [new
                {
                    id = lineRow.GetProperty("id").GetInt64(), rowVersion = lineRow.GetProperty("rowVersion").GetString(),
                    values = new Dictionary<string, object> { [lineTitle] = "明細（改）" },
                }],
            },
        }), HttpStatusCode.OK);

        // 保存值仍引用這兩個部門：刪除照擋
        var blockedHead = await _admin.DeleteAsync($"{Departments}/{headDept}");
        await Expect(blockedHead, HttpStatusCode.Conflict);
        (await JsonOf(blockedHead)).GetProperty("total").GetInt32().Should().Be(1);
        var blockedLine = await _admin.DeleteAsync($"{Departments}/{lineDept}");
        await Expect(blockedLine, HttpStatusCode.Conflict);
        var lineUsage = (await JsonOf(blockedLine)).GetProperty("references").EnumerateArray().Single();
        lineUsage.GetProperty("moduleKey").GetString().Should().Be(line);
        lineUsage.GetProperty("count").GetInt32().Should().Be(1);
    }

    /// <summary>
    /// 審查 r2 P1：409 只列呼叫者看得到的引用。組織管理持有者沒有讀取權、記錄在資料範圍外、參照欄位被隱藏的模組，
    /// 不列模組、不給筆數、total 不含；改說「還有你沒有權限查看的引用」。擋不擋照全部引用算；系統管理員看得到全部。
    /// </summary>
    [Fact]
    public async Task THR06_DeleteBlocked_HidesReferencesTheCallerCannotRead()
    {
        const string holder = "hr-t06-holder";
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            db.Set<AppUser>().Add(new AppUser { UserId = holder, DisplayName = "人資測試" });
            db.SaveChanges();
        }
        await Expect(await _admin.PutAsJsonAsync($"{Base}/admin/users/{holder}/system-privileges", new
        {
            designer = new { read = false, add = false, edit = false, delete = false }, permissionAdmin = false, organizationAdmin = true,
        }), HttpStatusCode.OK);
        var groupRes = await _admin.PostAsJsonAsync($"{Base}/admin/groups", new { name = "人資檢視", locale = "zh-TW" });
        await Expect(groupRes, HttpStatusCode.Created);
        var group = (await JsonOf(groupRes)).GetProperty("id").GetInt64();
        await Expect(await _admin.PutAsJsonAsync($"{Base}/admin/groups/{group}/members", new { userIds = new[] { holder } }), HttpStatusCode.OK);

        var shared = await CreateDeptAsync("t06-hide-shared");
        var secret = await CreateDeptAsync("t06-hide-secret");

        async Task<(string Module, (long Id, string Key, long BlockId) Ref)> ReferencingModuleAsync(string name, params long[] depts)
        {
            var key = NewKey();
            await Expect(await _admin.PostAsJsonAsync($"{Base}/modules",
                new { key, name = new Dictionary<string, string> { ["zh-TW"] = name } }), HttpStatusCode.Created);
            var title = await TitleKey(_admin, key);
            var field = await AddField(_admin, key, "reference", new { refTarget = new { kind = "entity", key = "department" } });
            await Activate(_admin, key);
            foreach (var d in depts)
                await Expect(await _admin.PostAsJsonAsync($"{Base}/modules/{key}/records",
                    new { values = new Dictionary<string, object> { [title] = "引用", [field.Key] = d.ToString() } }), HttpStatusCode.Created);
            return (key, field);
        }

        async Task GrantReadAsync(string module, string scope, long? hiddenField = null) =>
            await Expect(await _admin.PutAsJsonAsync($"{Base}/modules/{module}/permissions", new
            {
                groups = new[] { new { groupId = group, privileges = new { read = true, add = false, edit = false, delete = false, printExport = false, pricing = false, approve = false }, scope } },
                users = Array.Empty<object>(),
                fields = hiddenField is { } f ? new object[] { new { fieldId = f, groupId = group, access = "hidden" } } : [],
                options = Array.Empty<object>(),
            }), HttpStatusCode.OK);

        var (seen, _) = await ReferencingModuleAsync("看得到的模組", shared);
        await GrantReadAsync(seen, "all");
        await ReferencingModuleAsync("沒有讀取權的模組", shared, shared, secret);
        var (own, _) = await ReferencingModuleAsync("只看自己的模組", shared);
        await GrantReadAsync(own, "own");
        var (masked, maskedRef) = await ReferencingModuleAsync("欄位隱藏的模組", shared);
        await GrantReadAsync(masked, "all", maskedRef.Id);

        var hr = _app.AsUser(holder);
        var partly = await hr.DeleteAsync($"{Departments}/{shared}");
        await Expect(partly, HttpStatusCode.Conflict);
        var body = await JsonOf(partly);
        body.GetProperty("code").GetString().Should().Be("organization.department.referenced");
        body.GetProperty("total").GetInt32().Should().Be(1);
        body.GetProperty("hidden").GetBoolean().Should().BeTrue();
        var usage = body.GetProperty("references").EnumerateArray().Single();
        usage.GetProperty("moduleKey").GetString().Should().Be(seen);
        usage.GetProperty("count").GetInt32().Should().Be(1);
        var message = body.GetProperty("message").GetString()!;
        message.Should().Contain("看得到的模組").And.Contain("還有你沒有權限查看的引用")
            .And.NotContain("沒有讀取權的模組").And.NotContain("只看自己的模組").And.NotContain("欄位隱藏的模組").And.NotContain("5");

        // 全部看不到：不列模組、不給數字
        var hidden = await hr.DeleteAsync($"{Departments}/{secret}");
        await Expect(hidden, HttpStatusCode.Conflict);
        var hiddenBody = await JsonOf(hidden);
        hiddenBody.GetProperty("references").GetArrayLength().Should().Be(0);
        hiddenBody.GetProperty("total").GetInt32().Should().Be(0);
        hiddenBody.GetProperty("hidden").GetBoolean().Should().BeTrue();
        hiddenBody.GetProperty("message").GetString().Should().Be("部門還有你沒有權限查看的引用，不能刪除");

        // 系統管理員看得到全部：5 筆、4 個模組、沒有隱藏
        var all = await JsonOf(await _admin.DeleteAsync($"{Departments}/{shared}"));
        all.GetProperty("total").GetInt32().Should().Be(5);
        all.GetProperty("hidden").GetBoolean().Should().BeFalse();
        all.GetProperty("references").GetArrayLength().Should().Be(4);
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
