using System.Text.Json;
using ClosedXML.Excel;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.DashboardService.Data;
using DynamicModules.Application.Dynamic.ModuleService.Data;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.ReportService;
using DynamicModules.Application.Dynamic.ReportService.Commands.CreateReport;
using DynamicModules.Application.Dynamic.ReportService.Commands.UpdateReport;
using DynamicModules.Application.Dynamic.ExportService.Queries.ExportRecords;
using DynamicModules.Application.Dynamic.ReportService.Queries.ExportReport;
using DynamicModules.Application.Dynamic.DashboardService.Queries.RunCard;
using DynamicModules.Application.Dynamic.ReportService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Reports;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// s3b3 報表分組小計與前 N 名（設計 §5、§6；T-SB1～T-SB3、T-TN2～T-TN4）。SQL 路徑與記憶體路徑用同一份資料各跑一次，結果必須逐項相同；
/// 小計與每組內前 N 名需要的上層值用前綴重算，不靠相加。合併子模組的報表只走記憶體路徑。
/// </summary>
[Trait("Category", "Postgres")]
public class ReportStructureTests : ReportTestBase
{
    private async Task Prepare()
    {
        await Arrange();
        foreach (var module in new[] { "customer", "order", "shipment" })
            foreach (var f in (await Detail(module)).Blocks.SelectMany(b => b.Fields))
                (await Update(f, f.Config with { IsFilterable = true })).IsSuccess.Should().BeTrue();
        await Svc<ISystemSettingRepository>().SetAsync(SystemSetting.IndexBackfillVersion, RecordIndexer.BackfillVersion, CancellationToken.None);
        await Db.Context.SaveChangesAsync();
    }

    private async Task<long> Seed(string owner, params (FieldResponse Field, object? Value)[] values)
    {
        var id = await Insert("order", owner, values);
        var m = (await Svc<IModuleRepository>().GetByKeyAsync("order", true, CancellationToken.None))!;
        var record = await Db.Context.Set<DynamicModules.Domain.Entities.Dynamic.Record>().SingleAsync(r => r.Id == id);
        var rows = RecordIndexer.Build(m, RecordValueProcessor.Parse(record.ValuesJson), Svc<FieldTypeRegistry>());
        foreach (var row in rows) row.RecordId = id;
        Db.Context.AddRange(rows);
        await Db.Context.SaveChangesAsync();
        return id;
    }

    /// <summary>業務 sales01 五個客戶（50、40、30、20、10）、sales02 兩個客戶（100、10）；客戶放在「備註」欄。</summary>
    private async Task SeedSales()
    {
        foreach (var (customer, amount) in new[] { ("甲", 50m), ("乙", 40m), ("丙", 30m), ("丁", 20m), ("戊", 10m) })
            await Seed("admin", (Sales, "sales01"), (Note, customer), (Amount, amount));
        await Seed("admin", (Sales, "sales02"), (Note, "甲"), (Amount, 100m));
        await Seed("admin", (Sales, "sales02"), (Note, "乙"), (Amount, 10m));
    }

    private List<ReportMeasure> Measures() => [M("n", "countMain"), M("s", "sum", MainF(Amount)), M("a", "avg", MainF(Amount))];

    private async Task<(ReportResult Memory, ReportResult Sql)> Both(ReportDefinition d)
    {
        var options = Svc<ReportOptions>();
        options.Engine = ReportEngineMode.MemoryOnly;
        var memory = await Run(d);
        options.Engine = ReportEngineMode.SqlOnly;
        var sql = await Run(d);
        return (memory, sql);
    }

    private static string Keys(ReportGroupResult g) => string.Join("/", g.GroupKeys);

    /// <summary>兩條路徑的分組（順序、名次、值）、小計、其他逐項相同。</summary>
    private static void ShouldMatch(ReportResult memory, ReportResult sql, string what)
    {
        memory.Engine.Should().Be("memory", what);
        sql.Engine.Should().Be("sql", what);
        sql.State.Should().Be(memory.State, what);
        sql.Total.Should().BeEquivalentTo(memory.Total, what);
        sql.DedupedNote.Should().Be(memory.DedupedNote, what);
        sql.Groups!.Select(Keys).Should().Equal(memory.Groups!.Select(Keys), what);
        sql.Groups!.Select(g => g.Rank).Should().Equal(memory.Groups!.Select(g => g.Rank), what);
        for (var i = 0; i < memory.Groups!.Count; i++) sql.Groups![i].Values.Should().BeEquivalentTo(memory.Groups[i].Values, what);
        JsonSerializer.Serialize(sql.Subtotals).Should().Be(JsonSerializer.Serialize(memory.Subtotals), what);
        JsonSerializer.Serialize(sql.Others).Should().Be(JsonSerializer.Serialize(memory.Others), what);
    }

    private ReportDefinition Grouped(IEnumerable<ReportGroup> groups, ReportTopN? topN = null, bool subtotals = false, List<ReportSort>? sort = null) =>
        Def(groups: [.. groups], measures: Measures(), sort: sort) with { Subtotals = subtotals, TopN = topN };

    // ---- 分組小計 ----

    [Fact]
    public async Task Subtotals_AreRecomputedByPrefix_NotSummedFromChildren_BothEngines()
    {
        await Prepare();
        // 兩筆訂單同時掛甲、乙兩個標籤：依「業務 → 標籤」分組時，下層相加會把一張單算兩次
        await Seed("admin", (Sales, "sales01"), (Tags, new[] { TagA, TagB }), (Amount, 10m));
        await Seed("admin", (Sales, "sales01"), (Tags, new[] { TagA }), (Amount, 5m));
        await Seed("admin", (Sales, "sales02"), (Tags, new[] { TagB }), (Amount, 7m));
        var d = Grouped([G(MainF(Sales)), G(MainF(Tags))], subtotals: true);

        var (memory, sql) = await Both(d);

        ShouldMatch(memory, sql, "subtotals");
        memory.DedupedNote.Should().BeTrue();
        var sales01 = memory.Subtotals!.Single(s => s.Level == 1 && s.Keys[0] == "sales01");
        sales01.Values["n"].Should().Be(2, "sales01 有兩張單；下層 甲 2 ＋ 乙 1 相加會是 3");
        sales01.Values["s"].Should().Be(15m);
        memory.Groups!.Where(g => g.GroupKeys[0] == "sales01").Sum(g => g.Values["n"]!.Value).Should().Be(3);
        // 小計與只依第一層分組重算的結果相同
        var (flat, _) = await Both(Grouped([G(MainF(Sales))]));
        foreach (var s in memory.Subtotals!.Where(s => s.Level == 1))
            s.Values.Should().BeEquivalentTo(flat.Groups!.Single(g => g.GroupKeys[0] == s.Keys[0]).Values);
        memory.Subtotals!.Should().OnlyContain(s => s.Level == 1 && s.Keys.Count == 1 && s.Labels.Count == 1);
    }

    [Fact]
    public async Task Subtotals_ThreeLevels_EveryPrefixLevelHasItsOwn()
    {
        await Prepare();
        await SeedSales();
        var d = Grouped([G(MainF(Sales)), G(MainF(Status)), G(MainF(Note))], subtotals: true);

        var (memory, sql) = await Both(d);

        ShouldMatch(memory, sql, "three levels");
        memory.Subtotals!.Select(s => s.Level).Distinct().Should().BeEquivalentTo([1, 2]);
        memory.Subtotals!.Single(s => s.Level == 1 && s.Keys[0] == "sales01").Values["n"].Should().Be(5);
    }

    [Fact]
    public async Task Subtotals_Sort_IsHierarchical_ParentsBySubtotalValue()
    {
        await Prepare();
        await SeedSales();   // sales01 合計 150（50、40…），sales02 合計 110（100、10）
        var d = Grouped([G(MainF(Sales)), G(MainF(Note))], subtotals: true, sort: [new ReportSort("s", true)]);

        var (memory, sql) = await Both(d);

        ShouldMatch(memory, sql, "hierarchical sort");
        // 扁平排序時 sales02/甲（100）會排第一；階層排序是 sales01（小計 150）整組在前，各自的客戶再依金額排
        memory.Groups!.Select(Keys).Should().Equal("sales01/甲", "sales01/乙", "sales01/丙", "sales01/丁", "sales01/戊", "sales02/甲", "sales02/乙");
        var flat = await Both(d with { Subtotals = false });
        flat.Memory.Groups!.Select(Keys).First().Should().Be("sales02/甲");
    }

    [Fact]
    public async Task Subtotals_NotRequested_NoSubtotalsAndSameGroups()
    {
        await Prepare();
        await SeedSales();
        var (memory, sql) = await Both(Grouped([G(MainF(Sales)), G(MainF(Note))]));

        ShouldMatch(memory, sql, "no subtotals");
        memory.Subtotals.Should().BeNull();
        memory.Others.Should().BeNull();
        memory.Groups!.Should().OnlyContain(g => g.Rank == null);
    }

    [Fact]
    public async Task Subtotals_MergedChild_DedupesOrdersAcrossLines_T_SB1()
    {
        await Prepare();
        // 訂單 A（sales01）有倉庫 X、Y 兩列明細；B（sales01）只有 X；C（sales02）只有 Y
        var a = await Seed("admin", (Sales, "sales01"), (Amount, 100m));
        var b = await Seed("admin", (Sales, "sales01"), (Amount, 50m));
        var c = await Seed("admin", (Sales, "sales02"), (Amount, 70m));
        await Insert("shipment", "admin", (LinkField, a), (Qty, 3), (Warehouse, "X"));
        await Insert("shipment", "admin", (LinkField, a), (Qty, 4), (Warehouse, "Y"));
        await Insert("shipment", "admin", (LinkField, b), (Qty, 5), (Warehouse, "X"));
        await Insert("shipment", "admin", (LinkField, c), (Qty, 6), (Warehouse, "Y"));
        var d = Def(child: Shipments, groups: [G(MainF(Sales)), G(ChildF(Warehouse))],
            measures: [M("orders", "countMain"), M("qty", "sum", ChildF(Qty))], sort: [new ReportSort("qty", true)]) with { Subtotals = true };

        var result = await Run(d);

        result.DedupedNote.Should().BeTrue();
        result.Total!["orders"].Should().Be(3);
        var s1 = result.Subtotals!.Single(s => s.Keys[0] == "sales01");
        s1.Values["orders"].Should().Be(2, "A 有兩個品項，下層相加會是 X 2 ＋ Y 1 ＝ 3");
        s1.Values["qty"].Should().Be(12m);
        // T-SB2：業務依小計排序（sales01 的 12 大於 sales02 的 6），品項在各自業務內排序
        result.Groups!.Select(Keys).Should().Equal("sales01/X", "sales01/Y", "sales02/Y");
        result.Groups!.Where(g => g.GroupKeys[0] == "sales01").Select(g => g.Values["qty"]).Should().Equal(8m, 4m);

        // T-SB2：下鑽小計列（前綴鍵）列出 A、B 的列；沒開小計的報表仍要求完整鍵
        var drilled = await Run(d, drill: ["sales01"]);
        drilled.Groups.Should().BeNull();
        drilled.DetailRows!.Count.Should().Be(3);
        (await Run(d with { Subtotals = false }, drill: ["sales01"])).DetailRows.Should().BeNullOrEmpty();
        (await Run(d, drill: ["sales01", "X"])).DetailRows!.Count.Should().Be(2);
    }

    // ---- 前 N 名 ----

    private static ReportTopN Top(int n, string scope = ReportTopN.Scopes.All, bool others = false, bool desc = true) =>
        new(n, "s", desc, scope, others);

    [Fact]
    public async Task TopN_All_KeepsTiesTogether_BothEngines()
    {
        await Prepare();
        await SeedSales();
        // 再加一位客戶「己」金額與「丙」相同（30）：前 3 名並列，名次 1、2、3、3
        await Seed("admin", (Sales, "sales01"), (Note, "己"), (Amount, 30m));
        var d = Grouped([G(MainF(Note))], Top(3));

        var (memory, sql) = await Both(d);

        ShouldMatch(memory, sql, "tie");
        // 各客戶合計：甲 150、乙 50、丙 30、己 30、丁 20、戊 10
        memory.Groups!.Select(g => (g.GroupKeys[0], g.Rank)).Should().Equal(("甲", 1), ("乙", 2), ("丙", 3), ("己", 3));
        memory.Total!["n"].Should().Be(8, "總計不受前 N 名影響");
    }

    [Fact]
    public async Task TopN_PerParent_KeepsEveryParent_T_TN2()
    {
        await Prepare();
        await SeedSales();
        var d = Grouped([G(MainF(Sales)), G(MainF(Note))], Top(3, ReportTopN.Scopes.PerParent), sort: [new ReportSort("s", true)]);

        var (memory, sql) = await Both(d);

        ShouldMatch(memory, sql, "perParent");
        memory.Groups!.Count(g => g.GroupKeys[0] == "sales01").Should().Be(3);
        memory.Groups!.Count(g => g.GroupKeys[0] == "sales02").Should().Be(2);
        memory.Groups!.Where(g => g.GroupKeys[0] == "sales01").Select(g => (g.GroupKeys[1], g.Rank)).Should().Equal(("甲", 1), ("乙", 2), ("丙", 3));
        memory.Subtotals.Should().BeNull("沒開小計就不輸出，上層只用來排序與算其他");
    }

    [Fact]
    public async Task TopN_PerParent_WithoutSort_OrdersParentsNaturallyAndChildrenByRank()
    {
        await Prepare();
        await SeedSales();
        var d = Grouped([G(MainF(Sales)), G(MainF(Note))], Top(2, ReportTopN.Scopes.PerParent));

        var (memory, sql) = await Both(d);

        ShouldMatch(memory, sql, "perParent rank order");
        memory.Groups!.Select(Keys).Should().Equal("sales01/甲", "sales01/乙", "sales02/甲", "sales02/乙");
    }

    [Fact]
    public async Task TopN_Others_IsTotalMinusShown_AdditiveOnly_BothEngines_T_TN3()
    {
        await Prepare();
        await SeedSales();
        // 依客戶（備註）分組：甲 150、乙 50、丙 30、丁 20、戊 10；前 3 名併其他
        var d = Grouped([G(MainF(Note))], Top(3, others: true));

        var (memory, sql) = await Both(d);

        ShouldMatch(memory, sql, "others");
        var others = memory.Others!.Single();
        others.ParentKeys.Should().BeEmpty();
        others.Values["s"].Should().Be(30m, "總計 260 －前 3 名 230");
        others.Values["n"].Should().Be(2);
        others.Values["a"].Should().BeNull("平均不是可相加的量值，其他列留空");
    }

    [Fact]
    public async Task TopN_Others_PerParent_UsesParentSubtotal_BothEngines()
    {
        await Prepare();
        await SeedSales();
        var d = Grouped([G(MainF(Sales)), G(MainF(Note))], Top(3, ReportTopN.Scopes.PerParent, others: true), subtotals: true);

        var (memory, sql) = await Both(d);

        ShouldMatch(memory, sql, "others perParent");
        var others = memory.Others!.Single();
        others.ParentKeys.Should().Equal("sales01");
        others.Values["s"].Should().Be(30m, "sales01 小計 150 －前 3 名 120");
        memory.Subtotals!.Single(s => s.Keys[0] == "sales01").Values["s"].Should().Be(150m);
    }

    [Fact]
    public async Task TopN_NullByValue_NeverSelected()
    {
        await Prepare();
        await Seed("admin", (Sales, "sales01"), (Note, "甲"), (Amount, 5m));
        await Seed("admin", (Sales, "sales01"), (Note, "乙"));   // 金額空白，加總是 null
        var (memory, sql) = await Both(Grouped([G(MainF(Note))], Top(5)));

        ShouldMatch(memory, sql, "null");
        memory.Groups!.Select(g => g.GroupKeys[0]).Should().Equal("甲");
    }

    [Fact]
    public async Task TopN_Ascending_SmallestFirst()
    {
        await Prepare();
        await SeedSales();
        var (memory, sql) = await Both(Grouped([G(MainF(Note))], Top(2, desc: false)));

        ShouldMatch(memory, sql, "asc");
        memory.Groups!.Select(g => g.GroupKeys[0]).Should().Equal("戊", "丁");
    }

    // ---- 存檔規則與政策（T-TN3、T-TN4）----

    private async Task<ServiceResult> Create(ReportDefinition d) => await Send(new CreateReportRequest(TestI18n.ZhOnly("報表"), d));

    private static string[] Errors(ServiceResult r) => r.Errors!.SelectMany(e => e.Value).ToArray();

    [Fact]
    public async Task Save_OthersOnMergedReport_Rejected_T_TN3()
    {
        await Prepare();
        var merged = Def(child: Shipments, groups: [G(MainF(Sales))], measures: [M("n", "countMain"), M("q", "sum", ChildF(Qty))]) with
        { TopN = new ReportTopN(3, "n", true, ReportTopN.Scopes.All, true) };

        var result = await Create(merged);

        result.IsSuccess.Should().BeFalse();
        Errors(result).Should().ContainSingle(e => e.Contains("其他"));
        (await Create(merged with { TopN = merged.TopN! with { Others = false } })).IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task Save_OthersOnMultiSelectGroup_Rejected()
    {
        await Prepare();
        var multi = Grouped([G(MainF(Tags))], Top(2, others: true));

        (await Create(multi)).IsSuccess.Should().BeFalse();
        (await Create(Grouped([G(MainF(Sales))], Top(2, others: true)))).IsSuccess.Should().BeTrue();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1001)]
    public async Task Save_TopNOutsideTechnicalRange_Rejected(int n)
    {
        await Prepare();
        var result = await Create(Grouped([G(MainF(Note))], Top(n)));

        result.IsSuccess.Should().BeFalse();
        Errors(result).Should().ContainSingle(e => e.Contains("前 N 名的 N 必須介於 1 到 100"));
    }

    [Fact]
    public async Task Save_StructureShape_Rules()
    {
        await Prepare();
        (await Create(Grouped([G(MainF(Sales))], subtotals: true))).IsSuccess.Should().BeFalse("小計要兩個以上分組");
        (await Create(Grouped([G(MainF(Sales))], Top(3, ReportTopN.Scopes.PerParent)))).IsSuccess.Should().BeFalse("每組內前 N 名要兩個以上分組");
        (await Create(Grouped([G(MainF(Sales))], new ReportTopN(3, "nope", true, ReportTopN.Scopes.All, false)))).IsSuccess.Should().BeFalse("排名量值要存在");
        (await Create(Grouped([G(MainF(Sales)), G(MainF(Note))], Top(3, ReportTopN.Scopes.PerParent), subtotals: true))).IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task Policy_MaxTopN_LoweredOnlyBlocksRaisingN_T_TN4()
    {
        await Prepare();
        var created = await Create(Grouped([G(MainF(Note))], Top(60)));
        created.IsSuccess.Should().BeTrue("出廠上限 100");
        var id = ((ReportDetail)created.Data!).Id;

        (await Send(new UpdateSystemPolicyRequest(PolicyCatalog.ReportMaxTopN.Code, JsonSerializer.SerializeToElement(50)))).IsSuccess.Should().BeTrue();

        var fresh = await Create(Grouped([G(MainF(Note))], Top(60)));
        fresh.IsSuccess.Should().BeFalse();
        Errors(fresh).Should().ContainSingle(e => e.Contains("1 到 50"));
        // 既有 N＝60 的報表照常執行、改名或不加大 N 都能存，加大 N 才被擋
        var run = await Run(Grouped([G(MainF(Note))], Top(60)));
        run.State.Should().BeOneOf("ok", "empty");
        var same = Grouped([G(MainF(Note))], Top(60));
        (await Send(new UpdateReportRequest(id, TestI18n.ZhOnly("改名"), same))).IsSuccess.Should().BeTrue();
        (await Send(new UpdateReportRequest(id, TestI18n.ZhOnly("改名"), Grouped([G(MainF(Note))], Top(70))))).IsSuccess.Should().BeFalse();
        (await Send(new UpdateReportRequest(id, TestI18n.ZhOnly("改名"), Grouped([G(MainF(Note))], Top(40))))).IsSuccess.Should().BeTrue();
    }

    [Fact]
    public void Policy_MaxTopN_DashboardCard_SameSourceAndRaiseOnly_T_TN4()
    {
        var limits = new ReportLimits(500, 1000, 3650, 50);
        DashboardCard Card(string id, int n) =>
            new(id, 1, null, "bar", 0, 0, 6, 4, CardOptions.None with { TopN = n });
        var errors = DashboardRules.CheckLayout(new DashboardLayout([Card("a", 60)]), limits, 40);
        errors.Should().ContainSingle().Which.Resolve("zh-TW").Should().Contain("1 到 50");

        var existing = new DashboardLayout([Card("a", 60)]);
        DashboardRules.CheckLayout(existing, limits, 40, 1, existing.Cards).Should().BeEmpty("既有 N＝60 的卡片照常存");
        DashboardRules.CheckLayout(new DashboardLayout([Card("a", 70)]), limits, 40, 1, existing.Cards).Should().NotBeEmpty("加大才檢查");
        DashboardRules.CheckLayout(new DashboardLayout([Card("a", 0)]), limits, 40).Should().NotBeEmpty();
    }
    /// <summary>T-SB3：Excel 匯出與畫面同一份資料——名次欄、小計列（粗體）接在每個上層分組之後、其他列、總計；列順序與數字逐列相同。</summary>
    [Fact]
    public async Task Export_RowsMatchScreen_RankSubtotalOthersBold_T_SB3()
    {
        await Prepare();
        await SeedSales();
        var d = Grouped([G(MainF(Sales)), G(MainF(Note))], Top(2, ReportTopN.Scopes.PerParent, others: true), subtotals: true);
        var id = ((ReportDetail)(await Create(d)).Data!).Id;
        var screen = await Run(d);

        var r = await Send(new ExportReportRequest(id, "zh-TW"));
        r.IsSuccess.Should().BeTrue(r.Message);
        using var wb = new XLWorkbook(new MemoryStream(((ExportFile)r.Data!).Content));
        var ws = wb.Worksheets.Single();
        var rows = ws.RowsUsed().Skip(1).ToList();

        ws.Row(1).Cell(1).GetString().Should().Be("名次");
        // 每位業務：至多前 2 名、其他、小計；最後是總計（sales01 五個客戶、sales02 兩個客戶 → sales02 沒有被截掉的，不出現其他列）
        var labels = rows.Select(x => x.Cell(2).GetString() + "|" + x.Cell(3).GetString()).ToList();
        labels.Last().Should().Be("總計|");
        rows.Where(x => x.Cell(2).GetString().EndsWith("小計")).Should().HaveCount(2).And.OnlyContain(x => x.Style.Font.Bold);
        rows.Where(x => !x.Cell(2).GetString().EndsWith("小計")).Should().OnlyContain(x => !x.Style.Font.Bold);
        rows.Count(x => x.Cell(2).GetString() == "其他").Should().Be(1);
        rows.Select(x => x.Cell(1).GetString()).Where(v => v != "").Should().Equal(screen.Groups!.Select(g => g.Rank!.Value.ToString()));
        var sub = screen.Subtotals!.Single(s => s.Keys.SequenceEqual(["sales01"]));
        var subRow = rows.Single(x => x.Cell(2).GetString() == $"{sub.Labels[0]} 小計");
        subRow.Cell(4).GetDouble().Should().Be((double)sub.Values["n"]!.Value);
    }

    /// <summary>T-TN4：卡片的 N 名次並列時一起列出（第 3 名並列 → 4 組），總計仍是全部分組。</summary>
    [Fact]
    public async Task Card_TopN_TiedRanksListedTogether_T_TN4()
    {
        await Prepare();
        foreach (var (customer, amount) in new[] { ("甲", 50m), ("乙", 40m), ("丙", 30m), ("丁", 30m), ("戊", 10m) })
            await Seed("admin", (Sales, "sales01"), (Note, customer), (Amount, amount));
        var d = Def(groups: [G(MainF(Note))], measures: [M("s", "sum", MainF(Amount))], sort: null);
        var reportId = ((ReportDetail)(await Create(d)).Data!).Id;
        var layout = new DashboardLayout([new("c1", reportId, null, "bar", 0, 0, 6, 4, CardOptions.None with { TopN = 3 })]);
        var dashboard = new Dashboard { NameI18n = TestI18n.ZhOnly("板"), LayoutJson = DashboardLayout.Serialize(layout), OwnerUserId = "admin" };
        Db.Context.Add(dashboard);
        await Db.Context.SaveChangesAsync();

        var result = (ReportResult)(await Send(new RunCardRequest(dashboard.Id, "c1", null, "zh-TW"))).Data!;

        result.Groups!.Should().HaveCount(4, "第 3 名並列的兩組一起列出");
        result.Total!["s"].Should().Be(160m, "總計是全部分組");
    }
    /// <summary>報表自己設了前 N 名、卡片開累計占比又沒設卡片 N：分母仍是全部分組合計，最後一格不會到 100%。</summary>
    [Fact]
    public async Task Card_Cumulative_WithReportTopN_DenominatorIsAllGroups()
    {
        await Prepare();
        await SeedSales();   // 甲 150、乙 50、丙 30、丁 20、戊 10，合計 260
        var d = Def(groups: [G(MainF(Note))], measures: [M("s", "sum", MainF(Amount))]) with { TopN = Top(2) };
        var reportId = ((ReportDetail)(await Create(d)).Data!).Id;
        var layout = new DashboardLayout([new("c1", reportId, null, "bar", 0, 0, 6, 4, CardOptions.None with { Cumulative = true })]);
        var dashboard = new Dashboard { NameI18n = TestI18n.ZhOnly("板"), LayoutJson = DashboardLayout.Serialize(layout), OwnerUserId = "admin" };
        Db.Context.Add(dashboard);
        await Db.Context.SaveChangesAsync();

        var result = (ReportResult)(await Send(new RunCardRequest(dashboard.Id, "c1", null, "zh-TW"))).Data!;

        result.Groups!.Should().HaveCount(2);
        result.Cumulative!.Last()!.Value.Should().BeApproximately(200m / 260m * 100m, 0.01m);
    }
}
