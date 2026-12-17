using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Reports;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.Mcp.McpTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// #279：設計器的刪除預檢與刪除命令被擋（409）時，呼叫者看不到的引用來源（別人的私人報表、個人檢視、儀表板與個人版、讀不到模組上的共用檢視）
/// 不回名稱與 id，同種類合併成一條「你看不到的引用來源 N 個」（hidden=true、count=N），照樣擋刪；系統管理員也遮。
/// 自己的、分享給自己的照常列名稱與 id。規則同 MCP 刪除工具（mcp3 設計 D-12，<see cref="Mcp.McpDesignDeleteToolsApiTests"/>）。資料全是虛構。
/// </summary>
public sealed class SafeDeleteMaskApiTests : IDisposable
{
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public SafeDeleteMaskApiTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private void AuthDb(Action<DynamicDbContext> act)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        act(db);
        db.SaveForTests();
    }

    private async Task Deactivate(long fieldId) =>
        (await _admin.PutAsJsonAsync($"{Base}/fields/{fieldId}/status", new { status = "inactive" })).EnsureSuccessStatusCode();

    private static string LayoutSortedBy(string? sortKey) => DashboardLayout.Serialize(new DashboardLayout(
        [new DashboardCard("c1", 1, null, "bar", 0, 0, 6, 4, CardOptions.None with { SortKey = sortKey })]));

    private static List<JsonElement> Blockers(JsonElement body) => body.GetProperty("blockers").EnumerateArray().ToList();

    /// <summary>帶 id 的擋下項目的（種類, id）；不同資料表的 id 會撞號，所以連種類一起比。</summary>
    private static List<(string Kind, long Id)> Ids(JsonElement body) => Blockers(body)
        .Where(b => b.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number)
        .Select(b => (b.GetProperty("kind").GetString()!, b.GetProperty("id").GetInt64())).ToList();

    /// <summary>遮罩項目只剩種類、通用說明、筆數與 hidden：沒有 id、模組代碼、模組名稱、報表名稱。</summary>
    private static void ShouldBeMasked(JsonElement b, int count)
    {
        foreach (var prop in new[] { "id", "moduleKey", "moduleName", "reportName" })
            b.TryGetProperty(prop, out var v).Should().BeFalse($"遮罩項目不該有 {prop}：{v}");
        b.GetProperty("name").GetString().Should().Contain("你看不到的引用來源");
        b.GetProperty("hidden").GetBoolean().Should().BeTrue();
        b.GetProperty("count").GetInt32().Should().Be(count);
    }

    private sealed record Sources(long OthersReport, long OthersView, long OthersDashboard, long Assigned, long MyView, long SharedReport);

    /// <summary>
    /// 欄位 F 被這些來源引用：乙（sales01）不分享的報表、個人檢視、自己的儀表板，指派給甲乙的儀表板上只有乙的個人版引用 F；
    /// 甲（<paramref name="me"/>）自己的個人檢視、乙分享給甲所在群組的報表。
    /// </summary>
    private Sources Reference(string key, long fieldId, string me)
    {
        var moduleId = Query(_app, db => db.Set<Module>().Single(m => m.Key == key).Id);
        EnsureUser(_app, "sales01", u => (u.IsDemoAccount, u.MustChangePassword) = (false, false));
        var def = ReportDefinition.Serialize(new ReportDefinition(1, key, null, [new ReportFieldRef("main", fieldId, null)], [], [], [], null, null, [], "table"));
        Sources? s = null;
        AuthDb(db =>
        {
            var group = new PermissionGroup { Key = PermissionGroup.GeneratedKeyPrefix + Guid.NewGuid().ToString("N")[..8], NameI18n = new() };
            db.Set<PermissionGroup>().Add(group);
            db.SaveForTests();
            db.Set<UserGroupMapping>().AddRange(new UserGroupMapping { GroupId = group.Id, UserId = me }, new UserGroupMapping { GroupId = group.Id, UserId = "sales01" });
            var othersReport = new Report { OwnerUserId = "sales01", NameI18n = TestI18n.ZhOnly("乙的秘密報表"), DefinitionJson = def, RowVersion = "x" };
            var sharedReport = new Report
            {
                OwnerUserId = "sales01", NameI18n = TestI18n.ZhOnly("分享給甲的報表"), DefinitionJson = def, RowVersion = "x",
                Shares = [new ReportShare { GroupId = group.Id }],
            };
            var othersView = new ListView { ModuleId = moduleId, OwnerUserId = "sales01", NameI18n = TestI18n.ZhOnly("乙的私人檢視"), Columns = [fieldId] };
            var myView = new ListView { ModuleId = moduleId, OwnerUserId = me, NameI18n = TestI18n.ZhOnly("甲的檢視"), Columns = [fieldId] };
            var othersDashboard = new Dashboard { OwnerUserId = "sales01", NameI18n = TestI18n.ZhOnly("乙的儀表板"), LayoutJson = LayoutSortedBy($"main:{fieldId}:") };
            var assigned = new Dashboard
            {
                OwnerUserId = null, NameI18n = TestI18n.ZhOnly("甲乙共用看板"), LayoutJson = LayoutSortedBy(null),
                Assignments = [new DashboardAssignment { GroupId = group.Id }],
            };
            db.AddRange(othersReport, sharedReport, othersView, myView, othersDashboard, assigned);
            db.SaveForTests();
            db.Set<DashboardPersonalVersion>().Add(new DashboardPersonalVersion
                { DashboardId = assigned.Id, UserId = "sales01", LayoutJson = LayoutSortedBy($"main:{fieldId}:"), BaseVersion = 1 });
            s = new Sources(othersReport.Id, othersView.Id, othersDashboard.Id, assigned.Id, myView.Id, sharedReport.Id);
        });
        return s!;
    }

    /// <param name="views">刪模組時模組自己的檢視跟著刪、不算引用（盤點既有規則），只檢查報表與儀表板。</param>
    private static void ShouldMaskOthers(JsonElement body, Sources s, bool views = true)
    {
        var raw = body.GetRawText();
        foreach (var secret in new[] { "乙的秘密報表", "乙的私人檢視", "乙的儀表板", "甲乙共用看板" })
            Blockers(body).Should().NotContain(b => b.GetProperty("name").GetString()!.Contains(secret), raw);
        Ids(body).Should().NotContain([("report", s.OthersReport), ("view", s.OthersView), ("dashboard", s.OthersDashboard), ("personalDashboard", s.Assigned)], raw);
        Ids(body).Should().Contain(("report", s.SharedReport), raw);
        var blockers = Blockers(body);
        blockers.Should().Contain(b => b.GetProperty("name").GetString() == "分享給甲的報表", raw);
        if (views)
        {
            Ids(body).Should().Contain(("view", s.MyView), raw);
            blockers.Should().Contain(b => b.GetProperty("name").GetString() == "甲的檢視", raw);
        }
        // 可見列的 JSON 形狀不變：連 hidden 屬性都沒有（不是 false）
        blockers.Where(b => !b.GetProperty("name").GetString()!.Contains("你看不到的引用來源"))
            .Should().NotBeEmpty().And.OnlyContain(b => b.EnumerateObject().All(p => p.Name != "hidden"), raw);
        foreach (var kind in views ? new[] { "report", "view", "dashboard", "personalDashboard" } : ["report", "dashboard", "personalDashboard"])
            ShouldBeMasked(blockers.Single(b => b.GetProperty("kind").GetString() == kind && b.TryGetProperty("hidden", out _)), 1);
    }

    /// <summary>系統管理員也遮：欄位、區塊、模組的預檢與刪除 409 都只回「看不到 N 個」，自己的與分享給自己的照常列出。</summary>
    [Fact]
    public async Task SystemAdmin_OthersPrivateSources_MaskedOnCheckAndBlockedDelete()
    {
        var key = await CreateModule(_admin);
        var f = await AddField(_admin, key, "text");
        await Activate(_admin, key);
        await Deactivate(f.Id);
        var s = Reference(key, f.Id, "admin");

        var fieldCheck = await JsonOf(await _admin.GetAsync($"{Base}/fields/{f.Id}/delete-check"));
        fieldCheck.GetProperty("canDelete").GetBoolean().Should().BeFalse();
        ShouldMaskOthers(fieldCheck, s);
        var fieldDelete = await _admin.DeleteAsync($"{Base}/fields/{f.Id}?purged=0");
        fieldDelete.StatusCode.Should().Be(HttpStatusCode.Conflict);
        ShouldMaskOthers(await JsonOf(fieldDelete), s);

        var blockCheck = await JsonOf(await _admin.GetAsync($"{Base}/blocks/{f.BlockId}/delete-check"));
        ShouldMaskOthers(blockCheck, s);
        var blockDelete = await _admin.DeleteAsync($"{Base}/blocks/{f.BlockId}?purged=0");
        blockDelete.StatusCode.Should().Be(HttpStatusCode.Conflict);
        ShouldMaskOthers(await JsonOf(blockDelete), s);

        var moduleCheck = await JsonOf(await _admin.GetAsync($"{Base}/modules/{key}/delete-check"));
        ShouldMaskOthers(moduleCheck, s, views: false);
        var moduleDelete = await _admin.DeleteAsync($"{Base}/modules/{key}?purged=0");
        moduleDelete.StatusCode.Should().Be(HttpStatusCode.Conflict);
        ShouldMaskOthers(await JsonOf(moduleDelete), s, views: false);

        Query(_app, db => db.Set<Field>().Any(x => x.Id == f.Id)).Should().BeTrue();
    }

    /// <summary>
    /// 一般設計者（有設計器刪除權、沒有模組讀取權）：模組上的共用檢視也讀不到，遮罩；自己的報表照常列出。
    /// 兩張讀不到的共用檢視合併成一條、count=2。
    /// </summary>
    [Fact]
    public async Task Designer_SharedViewsOnUnreadableModule_MergedIntoOneMaskedRow()
    {
        var key = await CreateModule(_admin);
        var f = await AddField(_admin, key, "text");
        await Activate(_admin, key);
        await Deactivate(f.Id);
        EnsureUser(_app, "design07", u => (u.IsDemoAccount, u.MustChangePassword) = (false, false));
        var moduleId = Query(_app, db => db.Set<Module>().Single(m => m.Key == key).Id);
        var def = ReportDefinition.Serialize(new ReportDefinition(1, key, null, [new ReportFieldRef("main", f.Id, null)], [], [], [], null, null, [], "table"));
        long ownReport = 0;
        AuthDb(db =>
        {
            db.Set<UserProgramPrivilege>().Add(new UserProgramPrivilege
                { UserId = "design07", ProgramCode = SystemProgramCodes.Designer, CanRead = true, CanAdd = true, CanEdit = true, CanDelete = true });
            var report = new Report { OwnerUserId = "design07", NameI18n = TestI18n.ZhOnly("設計者自己的報表"), DefinitionJson = def, RowVersion = "x" };
            db.AddRange(report,
                new ListView { ModuleId = moduleId, OwnerUserId = null, NameI18n = TestI18n.ZhOnly("讀不到的共用檢視一"), Columns = [f.Id] },
                new ListView { ModuleId = moduleId, OwnerUserId = null, NameI18n = TestI18n.ZhOnly("讀不到的共用檢視二"), Columns = [f.Id] });
            db.SaveForTests();
            ownReport = report.Id;
        });
        var designer = _app.AsUser("design07");

        foreach (var res in new[] { await designer.GetAsync($"{Base}/fields/{f.Id}/delete-check"), await designer.DeleteAsync($"{Base}/fields/{f.Id}?purged=0") })
        {
            var body = await JsonOf(res);
            Blockers(body).Should().NotContain(b => b.GetProperty("name").GetString()!.Contains("讀不到的共用檢視"), body.GetRawText());
            ShouldBeMasked(Blockers(body).Single(b => b.GetProperty("kind").GetString() == "view"), 2);
            Blockers(body).Should().ContainSingle(b => b.GetProperty("kind").GetString() == "report")
                .Which.GetProperty("id").GetInt64().Should().Be(ownReport);
        }
        Query(_app, db => db.Set<Field>().Any(x => x.Id == f.Id)).Should().BeTrue();
    }

    /// <summary>
    /// #506：一般設計者刪欄位、區塊、模組，被別人兩張沒分享的報表引用時，預檢與三個刪除命令被擋的 409 都只回一條
    /// 「你看不到的引用來源 2 個」，不帶名稱與 id；自己的報表照常列出。
    /// 筆數不符的 409 只在可以刪（沒有任何擋下項目）時才會出現，回應不帶引用來源。
    /// </summary>
    [Fact]
    public async Task Designer_OthersUnsharedReports_MaskedOnEveryCheckAndBlockedDelete()
    {
        var key = await CreateModule(_admin);
        var f = await AddField(_admin, key, "text");
        var spare = await AddField(_admin, key, "text");
        await Activate(_admin, key);
        await Deactivate(f.Id);
        await Deactivate(spare.Id);
        EnsureUser(_app, "sales01", u => (u.IsDemoAccount, u.MustChangePassword) = (false, false));
        EnsureUser(_app, "design07", u => (u.IsDemoAccount, u.MustChangePassword) = (false, false));
        var def = ReportDefinition.Serialize(new ReportDefinition(1, key, null, [new ReportFieldRef("main", f.Id, null)], [], [], [], null, null, [], "table"));
        long ownReport = 0;
        var secrets = new List<long>();
        AuthDb(db =>
        {
            db.Set<UserProgramPrivilege>().Add(new UserProgramPrivilege
                { UserId = "design07", ProgramCode = SystemProgramCodes.Designer, CanRead = true, CanAdd = true, CanEdit = true, CanDelete = true });
            var own = new Report { OwnerUserId = "design07", NameI18n = TestI18n.ZhOnly("設計者自己的報表"), DefinitionJson = def, RowVersion = "x" };
            var secret1 = new Report { OwnerUserId = "sales01", NameI18n = TestI18n.ZhOnly("乙的秘密報表一"), DefinitionJson = def, RowVersion = "x" };
            var secret2 = new Report { OwnerUserId = "sales01", NameI18n = TestI18n.ZhOnly("乙的秘密報表二"), DefinitionJson = def, RowVersion = "x" };
            db.AddRange(own, secret1, secret2);
            db.SaveForTests();
            (ownReport, secrets) = (own.Id, [secret1.Id, secret2.Id]);
        });
        var designer = _app.AsUser("design07");

        var responses = new List<(string Label, HttpResponseMessage Res)>
        {
            ("欄位預檢", await designer.GetAsync($"{Base}/fields/{f.Id}/delete-check")),
            ("刪欄位", await designer.DeleteAsync($"{Base}/fields/{f.Id}?purged=0")),
            ("區塊預檢", await designer.GetAsync($"{Base}/blocks/{f.BlockId}/delete-check")),
            ("刪區塊", await designer.DeleteAsync($"{Base}/blocks/{f.BlockId}?purged=0")),
            ("模組預檢", await designer.GetAsync($"{Base}/modules/{key}/delete-check")),
            ("刪模組", await designer.DeleteAsync($"{Base}/modules/{key}?purged=0")),
        };
        foreach (var (label, res) in responses)
        {
            res.StatusCode.Should().Be(label.StartsWith("刪") ? HttpStatusCode.Conflict : HttpStatusCode.OK, label);
            var body = await JsonOf(res);
            var raw = body.GetRawText();
            body.GetProperty("canDelete").GetBoolean().Should().BeFalse(label);
            raw.Should().NotContain("乙的秘密報表", label);
            Ids(body).Should().NotContain(x => x.Kind == "report" && secrets.Contains(x.Id), label);
            var reports = Blockers(body).Where(b => b.GetProperty("kind").GetString() == "report").ToList();
            reports.Should().HaveCount(2, $"{label}：自己的一條加合併的一條 {raw}");
            ShouldBeMasked(reports.Single(b => b.TryGetProperty("hidden", out _)), 2);
            reports.Single(b => !b.TryGetProperty("hidden", out _)).GetProperty("id").GetInt64().Should().Be(ownReport, label);
        }

        // 筆數不符：沒人引用的欄位可以刪，送錯筆數回 409，但沒有擋下項目可洩漏
        var mismatch = await designer.DeleteAsync($"{Base}/fields/{spare.Id}?purged=5");
        mismatch.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var mismatchBody = await JsonOf(mismatch);
        mismatchBody.GetProperty("canDelete").GetBoolean().Should().BeTrue();
        Blockers(mismatchBody).Should().BeEmpty();

        Query(_app, db => db.Set<Field>().Any(x => x.Id == f.Id)).Should().BeTrue();
    }

    /// <summary>
    /// #506 審查建議：唯一的擋刪原因是別人沒分享的報表時，照樣擋刪——遮罩只藏名稱與 id，不讓看不到的來源失去擋刪效力。
    /// 沒有自己的報表、區塊不是最後一塊、模組已停用且沒有記錄，除了那張報表沒有其他擋刪原因。
    /// </summary>
    [Fact]
    public async Task Designer_OnlyHiddenReportReference_StillBlocksEveryDelete()
    {
        var key = await CreateModule(_admin);
        var blockRes = await _admin.PostAsJsonAsync($"{Base}/modules/{key}/blocks", new { label = new Dictionary<string, string> { ["zh-TW"] = "第二區" } });
        blockRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var blockId = (await JsonOf(blockRes)).GetProperty("id").GetInt64();
        var fieldRes = await _admin.PostAsJsonAsync($"{Base}/modules/{key}/fields",
            new { blockId, type = "text", label = new Dictionary<string, string> { ["zh-TW"] = "欄位" }, config = new { } });
        fieldRes.EnsureSuccessStatusCode();
        var fieldId = (await JsonOf(fieldRes)).GetProperty("id").GetInt64();
        await Activate(_admin, key);
        await Deactivate(fieldId);
        (await _admin.PostAsync($"{Base}/modules/{key}/deactivate", null)).EnsureSuccessStatusCode();
        EnsureUser(_app, "sales01", u => (u.IsDemoAccount, u.MustChangePassword) = (false, false));
        EnsureUser(_app, "design07", u => (u.IsDemoAccount, u.MustChangePassword) = (false, false));
        var def = ReportDefinition.Serialize(new ReportDefinition(1, key, null, [new ReportFieldRef("main", fieldId, null)], [], [], [], null, null, [], "table"));
        AuthDb(db =>
        {
            db.Set<UserProgramPrivilege>().Add(new UserProgramPrivilege
                { UserId = "design07", ProgramCode = SystemProgramCodes.Designer, CanRead = true, CanAdd = true, CanEdit = true, CanDelete = true });
            db.Add(new Report { OwnerUserId = "sales01", NameI18n = TestI18n.ZhOnly("乙的秘密報表"), DefinitionJson = def, RowVersion = "x" });
        });
        var designer = _app.AsUser("design07");

        var targets = new[] { ("欄位", $"fields/{fieldId}"), ("區塊", $"blocks/{blockId}"), ("模組", $"modules/{key}") };
        foreach (var (label, path) in targets)
        {
            var check = await designer.GetAsync($"{Base}/{path}/delete-check");
            check.StatusCode.Should().Be(HttpStatusCode.OK, label);
            var delete = await designer.DeleteAsync($"{Base}/{path}?purged=0");
            delete.StatusCode.Should().Be(HttpStatusCode.Conflict, label);
            foreach (var body in new[] { await JsonOf(check), await JsonOf(delete) })
            {
                var raw = body.GetRawText();
                body.GetProperty("canDelete").GetBoolean().Should().BeFalse($"{label}：{raw}");
                raw.Should().NotContain("乙的秘密報表", label);
                ShouldBeMasked(Blockers(body).Should().ContainSingle($"{label}：只剩遮罩列 {raw}").Which, 1);
                Blockers(body).Single().GetProperty("kind").GetString().Should().Be("report", label);
            }
        }
        Query(_app, db => db.Set<Field>().Any(x => x.Id == fieldId)).Should().BeTrue();
        Query(_app, db => db.Set<Module>().Any(m => m.Key == key)).Should().BeTrue();
    }
}
