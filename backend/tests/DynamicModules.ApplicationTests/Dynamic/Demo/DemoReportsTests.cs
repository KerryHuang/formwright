using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.DemoService;
using DynamicModules.Application.Dynamic.DemoService.Commands.GenerateDemoData;
using DynamicModules.Application.Dynamic.ReportService;
using DynamicModules.Application.Dynamic.ReportService.Data;
using DynamicModules.Application.Dynamic.ReportService.Queries.RunReport;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Reports;
using DynamicModules.Domain.Repositories.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using DynamicModules.Application.Common;
using DynamicModules.TestSupport;

namespace DynamicModules.ApplicationTests.Dynamic.Demo;

[Collection(DemoGeneratedCollection.Name)]
public class DemoReportsTests(DemoGeneratedFixture fx)
{
    /// <summary>各分享群組的主管帳號（示範人員清單的成員）。</summary>
    private static readonly Dictionary<string, string> Managers = new()
    {
        ["sales-manager"] = "manager01", ["maint"] = "maint01", ["qa"] = "qa01"
    };

    /// <summary>Demo 產生的報表（不含啟動同步寫入的內建報表，kr3）。</summary>
    private async Task<List<Report>> StoredReports() =>
        await fx.Host.Db.Context.Set<Report>().AsNoTracking().Include(r => r.Shares).Where(r => r.BuiltInCode == null).OrderBy(r => r.Id).ToListAsync();

    [Fact]
    public async Task Generate_CreatesReportsForEachScenario_AllStateOk()
    {
        fx.Generated();
        var reports = await StoredReports();
        var groups = await fx.Host.Db.Context.Set<PermissionGroup>().AsNoTracking().ToDictionaryAsync(g => g.Id, g => g.Key);
        // 示範報表之外，再加上三個內建套件自帶的報表
        var packageReports = fx.Host.Services.GetRequiredService<AppCatalog>().BuiltIns.SelectMany(p => p.Reports ?? []).Select(r => r.Name.Resolve("zh-TW"));
        reports.Select(r => r.NameI18n.Resolve("zh-TW")).Should().BeEquivalentTo([.. DemoReports.Names, .. packageReports]);
        DemoReports.All.GroupBy(s => s.GroupKeys[0]).Should().OnlyContain(g => g.Count() >= 2);

        foreach (var spec in DemoReports.All)
        {
            var report = reports.Single(r => r.NameI18n.SameAs(spec.Name));
            report.Shares.Select(s => groups[s.GroupId]).Should().BeEquivalentTo(spec.GroupKeys, Zh(spec.Name));

            // 定義本身通過存檔驗證的結構規則，並以主管身分實際執行
            ReportRules.CheckShape(ReportDefinition.Parse(report.DefinitionJson), int.Parse(PolicyCatalog.ReportMaxRangeDays.Factory)).Should().BeEmpty(Zh(spec.Name));
            var run = (ReportResult)(await fx.As(Managers[spec.GroupKeys[0]], new RunReportRequest(report.Id, null, "zh-TW"))).Data!;
            run.State.Should().Be("ok", $"{Zh(spec.Name)}：{run.Message}");
        }
    }

    [Fact]
    public async Task Generate_OrderMergedReport_GroupsByCustomerTitle()
    {
        fx.Generated();
        var spec = DemoReports.All.Single(s => Zh(s.Name) == "近 90 天各客戶訂單金額");
        var definition = ReportDefinition.Parse((await StoredReports()).Single(r => r.NameI18n.SameAs(spec.Name)).DefinitionJson);
        definition.Child.Should().NotBeNull();
        definition.Groups.Single().Field.ViaFieldId.Should().NotBeNull();
        definition.Measures.Select(m => m.Id).Should().Equal("count", "amount");
    }

    [Fact]
    public async Task Generate_EquipmentCareReport_LabelsEquipmentByTheTitleTemplate()
    {
        // 設備的標題樣板是 {no} {name}：報表的分組標籤是「編號 名稱」
        fx.Generated();
        var report = (await StoredReports()).Single(r => r.NameI18n.Resolve("zh-TW") == "近 180 天各設備保養費用");
        var run = (ReportResult)(await fx.As("maint01", new RunReportRequest(report.Id, null, "zh-TW"))).Data!;
        run.State.Should().Be("ok");
        var labels = run.Groups!.Select(g => g.GroupLabels.Single()).ToList();
        labels.Should().NotBeEmpty().And.OnlyContain(l => System.Text.RegularExpressions.Regex.IsMatch(l, @"^EQ-\d{4} \S.*$"));
    }

    [Fact]
    public async Task FloorStaff_OpenAmountReport_SeesRestricted()
    {
        fx.Generated();
        var report = (await StoredReports()).Single(r => r.NameI18n.Resolve("zh-TW") == "近 90 天各客戶訂單金額");
        var groups = await fx.Host.Db.Context.Set<PermissionGroup>().AsNoTracking().ToDictionaryAsync(g => g.Id, g => g.Key);
        report.Shares.Select(s => groups[s.GroupId]).Should().Contain("floor");

        // 現場人員沒有金額權限：整張無權限、不帶數字；業務主管同一張是 ok
        var floor = (ReportResult)(await fx.As("floor01", new RunReportRequest(report.Id, null, "zh-TW"))).Data!;
        floor.State.Should().Be("restricted");
        floor.Groups.Should().BeNull();
        floor.Total.Should().BeNull();
        var manager = (ReportResult)(await fx.As("manager01", new RunReportRequest(report.Id, null, "zh-TW"))).Data!;
        manager.State.Should().Be("ok");
    }

    [Fact]
    public async Task Generate_RecordsGeneratedOn()
    {
        fx.Generated();
        (await fx.Host.Services.GetRequiredService<ISystemSettingRepository>()
            .GetValueAsync(SystemSetting.DemoGeneratedOn, CancellationToken.None)).Should().Be("2026-11-05");
    }

    /// <summary>s3b4：三個套件自帶的報表（庫存進出存、良率月報、接單摘要）在 Demo 資料上跑得出結果，不是空表。</summary>
    [Theory]
    [InlineData("庫存進出存（期初、入、出、期末）")]
    [InlineData("良率月報")]
    [InlineData("接單摘要")]
    public async Task PackageReports_S3b4_RunOkWithData(string name)
    {
        fx.Generated();
        var report = (await StoredReports()).Single(r => r.NameI18n.Resolve("zh-TW") == name);

        var run = (ReportResult)(await fx.As("admin", new RunReportRequest(report.Id, null, "zh-TW"))).Data!;

        run.State.Should().Be("ok", run.Message);
        if (run.Statement is { } st)
            st.Lines.Should().Contain(l => l.Values.Any(v => v != null), "列結構報表至少一格有數字");
        else
            run.Groups.Should().NotBeEmpty();
    }

    [Fact]
    public async Task SalesOne_vs_SalesManager_SameReport_DifferentNumbers()
    {
        fx.Generated();
        var report = (await StoredReports()).Single(r => r.NameI18n.Resolve("zh-TW") == "近 90 天訂單狀態分布");

        async Task<ReportResult> RunAs(string user) =>
            (ReportResult)(await fx.As(user, new RunReportRequest(report.Id, null, "zh-TW"))).Data!;

        var manager = await RunAs("manager01");
        var sales = await RunAs("sales01");
        manager.State.Should().Be("ok");
        sales.State.Should().Be("ok");
        manager.Total!["count"].Should().Be(65, "訂單劇本直接建立的 40 張、單位換算示範 1 張、客戶開發劇本由報價單轉出的 4 張，加出貨劇本的 17 張（s2e-b1 多一張短交結案、s2g2 多兩張銷退示範、s2g4 多兩張預留示範），加稅別幣別示範的海外客戶美元訂單 1 張（txh）、已刪除記錄示範的已取消訂單 1 張、MRP 示範 1 張（s4p5）");
        // Demo 把業務群組的銷售訂單範圍改成「本人」（積木包預設是全部，pb2 設計 D-19），同一張報表數字不同
        sales.Total!["count"].Should().BeLessThan(manager.Total["count"]!.Value).And.BeGreaterThan(0);
        manager.BasisIsFrozen.Should().BeFalse();
    }

    [Fact]
    public async Task BasisDate_DemoLoginOff_UsesToday()
    {
        await using var host = await DemoTestHost.CreateAsync();
        // 就算有產生日期設定也用今天
        await SetGeneratedOn(host, "2026-09-01");
        (await host.Services.GetRequiredService<ReportRunner>().BasisDateAsync(CancellationToken.None))
            .Should().Be(DemoTestHost.Today);
    }

    [Fact]
    public async Task BasisDate_DemoLoginOn_UsesGeneratedOn()
    {
        await using var host = await DemoTestHost.CreateAsync(configure: s => s.AddSingleton(new AuthSettings(true)));
        var runner = host.Services.GetRequiredService<ReportRunner>();

        // 沒有設定時（沒產生過 Demo 資料）退回今天
        (await runner.BasisDateAsync(CancellationToken.None)).Should().Be(DemoTestHost.Today);

        await SetGeneratedOn(host, "2026-09-01");
        (await runner.BasisDateAsync(CancellationToken.None)).Should().Be(new DateOnly(2026, 9, 1));
    }

    [Fact]
    public async Task Preflight_ExistingDemoReport_Conflict()
    {
        await using var host = await DemoTestHost.CreateAsync();
        var name = DemoReports.Names[0];
        host.Db.Context.Set<Report>().Add(new Report { OwnerUserId = "admin", NameI18n = TestI18n.ZhOnly(name), RowVersion = "x" });
        await host.Db.Context.SaveChangesAsync();

        var conflicts = await host.Services.GetRequiredService<DemoPreflight>().ConflictsAsync(CancellationToken.None);
        conflicts.Should().Contain($"報表「{name}」已存在");

        var result = await host.Send(new GenerateDemoDataRequest(DemoTestHost.Today));
        result.IsConflict.Should().BeTrue();
    }

    [Fact]
    public async Task FreshInstall_NoUserReports_OnlyBuiltIns()
    {
        await using var host = await DemoTestHost.CreateAsync();
        (await host.Db.Context.Set<Report>().CountAsync(r => r.BuiltInCode == null)).Should().Be(0);
        (await host.Db.Context.Set<Report>().Select(r => r.BuiltInCode).ToListAsync()).Should().BeEquivalentTo(BuiltInReports.All.Select(b => b.Code));
    }

    [Fact]
    public async Task TaskReport_OverdueUsesBasisDate()
    {
        // 今天 11-20、Demo 資料產生日 11-05：逾期與延遲天數用基準日，與今天無關
        await using var host = await DemoTestHost.CreateAsync(new DateOnly(2026, 11, 20), s => s.AddSingleton(new AuthSettings(true)));
        await SetGeneratedOn(host, "2026-11-05");
        var task = new TaskItem
        {
            Title = "到期 11-04 的待辦", CreatedBy = "admin", DueDate = new DateOnly(2026, 11, 4),
            CreatedTime = new DateTime(2026, 11, 1, 9, 0, 0, DateTimeKind.Unspecified),
        };
        task.Participants.Add(new TaskParticipant { UserId = "admin", Reason = TaskParticipantReason.Creator });
        host.Db.Context.Add(task);
        await host.Db.Context.SaveChangesAsync();
        ReportFieldRef T(long code) => new("main", code, null);
        var d = new ReportDefinition(1, "", null, [], [],
            [new ReportMeasure("late", "countIf", null, new ReportFilter(T(TaskReportFields.Overdue), "eq", System.Text.Json.JsonSerializer.SerializeToElement(true))),
             new ReportMeasure("delay", "sum", T(TaskReportFields.DelayDays), null)],
            [], null, null, [], "table", ReportDatasets.Tasks);

        var result = await host.Services.GetRequiredService<ReportRunner>().RunAsync(d, new ReportRunOptions(null, null), CancellationToken.None);

        result.State.Should().Be("ok", result.Message);
        result.BasisDate.Should().Be(new DateOnly(2026, 11, 5));
        result.BasisIsFrozen.Should().BeTrue();
        result.Total!["late"].Should().Be(1);
        result.Total["delay"].Should().Be(1);
    }

    private static async Task SetGeneratedOn(DemoTestHost host, string value)
    {
        await host.Services.GetRequiredService<ISystemSettingRepository>()
            .SetAsync(SystemSetting.DemoGeneratedOn, value, CancellationToken.None);
        await host.Db.Context.SaveChangesAsync();
    }

    private static string Zh(DynamicModules.Domain.ValueObjects.I18nText t) => t.Resolve("zh-TW");
}

/// <summary>產生 Demo 資料後再過 120 天跑報表，基準日看是否開 Demo 登入。兩個案例都用共用快照的複本。</summary>
internal static class DemoReportsAfter120Days
{
    public static async Task Run(bool demoLogin, string state, bool frozen)
    {
        var clock = new MutableTime(DemoTestHost.Today);
        void Configure(IServiceCollection s)
        {
            s.AddSingleton<IBusinessTime>(clock);
            s.AddActingOverrides();   // 覆寫過的時鐘要重新包 Acting 裝飾器，產生器排程的過去時間才有效（簽核 a3g 的代理設定看營運日）
            s.AddSingleton(new AuthSettings(demoLogin));
        }
        // 兩種都複製共用的產生結果：產生路徑（DemoService、種子、存檔管線）不讀 AuthSettings，Demo 登入只在跑報表時決定基準日
        await using var host = await DemoSnapshot.CreateHostAsync(configure: Configure);
        var report = (await host.Db.Context.Set<Report>().AsNoTracking().ToListAsync()).Single(r => r.NameI18n.Resolve("zh-TW") == "近 90 天訂單狀態分布");

        clock.Today = DemoTestHost.Today.AddDays(120);
        using var _ = ActingScope.Begin("manager01");
        var result = (ReportResult)(await host.Send(new RunReportRequest(report.Id, null, "zh-TW"))).Data!;

        result.State.Should().Be(state);
        result.BasisDate.Should().Be(demoLogin ? DemoTestHost.Today : clock.Today);
        result.BasisIsFrozen.Should().Be(frozen);
    }

    private sealed class MutableTime(DateOnly today) : IBusinessTime
    {
        public DateOnly Today { get; set; } = today;
        public DateTime Now => Today.ToDateTime(new TimeOnly(10, 0));
    }
}

public class DemoReportsDemoLoginOnTests
{
    [Fact]
    public Task Run_120DaysAfterGeneration_DemoLoginOn_FrozenOnGeneratedDay() => DemoReportsAfter120Days.Run(true, "ok", true);
}

public class DemoReportsDemoLoginOffTests
{
    [Fact]
    public Task Run_120DaysAfterGeneration_DemoLoginOff_UsesToday() => DemoReportsAfter120Days.Run(false, "empty", false);

}
