using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic.Hr1b;

/// <summary>
/// 本部門範圍、記錄主體與寫入範圍檢查（HRM 設計 §8，H-07、H-08）：T-HR09、T-HR11、T-HR13。
/// 用自建的「客戶」（使用者欄位負責人）與「報價」（參照客戶）兩個模組，不依賴積木包；雙跑：範圍述詞走 SQL。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class SubjectScopeTests : IDisposable
{
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public SubjectScopeTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private sealed record World(string Customer, string CustomerTitle, long OwnerId, string Owner,
        string Quote, string QuoteTitle, long RefId, string Ref);

    private static async Task Expect(HttpResponseMessage res, HttpStatusCode status) =>
        res.StatusCode.Should().Be(status, await res.Content.ReadAsStringAsync());

    private void WithDb(Action<DynamicDbContext> act)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        act(db);
        db.SaveForTests();
    }

    /// <summary>使用者所屬的每個群組對模組都設同一個範圍（別的群組的「全部」會放寬範圍）。</summary>
    private void ScopeFor(string user, string moduleKey, DataScope scope) => WithDb(db =>
    {
        var m = db.Set<Module>().Single(x => x.Key == moduleKey);
        foreach (var groupId in db.Set<UserGroupMapping>().Where(x => x.UserId == user).Select(x => x.GroupId).ToList())
        {
            var existing = db.Set<ModuleDataScope>().SingleOrDefault(x => x.ModuleId == m.Id && x.GroupId == groupId);
            if (existing is null) db.Set<ModuleDataScope>().Add(new ModuleDataScope { ModuleId = m.Id, GroupId = groupId, Scope = scope });
            else existing.Scope = scope;
        }
    });

    private async Task<World> BuildAsync()
    {
        var customer = await CreateModule(_admin);
        var customerTitle = await TitleKey(_admin, customer);
        var owner = await AddField(_admin, customer, "user");
        var quote = await CreateModule(_admin);
        var quoteTitle = await TitleKey(_admin, quote);
        var reference = await AddField(_admin, quote, "reference", new { refTarget = new { kind = "module", key = customer } });
        await Activate(_admin, customer);
        await Activate(_admin, quote);
        _app.GrantBusinessGroups(customer);
        _app.GrantBusinessGroups(quote);
        return new World(customer, customerTitle, owner.Id, owner.Key, quote, quoteTitle, reference.Id, reference.Key);
    }

    private static Task<HttpResponseMessage> PutSubject(HttpClient c, string module, long? person, long? department = null) =>
        c.PutAsJsonAsync($"{Base}/modules/{module}/subject", new { personFieldId = person, departmentFieldId = department });

    private async Task<long> CreateAsync(HttpClient c, string module, Dictionary<string, object> values)
    {
        var res = await c.PostAsJsonAsync($"{Base}/modules/{module}/records", new { values });
        await Expect(res, HttpStatusCode.Created);
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    private static async Task<List<string>> TitlesAsync(HttpClient c, string module)
    {
        var res = await JsonOf(await c.GetAsync($"{Base}/modules/{module}/records/light?size=100"));
        return res.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("title").GetString()!).ToList();
    }

    private static string Q(object filter) => Uri.EscapeDataString(JsonSerializer.Serialize(filter));

    private static async Task<List<string>> PagedTitlesAsync(HttpClient c, string module, string title, string query)
    {
        var res = await c.GetAsync($"{Base}/modules/{module}/records/paged?currentPage=1&pagesSize=50&{query}");
        await Expect(res, HttpStatusCode.OK);
        return (await JsonOf(res)).GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("values").GetProperty(title).GetString()!).ToList();
    }

    [Fact]
    public async Task THR14_IsMeView_MineOnly_UserActiveFilter()
    {
        var customer = await CreateModule(_admin);
        var cTitle = await TitleKey(_admin, customer);
        var owner = await AddField(_admin, customer, "user", new { isFilterable = true });
        var quote = await CreateModule(_admin);
        var qTitle = await TitleKey(_admin, quote);
        var reference = await AddField(_admin, quote, "reference", new { refTarget = new { kind = "module", key = customer } });
        await Activate(_admin, customer);
        await Activate(_admin, quote);
        _app.GrantBusinessGroups(customer);
        _app.GrantBusinessGroups(quote);
        await Expect(await PutSubject(_admin, customer, owner.Id), HttpStatusCode.OK);
        await Expect(await PutSubject(_admin, quote, reference.Id), HttpStatusCode.OK);

        var a = await CreateAsync(_admin, customer, new() { [cTitle] = "客戶甲", [owner.Key] = "sales01" });
        var b = await CreateAsync(_admin, customer, new() { [cTitle] = "客戶乙", [owner.Key] = "sales03" });
        await CreateAsync(_admin, customer, new() { [cTitle] = "客戶丙", [owner.Key] = "maint01" });
        await CreateAsync(_admin, quote, new() { [qTitle] = "甲的報價", [reference.Key] = a.ToString() });
        await CreateAsync(_admin, quote, new() { [qTitle] = "乙的報價", [reference.Key] = b.ToString() });
        WithDb(db => db.Set<AppUser>().Single(u => u.UserId == "maint01").IsActive = false);
        var sales01 = _app.AsUser("sales01");

        // 我的客戶：檢視存原始的 isMe，每次查詢依讀者改寫
        var isMe = new { field = owner.Id, op = "isMe" };
        var view = await sales01.PostAsJsonAsync($"{Base}/modules/{customer}/views", new
        {
            name = new Dictionary<string, string> { ["zh-TW"] = "我的客戶" }, shared = false, columns = new[] { owner.Id },
            filter = isMe, sort = Array.Empty<object>(), isDefault = false,
        });
        await Expect(view, HttpStatusCode.Created);
        (await JsonOf(view)).GetProperty("filter").GetProperty("op").GetString().Should().Be("isMe");
        (await PagedTitlesAsync(sales01, customer, cTitle, "filter=" + Q(isMe))).Should().BeEquivalentTo(["客戶甲"]);
        (await PagedTitlesAsync(_app.AsUser("sales03"), customer, cTitle, "filter=" + Q(isMe))).Should().BeEquivalentTo(["客戶乙"]);

        // 負責人帳號已停用：userActive = false
        (await PagedTitlesAsync(_admin, customer, cTitle, "filter=" + Q(new { field = owner.Id, op = "userActive", value = false })))
            .Should().BeEquivalentTo(["客戶丙"]);
        (await PagedTitlesAsync(_admin, customer, cTitle, "filter=" + Q(new { field = owner.Id, op = "userActive", value = true })))
            .Should().BeEquivalentTo(["客戶甲", "客戶乙"]);

        // 我的訂單：只看我負責的，不論群組範圍（sales01 的群組範圍是全部）
        (await PagedTitlesAsync(sales01, quote, qTitle, "")).Should().BeEquivalentTo(["甲的報價", "乙的報價"]);
        (await PagedTitlesAsync(sales01, quote, qTitle, "mineOnly=true")).Should().BeEquivalentTo(["甲的報價"]);
        var mine = await sales01.PostAsJsonAsync($"{Base}/modules/{quote}/views", new
        {
            name = new Dictionary<string, string> { ["zh-TW"] = "我的訂單" }, shared = false, columns = new[] { reference.Id },
            filter = (object?)null, sort = Array.Empty<object>(), isDefault = false, mineOnly = true,
        });
        await Expect(mine, HttpStatusCode.Created);
        var mineBody = await JsonOf(mine);
        var mineId = mineBody.GetProperty("id").GetInt64();
        mineBody.GetProperty("mineOnly").GetBoolean().Should().BeTrue();
        // 修改時沒送 mineOnly 維持原值
        await Expect(await sales01.PutAsJsonAsync($"{Base}/views/{mineId}", new
        {
            name = new Dictionary<string, string> { ["zh-TW"] = "我的訂單" }, columns = new[] { reference.Id },
            filter = (object?)null, sort = Array.Empty<object>(), isDefault = false,
        }), HttpStatusCode.OK);
        var views = await JsonOf(await sales01.GetAsync($"{Base}/modules/{quote}/views"));
        views.EnumerateArray().Single(v => v.GetProperty("id").GetInt64() == mineId).GetProperty("mineOnly").GetBoolean().Should().BeTrue();
        // 主體不在的模組：只看我負責的等於全部看不到（本人範圍沒有依據時是空集合）
        (await PagedTitlesAsync(_admin, quote, qTitle, "mineOnly=true")).Should().BeEmpty();

        // 報表篩選：isMe 依執行的讀者
        var preview = await sales01.PostAsJsonAsync($"{Base}/reports/preview", new Dictionary<string, object?>
        {
            ["version"] = 1, ["mainModuleKey"] = customer, ["child"] = null,
            ["columns"] = new object[] { new { source = "main", fieldId = owner.Id, viaFieldId = (long?)null } },
            ["groups"] = Array.Empty<object>(), ["measures"] = Array.Empty<object>(),
            ["filters"] = new object[] { new { field = new { source = "main", fieldId = owner.Id, viaFieldId = (long?)null }, op = "isMe", value = (object?)null } },
            ["primaryDateField"] = null, ["dateRange"] = null, ["sort"] = Array.Empty<object>(), ["viz"] = "table",
        });
        await Expect(preview, HttpStatusCode.OK);
        var result = await JsonOf(preview);
        result.GetProperty("detailTotal").GetInt32().Should().Be(1, result.GetRawText());
        result.GetProperty("detailRows")[0][0].GetString().Should().Be("業務一");
    }

    [Fact]
    public async Task THR14_Board_MineOnly_SavedViewAndAdHoc()
    {
        var customer = await CreateModule(_admin);
        var cTitle = await TitleKey(_admin, customer);
        var owner = await AddField(_admin, customer, "user", new { isFilterable = true });
        await Activate(_admin, customer);
        _app.GrantBusinessGroups(customer);
        await Expect(await PutSubject(_admin, customer, owner.Id), HttpStatusCode.OK);
        await CreateAsync(_admin, customer, new() { [cTitle] = "客戶甲", [owner.Key] = "sales01" });
        await CreateAsync(_admin, customer, new() { [cTitle] = "客戶乙", [owner.Key] = "sales03" });
        var sales01 = _app.AsUser("sales01");
        var config = new { version = 1, groupBy = owner.Id };

        async Task<int> CardTotal(object body)
        {
            var res = await sales01.PostAsJsonAsync($"{Base}/modules/{customer}/board", body);
            await Expect(res, HttpStatusCode.OK);
            return (await JsonOf(res)).GetProperty("columns").EnumerateArray().Sum(c => c.GetProperty("total").GetInt32());
        }

        (await CardTotal(new { config })).Should().Be(2);
        // 臨時看板帶 mineOnly：只剩自己負責的
        (await CardTotal(new { config, mineOnly = true })).Should().Be(1);
        // 已存的「只看我負責的」看板：用 viewId 查詢就生效
        var view = await sales01.PostAsJsonAsync($"{Base}/modules/{customer}/views", new
        {
            name = new Dictionary<string, string> { ["zh-TW"] = "我的客戶看板" }, shared = false, columns = Array.Empty<long>(),
            filter = (object?)null, sort = Array.Empty<object>(), isDefault = false, mineOnly = true, display = "board", config,
        });
        await Expect(view, HttpStatusCode.Created);
        var viewId = (await JsonOf(view)).GetProperty("id").GetInt64();
        (await CardTotal(new { viewId })).Should().Be(1);
    }

    [Fact]
    public async Task THR14_ViewerOperators_RejectedOutsideListFilters()
    {
        var customer = await CreateModule(_admin);
        var owner = await AddField(_admin, customer, "user", new { isFilterable = true });
        await Activate(_admin, customer);
        // 規則沒有讀者：不收（fail closed）
        var res = await _admin.PutAsJsonAsync($"{Base}/modules/{customer}/rules", new
        {
            rules = new object[]
            {
                new
                {
                    kind = "validation", targets = new[] { $"field:{owner.Id}" }, active = true,
                    message = new Dictionary<string, string> { ["zh-TW"] = "只能是我" },
                    condition = new { field = owner.Id, op = "isMe" }
                }
            }
        });
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task THR13_OnlyPermissionAdminChangesSubject_Audited_ReferencedFieldLocked()
    {
        var w = await BuildAsync();
        WithDb(db =>
        {
            db.Set<UserProgramPrivilege>().Add(new UserProgramPrivilege
                { UserId = "designer01", ProgramCode = SystemProgramCodes.Designer, CanRead = true, CanAdd = true, CanEdit = true, CanDelete = true });
            db.Set<UserProgramPrivilege>().Add(new UserProgramPrivilege
                { UserId = "ops01", ProgramCode = SystemProgramCodes.PermissionAdmin, CanRead = true, CanEdit = true });
        });

        // 只有設計器權限：403；看得到（模組回應帶目前的主體欄位）
        var denied = await PutSubject(_app.AsUser("designer01"), w.Customer, w.OwnerId);
        await Expect(denied, HttpStatusCode.Forbidden);
        (await JsonOf(denied)).GetProperty("code").GetString().Should().Be("permissionAdminRequired");

        // 欄位不合法：文字欄位、還沒有主體的模組經參照
        var titleId = long.Parse(w.CustomerTitle["f_".Length..]);
        var badType = await PutSubject(_admin, w.Customer, titleId);
        await Expect(badType, HttpStatusCode.BadRequest);
        (await JsonOf(badType)).GetProperty("code").GetString().Should().Be("dynamic.subject.invalidField");
        var noVia = await PutSubject(_admin, w.Quote, w.RefId);
        await Expect(noVia, HttpStatusCode.BadRequest);
        (await JsonOf(noVia)).GetProperty("code").GetString().Should().Be("dynamic.subject.invalidField");
        await Expect(await PutSubject(_admin, w.Customer, null, w.OwnerId), HttpStatusCode.BadRequest);

        // 權限設定持有者：成功並記稽核；之後報價可以經參照
        await Expect(await PutSubject(_app.AsUser("ops01"), w.Customer, w.OwnerId), HttpStatusCode.OK);
        await Expect(await PutSubject(_admin, w.Quote, w.RefId), HttpStatusCode.OK);
        var detail = await JsonOf(await _app.AsUser("designer01").GetAsync($"{Base}/modules/{w.Quote}"));
        detail.GetProperty("subjectPersonFieldId").GetInt64().Should().Be(w.RefId);
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            var rows = await db.Set<AuditLogEntry>().AsNoTracking().Where(a => a.Action == "permission.subject").ToListAsync();
            rows.Should().HaveCount(2);
            rows.Should().Contain(a => a.ActorUserId == "ops01" && a.Result == AuditResult.Success);
        }

        // 報價經參照依賴客戶的主體：客戶清掉主體人員 400
        await Expect(await PutSubject(_admin, w.Customer, null), HttpStatusCode.BadRequest);

        // 主體引用的欄位不能停用（409）；清掉主體後可以
        var disable = await _admin.PutAsJsonAsync($"{Base}/fields/{w.OwnerId}/status", new { status = "inactive" });
        await Expect(disable, HttpStatusCode.Conflict);
        (await JsonOf(disable)).GetProperty("code").GetString().Should().Be("dynamic.subject.fieldInUse");
        var disableRef = await _admin.PutAsJsonAsync($"{Base}/fields/{w.RefId}/status", new { status = "inactive" });
        await Expect(disableRef, HttpStatusCode.Conflict);
        await Expect(await PutSubject(_admin, w.Quote, null), HttpStatusCode.OK);
        await Expect(await _admin.PutAsJsonAsync($"{Base}/fields/{w.RefId}/status", new { status = "inactive" }), HttpStatusCode.OK);
    }

    [Fact]
    public async Task THR13_DeleteBlockedBySubject()
    {
        var w = await BuildAsync();
        await Expect(await PutSubject(_admin, w.Customer, w.OwnerId), HttpStatusCode.OK);
        // 直接把欄位標成停用（模擬存量資料），刪除仍要被主體擋下
        WithDb(db => db.Set<Field>().Single(f => f.Id == w.OwnerId).Status = FieldStatus.Inactive);
        var check = await JsonOf(await _admin.GetAsync($"{Base}/fields/{w.OwnerId}/delete-check"));
        check.GetProperty("blockers").EnumerateArray().Select(b => b.GetProperty("kind").GetString()).Should().Contain("subject");
    }

    [Fact]
    public async Task THR11_SubjectViaCustomerOwner_ReadAndWriteScope()
    {
        var w = await BuildAsync();
        await Expect(await PutSubject(_admin, w.Customer, w.OwnerId), HttpStatusCode.OK);
        await Expect(await PutSubject(_admin, w.Quote, w.RefId), HttpStatusCode.OK);
        ScopeFor("sales01", w.Quote, DataScope.Own);

        var a = await CreateAsync(_admin, w.Customer, new() { [w.CustomerTitle] = "客戶甲", [w.Owner] = "sales01" });
        var b = await CreateAsync(_admin, w.Customer, new() { [w.CustomerTitle] = "客戶乙", [w.Owner] = "sales03" });
        var sales01 = _app.AsUser("sales01");

        // 自己負責的客戶：成功；別人的客戶：400 指向客戶欄位
        await CreateAsync(sales01, w.Quote, new() { [w.QuoteTitle] = "甲的報價", [w.Ref] = a.ToString() });
        var outOfScope = await sales01.PostAsJsonAsync($"{Base}/modules/{w.Quote}/records",
            new { values = new Dictionary<string, object> { [w.QuoteTitle] = "乙的報價", [w.Ref] = b.ToString() } });
        await Expect(outOfScope, HttpStatusCode.BadRequest);
        var body = await JsonOf(outOfScope);
        body.GetProperty("code").GetString().Should().Be("dynamic.scope.outOfScope");
        body.GetProperty("errors").TryGetProperty(w.Ref, out _).Should().BeTrue(body.GetRawText());
        (await TitlesAsync(_admin, w.Quote)).Should().NotContain("乙的報價");

        // 助理（全部）替乙建：sales01 看不到；乙的負責人改成 sales01 後看得到
        await CreateAsync(_admin, w.Quote, new() { [w.QuoteTitle] = "助理代建", [w.Ref] = b.ToString() });
        (await TitlesAsync(sales01, w.Quote)).Should().BeEquivalentTo(["甲的報價"]);
        var rec = await JsonOf(await _admin.GetAsync($"{Base}/records/{b}"));
        await Expect(await _admin.PutAsJsonAsync($"{Base}/records/{b}", new
        {
            values = new Dictionary<string, object> { [w.Owner] = "sales01" }, rowVersion = rec.GetProperty("rowVersion").GetString(),
        }), HttpStatusCode.OK);
        (await TitlesAsync(sales01, w.Quote)).Should().BeEquivalentTo(["甲的報價", "助理代建"]);
    }

    [Fact]
    public async Task THR11_UpdateMovingOutOfScope_Rejected_SystemAdminUnaffected_NoSubjectUnaffected()
    {
        var w = await BuildAsync();
        await Expect(await PutSubject(_admin, w.Customer, w.OwnerId), HttpStatusCode.OK);
        ScopeFor("sales01", w.Customer, DataScope.Own);
        var sales01 = _app.AsUser("sales01");

        // 業務不能把自己的客戶轉給同事（改完就不在自己範圍內）
        var mine = await CreateAsync(sales01, w.Customer, new() { [w.CustomerTitle] = "我的客戶", [w.Owner] = "sales01" });
        var rec = await JsonOf(await sales01.GetAsync($"{Base}/records/{mine}"));
        var moved = await sales01.PutAsJsonAsync($"{Base}/records/{mine}", new
        {
            values = new Dictionary<string, object> { [w.Owner] = "sales03" }, rowVersion = rec.GetProperty("rowVersion").GetString(),
        });
        await Expect(moved, HttpStatusCode.BadRequest);
        (await JsonOf(moved)).GetProperty("code").GetString().Should().Be("dynamic.scope.outOfScope");
        (await JsonOf(await _admin.GetAsync($"{Base}/records/{mine}"))).GetProperty("values").GetProperty(w.Owner).GetString().Should().Be("sales01");

        // 主管（全部）可以轉
        await Expect(await _admin.PutAsJsonAsync($"{Base}/records/{mine}", new
        {
            values = new Dictionary<string, object> { [w.Owner] = "sales03" }, rowVersion = rec.GetProperty("rowVersion").GetString(),
        }), HttpStatusCode.OK);

        // 沒宣告主體的模組：建立者永遠是自己，不受影響
        ScopeFor("sales01", w.Quote, DataScope.Own);
        await CreateAsync(sales01, w.Quote, new() { [w.QuoteTitle] = "沒有主體" });
    }

    [Fact]
    public async Task THR09_DepartmentScope_MembersAndManagedDepartments_TreeExpands()
    {
        long exec = 0, sales = 0, prod = 0;
        WithDb(db =>
        {
            var e = new Department { Code = "t09-exec", NameI18n = new(), ManagerUserId = "manager01" };
            db.Set<Department>().Add(e);
            db.SaveChanges();
            var s = new Department { Code = "t09-sales", NameI18n = new(), ParentId = e.Id, ManagerUserId = "manager01" };
            var p = new Department { Code = "t09-prod", NameI18n = new(), ParentId = e.Id, ManagerUserId = "planner01" };
            db.Set<Department>().AddRange(s, p);
            db.SaveChanges();
            (exec, sales, prod) = (e.Id, s.Id, p.Id);
            db.Set<UserDepartment>().AddRange(
                new UserDepartment { UserId = "manager01", DepartmentId = e.Id },
                new UserDepartment { UserId = "sales01", DepartmentId = s.Id },
                new UserDepartment { UserId = "sales02", DepartmentId = s.Id },
                new UserDepartment { UserId = "planner01", DepartmentId = p.Id });
        });
        var module = await CreateModule(_admin);
        var title = await TitleKey(_admin, module);
        await Activate(_admin, module);
        _app.GrantBusinessGroups(module);
        foreach (var u in new[] { "sales01", "sales02", "manager01", "planner01" }) ScopeFor(u, module, DataScope.Department);

        await CreateAsync(_app.AsUser("sales01"), module, new() { [title] = "業務一" });
        await CreateAsync(_app.AsUser("sales02"), module, new() { [title] = "業務二" });
        await CreateAsync(_app.AsUser("manager01"), module, new() { [title] = "總經理" });
        await CreateAsync(_app.AsUser("planner01"), module, new() { [title] = "生產" });

        (await TitlesAsync(_app.AsUser("sales02"), module)).Should().BeEquivalentTo(["業務一", "業務二"]);
        (await TitlesAsync(_app.AsUser("manager01"), module)).Should().BeEquivalentTo(["業務一", "業務二", "總經理"]);

        // 本部門含下級：總經理室是樹根，manager01 看得到全部
        foreach (var u in new[] { "sales01", "sales02", "manager01", "planner01" }) ScopeFor(u, module, DataScope.DepartmentTree);
        (await TitlesAsync(_app.AsUser("manager01"), module)).Should().BeEquivalentTo(["業務一", "業務二", "總經理", "生產"]);
        (await TitlesAsync(_app.AsUser("sales02"), module)).Should().BeEquivalentTo(["業務一", "業務二"]);
        _ = (exec, sales, prod);
    }
}
