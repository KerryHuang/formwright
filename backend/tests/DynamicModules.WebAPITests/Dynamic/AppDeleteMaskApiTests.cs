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

    private static string Layout(long reportId, string? sortKey = null) => Cards((reportId, sortKey));

    private static string Cards(params (long ReportId, string? SortKey)[] cards) => DashboardLayout.Serialize(new DashboardLayout(
        cards.Select((c, i) => new DashboardCard($"c{i + 1}", c.ReportId, null, "bar", 0, i * 4, 6, 4, CardOptions.None with { SortKey = c.SortKey })).ToList()));

    private static List<JsonElement> Blockers(JsonElement body) => body.GetProperty("blockers").EnumerateArray().ToList();

    private static List<(string Kind, long Id)> Ids(JsonElement body) => Blockers(body)
        .Where(b => b.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number)
        .Select(b => (b.GetProperty("kind").GetString()!, b.GetProperty("id").GetInt64())).ToList();

    private static bool Masked(JsonElement b) => b.TryGetProperty("hidden", out _);

    /// <summary>
    /// 讀預檢或 409 的回應，並固定「內部欄位不公開」的契約（#285 審查建議）：擋下項目（含帶報表名稱的可見列）都沒有 sourceReportId，
    /// 那是遮罩逐筆比對用的內部資料（<c>DeleteBlocker.SourceReportId</c>），不進回應。本類別的案例都經這裡讀回應。
    /// </summary>
    private static async Task<JsonElement> BodyOf(HttpResponseMessage res)
    {
        var body = await JsonOf(res);
        foreach (var b in Blockers(body))
            b.EnumerateObject().Select(p => p.Name).Should().NotContain(n => string.Equals(n, "sourceReportId", StringComparison.OrdinalIgnoreCase), b.GetRawText());
        return body;
    }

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
    private sealed record Crm(long AppId, string ModuleKey, long FieldId, long OwnReport, string OwnReportName);

    /// <summary>開啟並關閉內建 CRM，取第一個成員模組的第一個欄位與 CRM 自己的第一張報表；並建好乙（sales01）。</summary>
    private async Task<Crm> OpenClosedCrm()
    {
        (await _admin.PostAsJsonAsync($"{Apps}/packages/crm/open", new { })).StatusCode.Should().Be(HttpStatusCode.Created);
        (await _admin.PostAsJsonAsync($"{Apps}/crm/close", new { cascade = false })).EnsureSuccessStatusCode();
        EnsureUser(_app, "sales01", u => (u.IsDemoAccount, u.MustChangePassword) = (false, false));
        return Query(_app, db =>
        {
            var app = db.Set<App>().Single(a => a.Key == "crm");
            var moduleId = db.Set<AppModule>().Where(m => m.AppId == app.Id).OrderBy(m => m.ModuleId).First().ModuleId;
            var field = db.Set<Field>().Where(f => f.ModuleId == moduleId).OrderBy(f => f.Id).First();
            var reportId = db.Set<AppReport>().Where(r => r.AppId == app.Id).OrderBy(r => r.ReportId).First().ReportId;
            var name = db.Set<Report>().Single(r => r.Id == reportId).NameI18n.Resolve("zh-TW");
            return new Crm(app.Id, db.Set<Module>().Single(m => m.Id == moduleId).Key, field.Id, reportId, name);
        });
    }

    /// <summary>甲乙同在的群組（報表分享、儀表板指派用）。</summary>
    private static PermissionGroup GroupOfBoth(DynamicDbContext db)
    {
        var group = new PermissionGroup { Key = PermissionGroup.GeneratedKeyPrefix + Guid.NewGuid().ToString("N")[..8], NameI18n = new() };
        db.Set<PermissionGroup>().Add(group);
        db.SaveForTests();
        db.Set<UserGroupMapping>().AddRange(new UserGroupMapping { GroupId = group.Id, UserId = "admin" }, new UserGroupMapping { GroupId = group.Id, UserId = "sales01" });
        return group;
    }

    /// <summary>替 CRM 再登記一張自己的報表（跟著積木包一起刪），讓積木包有兩張以上報表。</summary>
    private long AddOwnReport(Crm crm, string name)
    {
        long id = 0;
        AuthDb(db =>
        {
            var def = ReportDefinition.Serialize(new ReportDefinition(1, crm.ModuleKey, null, [new ReportFieldRef("main", crm.FieldId, null)], [], [], [], null, null, [], "table"));
            // 擁有者照 CRM 開啟時建的那張（開啟者）
            var owner = db.Set<Report>().Single(r => r.Id == crm.OwnReport).OwnerUserId ?? "admin";
            var report = new Report { OwnerUserId = owner, NameI18n = TestI18n.ZhOnly(name), DefinitionJson = def, RowVersion = "x" };
            db.Add(report);
            db.SaveForTests();
            db.Set<AppReport>().Add(new AppReport { AppId = crm.AppId, ReportId = report.Id, Code = "extra-" + report.Id });
            id = report.Id;
        });
        return id;
    }

    private async Task<Sources> Arrange()
    {
        var (_, moduleKey, fieldId, ownReport, ownReportName) = await OpenClosedCrm();
        var def = ReportDefinition.Serialize(new ReportDefinition(1, moduleKey, null, [new ReportFieldRef("main", fieldId, null)], [], [], [], null, null, [], "table"));
        Sources? s = null;
        AuthDb(db =>
        {
            var group = GroupOfBoth(db);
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
        ShouldMaskOthers(await BodyOf(check), s);

        var delete = await _admin.DeleteAsync($"{Apps}/crm?purged=0");
        delete.StatusCode.Should().Be(HttpStatusCode.Conflict);
        ShouldMaskOthers(await BodyOf(delete), s);

        Query(_app, db => db.Set<App>().Any(a => a.Key == "crm")).Should().BeTrue();
    }

    /// <summary>
    /// 審查必修 P1：積木包有報表 R1、R2；甲乙都讀得到指派儀表板 D，甲的個人版只放 R1、乙的個人版只放 R2。
    /// 甲只看得到「R1 還在 D 的個人版上」；R2 那筆只存在於乙的個人版，要遮（不回 R2 的報表名稱，也不另列 D 的名稱與 id）。
    /// </summary>
    [Fact]
    public async Task PersonalVersion_OnlyTheReportOnMyOwnVersionIsShown()
    {
        var crm = await OpenClosedCrm();
        var r2 = AddOwnReport(crm, "積木包第二張報表");
        long d = 0;
        AuthDb(db =>
        {
            var group = GroupOfBoth(db);
            var assigned = new Dashboard
            {
                OwnerUserId = null, NameI18n = TestI18n.ZhOnly("甲乙共用看板"), LayoutJson = Layout(UnrelatedReportId),
                Assignments = [new DashboardAssignment { GroupId = group.Id }],
            };
            db.Add(assigned);
            db.SaveForTests();
            db.Set<DashboardPersonalVersion>().AddRange(
                new DashboardPersonalVersion { DashboardId = assigned.Id, UserId = "admin", LayoutJson = Layout(crm.OwnReport), BaseVersion = 1 },
                new DashboardPersonalVersion { DashboardId = assigned.Id, UserId = "sales01", LayoutJson = Layout(r2), BaseVersion = 1 });
            d = assigned.Id;
        });

        foreach (var res in new[] { await _admin.GetAsync($"{Apps}/crm/delete-check"), await _admin.DeleteAsync($"{Apps}/crm?purged=0") })
        {
            var body = await BodyOf(res);
            var raw = body.GetRawText();
            body.GetProperty("canDelete").GetBoolean().Should().BeFalse(raw);
            var personal = Blockers(body).Where(b => b.GetProperty("kind").GetString() == "personalDashboard").ToList();
            var shown = personal.Where(b => !Masked(b)).ToList();
            shown.Should().ContainSingle(raw);
            (shown[0].GetProperty("id").GetInt64(), shown[0].GetProperty("name").GetString(), shown[0].GetProperty("reportName").GetString())
                .Should().Be((d, "甲乙共用看板", crm.OwnReportName));
            Blockers(body).Where(b => b.TryGetProperty("reportName", out var rn) && rn.GetString() == "積木包第二張報表").Should().BeEmpty(raw);
            ShouldBeMasked(personal.Single(Masked), 1);
        }
    }

    /// <summary>
    /// 審查必修 P2：乙只有一張甲看不到的儀表板 E，同時放了積木包的 R1、R2，排序鍵又指向成員欄位——三個引用原因、同一個來源，
    /// 遮罩只算「看不到的引用來源 1 個」。
    /// </summary>
    [Fact]
    public async Task HiddenSource_WithSeveralReasons_CountedOnce()
    {
        var crm = await OpenClosedCrm();
        var r2 = AddOwnReport(crm, "積木包第二張報表");
        AuthDb(db => db.Add(new Dashboard
        {
            OwnerUserId = "sales01", NameI18n = TestI18n.ZhOnly("乙的唯一儀表板"),
            LayoutJson = Cards((crm.OwnReport, null), (r2, null), (UnrelatedReportId, $"main:{crm.FieldId}:")),
        }));

        foreach (var res in new[] { await _admin.GetAsync($"{Apps}/crm/delete-check"), await _admin.DeleteAsync($"{Apps}/crm?purged=0") })
        {
            var body = await BodyOf(res);
            var raw = body.GetRawText();
            body.GetProperty("canDelete").GetBoolean().Should().BeFalse(raw);
            raw.Should().NotContain("乙的唯一儀表板");
            var dashboards = Blockers(body).Where(b => b.GetProperty("kind").GetString() == "dashboard").ToList();
            dashboards.Should().ContainSingle(raw);
            ShouldBeMasked(dashboards[0], 1);
        }
    }

    /// <summary>
    /// 審查建議：積木包的兩張報表同名時，盤點不能在遮罩前把兩筆「報表還在個人版上」併成一筆（去重鍵含確切報表 id）。
    /// 甲的個人版放 R1、乙的放同名的 R2：甲看到 R1 那筆，R2 那筆照樣遮成「看不到的引用來源 1 個」。
    /// </summary>
    [Fact]
    public async Task SameNameReports_NotMergedBeforeMasking()
    {
        var crm = await OpenClosedCrm();
        var r2 = AddOwnReport(crm, crm.OwnReportName);
        long d = 0;
        AuthDb(db =>
        {
            var group = GroupOfBoth(db);
            var assigned = new Dashboard
            {
                OwnerUserId = null, NameI18n = TestI18n.ZhOnly("甲乙共用看板"), LayoutJson = Layout(UnrelatedReportId),
                Assignments = [new DashboardAssignment { GroupId = group.Id }],
            };
            db.Add(assigned);
            db.SaveForTests();
            db.Set<DashboardPersonalVersion>().AddRange(
                new DashboardPersonalVersion { DashboardId = assigned.Id, UserId = "admin", LayoutJson = Layout(crm.OwnReport), BaseVersion = 1 },
                new DashboardPersonalVersion { DashboardId = assigned.Id, UserId = "sales01", LayoutJson = Layout(r2), BaseVersion = 1 });
            d = assigned.Id;
        });

        foreach (var res in new[] { await _admin.GetAsync($"{Apps}/crm/delete-check"), await _admin.DeleteAsync($"{Apps}/crm?purged=0") })
        {
            var body = await BodyOf(res);
            var raw = body.GetRawText();
            var personal = Blockers(body).Where(b => b.GetProperty("kind").GetString() == "personalDashboard").ToList();
            var shown = personal.Where(b => !Masked(b)).ToList();
            shown.Should().ContainSingle(raw);
            (shown[0].GetProperty("id").GetInt64(), shown[0].GetProperty("reportName").GetString()).Should().Be((d, crm.OwnReportName));
            ShouldBeMasked(personal.Single(Masked), 1);
        }
    }
}
