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
/// #285：刪除積木包的預檢（GET apps/{key}/delete-check）與刪除被擋（409）時，套用 #279 的同一份遮罩（DeleteSourceMask）：
/// 呼叫者看不到的報表、儀表板與別人的個人版不回名稱與 id，同種類合併成一條「你看不到的引用來源 N 個」（hidden=true、count=N），照樣擋刪；
/// 系統管理員也遮。引用來源有兩條：成員模組欄位被引用、積木包自己的報表還在儀表板上（後者看呼叫者自己的個人版有沒有那張報表）。
/// 規則與設計器刪除相同（<see cref="SafeDeleteMaskApiTests"/>）。資料全是虛構。
/// </summary>
public sealed class AppDeleteMaskApiTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private const long UnrelatedReportId = 987654;
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public AppDeleteMaskApiTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private void AuthDb(Action<DynamicDbContext> act)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        act(db);
        db.SaveForTests();
    }

    private static string Layout(long reportId, string? sortKey = null) => DashboardLayout.Serialize(new DashboardLayout(
        [new DashboardCard("c1", reportId, null, "bar", 0, 0, 6, 4, CardOptions.None with { SortKey = sortKey })]));

    private static List<JsonElement> Blockers(JsonElement body) => body.GetProperty("blockers").EnumerateArray().ToList();

    private static List<(string Kind, long Id)> Ids(JsonElement body) => Blockers(body)
        .Where(b => b.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number)
        .Select(b => (b.GetProperty("kind").GetString()!, b.GetProperty("id").GetInt64())).ToList();

    private static bool Masked(JsonElement b) => b.TryGetProperty("hidden", out _);

    private static void ShouldBeMasked(JsonElement b, int count)
    {
        foreach (var prop in new[] { "id", "moduleKey", "moduleName", "reportName" })
            b.TryGetProperty(prop, out var v).Should().BeFalse($"遮罩項目不該有 {prop}：{v}");
        b.GetProperty("name").GetString().Should().Contain("你看不到的引用來源");
        b.GetProperty("hidden").GetBoolean().Should().BeTrue();
        b.GetProperty("count").GetInt32().Should().Be(count);
    }

    private sealed record Sources(
        long OthersReport1, long OthersReport2, long SharedReport, long OthersDashboard, long OthersReportDashboard, long MyDashboard, long Assigned,
        string OwnReportName);

    /// <summary>
    /// 開啟並關閉內建 CRM，取一個成員模組的欄位 F 與 CRM 自己的報表 R，造出這些引用來源（甲＝admin，乙＝sales01）：
    /// 乙不分享的報表兩張（引用 F）、乙分享給甲所在群組的報表（引用 F）；乙自己的儀表板兩張（一張排序鍵指 F、一張放了 R）；
    /// 甲自己的儀表板放了 R；指派給甲乙的儀表板上，乙的個人版排序鍵指 F、甲的個人版放了 R。
    /// </summary>
    private async Task<Sources> Arrange()
    {
        (await _admin.PostAsJsonAsync($"{Apps}/packages/crm/open", new { })).StatusCode.Should().Be(HttpStatusCode.Created);
        (await _admin.PostAsJsonAsync($"{Apps}/crm/close", new { cascade = false })).EnsureSuccessStatusCode();
        var (moduleKey, fieldId, ownReport, ownReportName) = Query(_app, db =>
        {
            var app = db.Set<App>().Single(a => a.Key == "crm");
            var moduleId = db.Set<AppModule>().Where(m => m.AppId == app.Id).OrderBy(m => m.ModuleId).First().ModuleId;
            var field = db.Set<Field>().Where(f => f.ModuleId == moduleId).OrderBy(f => f.Id).First();
            var reportId = db.Set<AppReport>().Where(r => r.AppId == app.Id).OrderBy(r => r.ReportId).First().ReportId;
            var name = db.Set<Report>().Single(r => r.Id == reportId).NameI18n.Resolve("zh-TW");
            return (db.Set<Module>().Single(m => m.Id == moduleId).Key, field.Id, reportId, name);
        });
        EnsureUser(_app, "sales01", u => (u.IsDemoAccount, u.MustChangePassword) = (false, false));
        var def = ReportDefinition.Serialize(new ReportDefinition(1, moduleKey, null, [new ReportFieldRef("main", fieldId, null)], [], [], [], null, null, [], "table"));
        Sources? s = null;
        AuthDb(db =>
        {
            var group = new PermissionGroup { Key = PermissionGroup.GeneratedKeyPrefix + Guid.NewGuid().ToString("N")[..8], NameI18n = new() };
            db.Set<PermissionGroup>().Add(group);
            db.SaveForTests();
            db.Set<UserGroupMapping>().AddRange(new UserGroupMapping { GroupId = group.Id, UserId = "admin" }, new UserGroupMapping { GroupId = group.Id, UserId = "sales01" });
            Report Private(string name) => new() { OwnerUserId = "sales01", NameI18n = TestI18n.ZhOnly(name), DefinitionJson = def, RowVersion = "x" };
            var r1 = Private("乙的秘密報表一");
            var r2 = Private("乙的秘密報表二");
            var shared = Private("分享給甲的報表");
            shared.Shares = [new ReportShare { GroupId = group.Id }];
            var othersDashboard = new Dashboard { OwnerUserId = "sales01", NameI18n = TestI18n.ZhOnly("乙的儀表板"), LayoutJson = Layout(UnrelatedReportId, $"main:{fieldId}:") };
            var othersReportDashboard = new Dashboard { OwnerUserId = "sales01", NameI18n = TestI18n.ZhOnly("乙放了積木包報表的儀表板"), LayoutJson = Layout(ownReport) };
            var myDashboard = new Dashboard { OwnerUserId = "admin", NameI18n = TestI18n.ZhOnly("甲的儀表板"), LayoutJson = Layout(ownReport) };
            var assigned = new Dashboard
            {
                OwnerUserId = null, NameI18n = TestI18n.ZhOnly("甲乙共用看板"), LayoutJson = Layout(UnrelatedReportId),
                Assignments = [new DashboardAssignment { GroupId = group.Id }],
            };
            db.AddRange(r1, r2, shared, othersDashboard, othersReportDashboard, myDashboard, assigned);
            db.SaveForTests();
            db.Set<DashboardPersonalVersion>().AddRange(
                new DashboardPersonalVersion { DashboardId = assigned.Id, UserId = "sales01", LayoutJson = Layout(UnrelatedReportId, $"main:{fieldId}:"), BaseVersion = 1 },
                new DashboardPersonalVersion { DashboardId = assigned.Id, UserId = "admin", LayoutJson = Layout(ownReport), BaseVersion = 1 });
            s = new Sources(r1.Id, r2.Id, shared.Id, othersDashboard.Id, othersReportDashboard.Id, myDashboard.Id, assigned.Id, ownReportName);
        });
        return s!;
    }

    private static void ShouldMaskOthers(JsonElement body, Sources s)
    {
        var raw = body.GetRawText();
        body.GetProperty("canDelete").GetBoolean().Should().BeFalse(raw);
        foreach (var secret in new[] { "乙的秘密報表", "乙的儀表板", "乙放了積木包報表的儀表板" })
            raw.Should().NotContain(secret);
        Ids(body).Should().NotContain([("report", s.OthersReport1), ("report", s.OthersReport2), ("dashboard", s.OthersDashboard), ("dashboard", s.OthersReportDashboard)], raw);

        var blockers = Blockers(body);
        // 看得到的照常列名稱與 id：分享給甲的報表、甲自己放了積木包報表的儀表板與個人版
        blockers.Should().ContainSingle(b => b.GetProperty("kind").GetString() == "report" && !Masked(b), raw)
            .Which.GetProperty("id").GetInt64().Should().Be(s.SharedReport);
        var myDashboard = blockers.Single(b => b.GetProperty("kind").GetString() == "dashboard" && !Masked(b));
        (myDashboard.GetProperty("id").GetInt64(), myDashboard.GetProperty("name").GetString(), myDashboard.GetProperty("reportName").GetString())
            .Should().Be((s.MyDashboard, "甲的儀表板", s.OwnReportName));
        var myPersonal = blockers.Single(b => b.GetProperty("kind").GetString() == "personalDashboard" && !Masked(b));
        (myPersonal.GetProperty("id").GetInt64(), myPersonal.GetProperty("name").GetString(), myPersonal.GetProperty("reportName").GetString())
            .Should().Be((s.Assigned, "甲乙共用看板", s.OwnReportName));

        // 同種合併：兩張秘密報表 → 2；乙的兩張儀表板 → 2；乙在共用看板上的個人版（引用欄位，甲的個人版沒引用欄位）→ 1
        ShouldBeMasked(blockers.Single(b => b.GetProperty("kind").GetString() == "report" && Masked(b)), 2);
        ShouldBeMasked(blockers.Single(b => b.GetProperty("kind").GetString() == "dashboard" && Masked(b)), 2);
        ShouldBeMasked(blockers.Single(b => b.GetProperty("kind").GetString() == "personalDashboard" && Masked(b)), 1);
        // 可見列的 JSON 形狀不變：沒有 hidden 屬性（不是 false）
        blockers.Where(b => !b.GetProperty("name").GetString()!.Contains("你看不到的引用來源"))
            .Should().OnlyContain(b => b.EnumerateObject().All(p => p.Name != "hidden"), raw);
    }

    /// <summary>系統管理員也遮：積木包刪除預檢與刪除 409 都只回「看不到 N 個」，看得到的照常列出，CanDelete 仍是 false。</summary>
    [Fact]
    public async Task SystemAdmin_OthersPrivateSources_MaskedOnAppCheckAndBlockedDelete()
    {
        var s = await Arrange();

        var check = await _admin.GetAsync($"{Apps}/crm/delete-check");
        check.StatusCode.Should().Be(HttpStatusCode.OK, await check.Content.ReadAsStringAsync());
        ShouldMaskOthers(await JsonOf(check), s);

        var delete = await _admin.DeleteAsync($"{Apps}/crm?purged=0");
        delete.StatusCode.Should().Be(HttpStatusCode.Conflict);
        ShouldMaskOthers(await JsonOf(delete), s);

        Query(_app, db => db.Set<App>().Any(a => a.Key == "crm")).Should().BeTrue();
    }
}
