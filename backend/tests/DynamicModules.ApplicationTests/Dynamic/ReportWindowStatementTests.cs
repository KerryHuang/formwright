using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using ClosedXML.Excel;
using DynamicModules.Application.Dynamic.ExportService.Queries.ExportRecords;
using DynamicModules.Application.Dynamic.ModuleService.Data;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.ReportService;
using DynamicModules.Application.Dynamic.ReportService.Commands.CreateReport;
using DynamicModules.Application.Dynamic.ReportService.Commands.UpdateReport;
using DynamicModules.Application.Dynamic.ReportService.Data;
using DynamicModules.Application.Dynamic.ReportService.Queries.ExportReport;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Reports;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.Persistence.Repositories.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// s3b4 量值期間（設計 §7；T-WN1～T-WN4）與列結構（設計 §8；T-ST1～T-ST3、T-ST5～T-ST9）。
/// SQL 路徑與記憶體路徑用同一份資料各跑一次，結果必須逐格相同；SqlOnly 不能出現退回原因（T-ST7）。
/// </summary>
[Trait("Category", "Postgres")]
public class ReportWindowStatementTests : ReportTestBase
{
    private static readonly (DateOnly From, DateOnly To) October = (new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 31));

    private async Task Prepare()
    {
        await Arrange();
        foreach (var module in new[] { "customer", "order", "shipment" })
            foreach (var f in (await Detail(module)).Blocks.SelectMany(b => b.Fields))
                (await Update(f, f.Config with { IsFilterable = true })).IsSuccess.Should().BeTrue();
        await Svc<ISystemSettingRepository>().SetAsync(SystemSetting.IndexBackfillVersion, RecordIndexer.BackfillVersion, CancellationToken.None);
        await Db.Context.SaveChangesAsync();
    }

    private async Task<long> Seed(string due, string note, decimal amount, string? status = null)
    {
        var values = new List<(FieldResponse, object?)> { (Due, due), (Note, note), (Amount, amount) };
        if (status is not null) values.Add((Status, status));
        var id = await Insert("order", "admin", [.. values]);
        var m = (await Svc<IModuleRepository>().GetByKeyAsync("order", true, CancellationToken.None))!;
        var record = await Db.Context.Set<DynamicModules.Domain.Entities.Dynamic.Record>().SingleAsync(r => r.Id == id);
        var rows = RecordIndexer.Build(m, RecordValueProcessor.Parse(record.ValuesJson), Svc<FieldTypeRegistry>());
        foreach (var row in rows) row.RecordId = id;
        Db.Context.AddRange(rows);
        await Db.Context.SaveChangesAsync();
        return id;
    }

    /// <summary>出貨（order 的明細）：直接寫表不經新增流程，索引自己補，Auto 路徑的縮小載入才找得到這筆子記錄。</summary>
    private async Task SeedShipment(long order, params (FieldResponse Field, object? Value)[] values)
    {
        var id = await Insert("shipment", "admin", [(LinkField, order), .. values]);
        var m = (await Svc<IModuleRepository>().GetByKeyAsync("shipment", true, CancellationToken.None))!;
        var record = await Db.Context.Set<DynamicModules.Domain.Entities.Dynamic.Record>().SingleAsync(r => r.Id == id);
        var rows = RecordIndexer.Build(m, RecordValueProcessor.Parse(record.ValuesJson), Svc<FieldTypeRegistry>())
            .Where(i => i.FieldId != LinkField.Id).ToList(); // 明細關係欄位的索引 Insert 已經補了
        foreach (var row in rows) row.RecordId = id;
        Db.Context.AddRange(rows);
        await Db.Context.SaveChangesAsync();
    }

    private async Task<ReportResult> RunWith(ReportDefinition d, ReportEngineMode engine, ReportRunOptions? o = null)
    {
        Svc<ReportOptions>().Engine = engine;
        return await Svc<ReportRunner>().RunAsync(d, o ?? new ReportRunOptions(null, null, Window: October), CancellationToken.None);
    }

    private async Task<(ReportResult Memory, ReportResult Sql)> Both(ReportDefinition d, ReportRunOptions? o = null) =>
        (await RunWith(d, ReportEngineMode.MemoryOnly, o), await RunWith(d, ReportEngineMode.SqlOnly, o));

    private static ReportMeasure W(string id, string kind, ReportFieldRef? field, ReportWindow? window, ReportFilter? cond = null) =>
        new(id, kind, field, cond, Window: window);

    private static readonly ReportWindow Opening = new("beginning", "beforeRangeStart"), Closing = new("beginning", "rangeEnd"),
        YearToDate = new("fiscalYearStart", "rangeEnd"), YearToOpening = new("fiscalYearStart", "beforeRangeStart");

    // ---- 量值期間 ----

    private ReportDefinition Inventory() => Def(groups: [G(MainF(Note))], primary: MainF(Due), range: new ReportDateRange("thisMonth", null), measures:
    [
        W("open", "sum", MainF(Amount), Opening),
        W("in", "sum", MainF(Amount), null, F(MainF(Amount), "gt", 0)),
        W("out", "sum", MainF(Amount), null, F(MainF(Amount), "lt", 0)),
        W("close", "sum", MainF(Amount), Closing),
    ]);

    [Fact]
    public async Task Windows_OpeningInOutClosing_BothEngines_T_WN1()
    {
        await Prepare();
        await Seed("2026-09-10", "X", 10);
        await Seed("2026-10-05", "X", 5);
        await Seed("2026-10-20", "X", -3);
        await Seed("2026-11-02", "X", 4);
        await Seed("2026-11-03", "Y", 7);   // 區間之後才有資料的分組不出現

        var (memory, sql) = await Both(Inventory());

        foreach (var r in new[] { memory, sql })
        {
            r.State.Should().Be("ok");
            var x = r.Groups!.Single();
            x.GroupKeys.Should().Equal("X");
            x.Values["open"].Should().Be(10);
            x.Values["in"].Should().Be(5);
            x.Values["out"].Should().Be(-3);
            x.Values["close"].Should().Be(12);
            r.Total!["close"].Should().Be(12);
        }
        memory.Engine.Should().Be("memory");
        sql.Engine.Should().Be("sql");
        sql.FallbackReasons.Should().BeEmpty();
        sql.Groups!.Single().Values.Should().BeEquivalentTo(memory.Groups!.Single().Values);
    }

    [Fact]
    public async Task Windows_GroupOnlyInOpening_ShowsEmptyCollectionValuesForOtherWindows()
    {
        await Prepare();
        await Seed("2026-08-10", "Z", 50);
        await Seed("2026-10-05", "X", 5);

        var (memory, sql) = await Both(Inventory());

        foreach (var r in new[] { memory, sql })
        {
            var z = r.Groups!.Single(g => g.GroupKeys[0] == "Z");
            z.Values["open"].Should().Be(50);
            z.Values["in"].Should().BeNull("本期沒有資料：加總空白");
            z.Values["close"].Should().Be(50);
        }
    }

    [Fact]
    public async Task Windows_FiscalYear_FollowsPolicy_T_WN2()
    {
        await Prepare();
        await Seed("2026-03-01", "X", 1);
        await Seed("2026-07-15", "X", 10);
        await Seed("2026-10-05", "X", 100);
        var d = Def(groups: [G(MainF(Note))], primary: MainF(Due), measures:
            [W("ytd", "sum", MainF(Amount), YearToDate), W("ytdOpening", "sum", MainF(Amount), YearToOpening)]);

        var factory = await RunWith(d, ReportEngineMode.SqlOnly);
        factory.Groups!.Single().Values["ytd"].Should().Be(111, "出廠 1 月：2026/1/1–10/31");
        factory.Groups!.Single().Values["ytdOpening"].Should().Be(11);

        (await Send(new UpdateSystemPolicyRequest(PolicyCatalog.CalendarFiscalYearStartMonth.Code, JsonSerializer.SerializeToElement(7)))).IsSuccess.Should().BeTrue();
        Svc<IPolicyReader>().Invalidate();
        var (memory, sql) = await Both(d);
        foreach (var r in new[] { memory, sql })
        {
            r.Groups!.Single().Values["ytd"].Should().Be(110, "7 月起：2026/7/1–10/31");
            r.Groups!.Single().Values["ytdOpening"].Should().Be(10);
        }
    }

    [Fact]
    public async Task Windows_Validation_NeedsDateRange_T_WN3()
    {
        await Prepare();
        var withoutRange = Inventory() with { DateRange = null };
        var created = await Send(new CreateReportRequest(TestI18n.ZhOnly("進出存"), withoutRange));
        created.IsSuccess.Should().BeFalse();
        JsonSerializer.Serialize(created.Errors, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }).Should().Contain("需要日期區間");
        var withoutPrimary = Inventory() with { PrimaryDateField = null };
        (await Send(new CreateReportRequest(TestI18n.ZhOnly("進出存"), withoutPrimary))).IsSuccess.Should().BeFalse();
        (await Send(new CreateReportRequest(TestI18n.ZhOnly("進出存"), Inventory()))).IsSuccess.Should().BeTrue();
        var bad = Inventory() with { Measures = [W("x", "sum", MainF(Amount), new ReportWindow("rangeStart", "beforeRangeStart"))] };
        (await Send(new CreateReportRequest(TestI18n.ZhOnly("進出存"), bad))).IsSuccess.Should().BeFalse();
    }

    [Fact]
    public async Task Windows_CardCompare_EachPeriodUsesItsOwnWindow_T_WN4()
    {
        await Prepare();
        await Seed("2026-08-10", "X", 10);
        await Seed("2026-09-10", "X", 20);
        await Seed("2026-10-10", "X", 30);
        var d = Def(primary: MainF(Due), range: new ReportDateRange("thisMonth", null), measures: [W("close", "sum", MainF(Amount), Closing)]);

        var september = await RunWith(d, ReportEngineMode.SqlOnly, new ReportRunOptions(null, null, Window: (new DateOnly(2026, 9, 1), new DateOnly(2026, 9, 30))));
        var october = await RunWith(d, ReportEngineMode.SqlOnly);

        september.Total!["close"].Should().Be(30, "9 月底累計：10 + 20");
        october.Total!["close"].Should().Be(60);
    }

    [Fact]
    public async Task Windows_Drill_UsesTheWindowOfTheClickedMeasure_Section7_3()
    {
        await Prepare();
        await Seed("2026-09-10", "X", 10);
        await Seed("2026-10-05", "X", 5);
        var d = Inventory() with { Columns = [MainF(Note), MainF(Due)] };

        foreach (var engine in new[] { ReportEngineMode.MemoryOnly, ReportEngineMode.Auto })
        {
            var opening = await RunWith(d, engine, new ReportRunOptions(null, ["X"], Window: October, DrillMeasureId: "open"));
            opening.DetailRows.Should().ContainSingle("點期初累計那格：只有 9 月的記錄");
            var closing = await RunWith(d, engine, new ReportRunOptions(null, ["X"], Window: October, DrillMeasureId: "close"));
            closing.DetailRows.Should().HaveCount(2);
        }
    }

    // ---- 列結構 ----

    private static I18nText T(string text) => TestI18n.ZhOnly(text);

    private ReportLine Heading(string id, string label) => new(id, ReportLine.Types.Heading, T(label), null, null, null, null, false, 0, false, "number", null);

    private ReportLine Data(string id, string label, List<ReportFilter>? filters, ReportExpand? expand = null, bool negate = false, int indent = 1, ReportFieldRef? valueField = null) =>
        new(id, ReportLine.Types.Data, T(label), filters, valueField, expand, null, negate, indent, false, "number", null);

    private ReportLine Formula(string id, string label, string expression, string format = "number", bool bold = true) =>
        new(id, ReportLine.Types.Formula, T(label), null, null, null, expression, false, 0, bold, format, null);

    private ReportDefinition Statement(List<ReportLine> lines, ReportColumnGroup? columnGroup = null, ReportWindow? window = null) =>
        Def(primary: MainF(Due), range: new ReportDateRange("thisMonth", null), measures: [W("s", "sum", MainF(Amount), window)]) with
        { Layout = new ReportLayout(ReportLayout.Kinds.Statement, columnGroup, lines), Viz = "table" };

    /// <summary>收入（狀態＝進行中，兩個科目 600、400，另有一個本期為 0 的科目）、成本（狀態＝已完成，金額為負）、費用（備註＝E1，沒有狀態）。</summary>
    private async Task SeedIncome()
    {
        await Seed("2026-10-05", "A1", 600, OptOpen);
        await Seed("2026-10-06", "A2", 400, OptOpen);
        await Seed("2026-10-07", "A3", 0, OptOpen);
        await Seed("2026-10-08", "C1", -600, OptDone);
        await Seed("2026-10-09", "E1", -250);
    }

    private List<ReportLine> IncomeLines(bool hideZero = true) =>
    [
        Heading("h", "損益"),
        Data("rev", "營業收入", [F(MainF(Status), "eq", OptOpen)], new ReportExpand(MainF(Note), hideZero)),
        Data("cogs", "營業成本", [F(MainF(Status), "eq", OptDone)], negate: true),
        Formula("gp", "營業毛利", "{rev} - {cogs}"),
        Data("opex", "營業費用", [F(MainF(Note), "eq", "E1")], negate: true),
        Formula("op", "營業利益", "{gp} - {opex}"),
        Formula("margin", "毛利率", "{gp} / {rev}", "percent"),
    ];

    private static StatementLine Line(ReportResult r, string id) => r.Statement!.Lines.Single(l => l.Id == id);

    [Fact]
    public async Task Statement_IncomeNumbers_BothEnginesIdentical_T_ST1_T_ST7()
    {
        await Prepare();
        await SeedIncome();

        var (memory, sql) = await Both(Statement(IncomeLines()));

        foreach (var r in new[] { memory, sql })
        {
            r.State.Should().Be("ok");
            r.Groups.Should().BeNull();
            r.Total.Should().BeNull();
            Line(r, "h").Values.Should().BeEmpty();
            Line(r, "rev").Values.Should().Equal(new decimal?[] { 1000 });
            Line(r, "rev").Children!.Select(c => (c.Label, c.Values[0])).Should().Equal(("A1", (decimal?)600), ("A2", 400));
            Line(r, "cogs").Values.Should().Equal(new decimal?[] { 600 });
            Line(r, "gp").Values.Should().Equal(new decimal?[] { 400 });
            Line(r, "opex").Values.Should().Equal(new decimal?[] { 250 });
            Line(r, "op").Values.Should().Equal(new decimal?[] { 150 });
            Line(r, "margin").Values.Should().Equal(new decimal?[] { 0.4m });
        }
        memory.Engine.Should().Be("memory");
        sql.Engine.Should().Be("sql");
        sql.FallbackReasons.Should().BeEmpty("T-ST7：SqlOnly 不出現退回原因");
        JsonSerializer.Serialize(sql.Statement).Should().Be(JsonSerializer.Serialize(memory.Statement));
    }

    [Fact]
    public async Task Statement_ExpandHideZero_T_ST3()
    {
        await Prepare();
        await SeedIncome();

        var (hidden, hiddenSql) = await Both(Statement(IncomeLines(hideZero: true)));
        var (shown, shownSql) = await Both(Statement(IncomeLines(hideZero: false)));

        foreach (var r in new[] { hidden, hiddenSql }) Line(r, "rev").Children!.Select(c => c.Label).Should().Equal("A1", "A2");
        foreach (var r in new[] { shown, shownSql })
        {
            Line(r, "rev").Children!.Select(c => c.Label).Should().Equal("A1", "A2", "A3");
            Line(r, "rev").Children![2].Values[0].Should().Be(0);
        }
    }

    [Fact]
    public async Task Statement_ColumnGroup_MonthsAndTotalColumn_T_ST2()
    {
        await Prepare();
        await Seed("2026-08-05", "A1", 10, OptOpen);
        await Seed("2026-09-05", "A1", 20, OptOpen);
        await Seed("2026-10-05", "A1", 30, OptOpen);
        await Seed("2026-10-06", "A2", 5, OptOpen);
        await Seed("2026-10-07", "C1", 9, OptDone);
        var lines = new List<ReportLine>
        {
            Data("rev", "收入", [F(MainF(Status), "eq", OptOpen)], new ReportExpand(MainF(Note), true)),
            Data("cogs", "成本", [F(MainF(Status), "eq", OptDone)]),
            Formula("gp", "毛利", "{rev} - {cogs}"),
        };
        var d = Statement(lines, new ReportColumnGroup(MainF(Due), "month"));
        var o = new ReportRunOptions(null, null, Window: (new DateOnly(2026, 8, 1), new DateOnly(2026, 10, 31)));

        var (memory, sql) = await Both(d, o);

        foreach (var r in new[] { memory, sql })
        {
            r.Statement!.Columns.Select(c => c.Key).Should().Equal("2026-08", "2026-09", "2026-10", ReportRunner.TotalColumnKey);
            Line(r, "rev").Values.Should().Equal(new decimal?[] { 10, 20, 35, 65 });
            Line(r, "rev").Children!.Single(c => c.Label == "A1").Values.Should().Equal(new decimal?[] { 10, 20, 30, 60 });
            Line(r, "rev").Children!.Single(c => c.Label == "A2").Values.Should().Equal(new decimal?[] { null, null, 5, 5 });
            Line(r, "cogs").Values.Should().Equal(new decimal?[] { null, null, 9, 9 });
            Line(r, "gp").Values.Should().Equal(new decimal?[] { 10, 20, 26, 56 }, "成本沒有資料的月份加總當 0（s3c I-59），合計欄獨立計算");
        }
        // 合計欄等於獨立重算的值
        var independent = await RunWith(Def(primary: MainF(Due), measures: [M("s", "sum", MainF(Amount))], filters: [F(MainF(Status), "eq", OptOpen)]), ReportEngineMode.SqlOnly, o);
        Line(sql, "rev").Values.Last().Should().Be(independent.Total!["s"]);
        JsonSerializer.Serialize(sql.Statement).Should().Be(JsonSerializer.Serialize(memory.Statement));
    }

    /// <summary>
    /// s3c I-59：公式引用的資料列沒有資料時，加總量值當 0（空集合的和），公式照算；資料列本身照常空白。
    /// 平均之類的量值沒有資料就沒有值，公式仍是空白；除以 0 仍是空白。
    /// </summary>
    [Fact]
    public async Task Statement_Formula_EmptySumLineCountsAsZero_LineItselfStaysBlank()
    {
        await Prepare();
        await Seed("2026-10-05", "A1", 600, OptOpen);
        var lines = new List<ReportLine>
        {
            Data("rev", "收入", [F(MainF(Status), "eq", OptOpen)]),
            Data("cogs", "成本", [F(MainF(Status), "eq", OptDone)]),
            Formula("gp", "毛利", "{rev} - {cogs}"),
            Formula("ratio", "成本率", "{cogs} / {gp}", "percent"),
            Formula("inverse", "收入對成本", "{rev} / {cogs}"),
        };

        var (memory, sql) = await Both(Statement(lines));

        foreach (var r in new[] { memory, sql })
        {
            Line(r, "cogs").Values.Should().Equal(new decimal?[] { null }, "資料列本身照常空白");
            Line(r, "gp").Values.Should().Equal(new decimal?[] { 600 });
            Line(r, "ratio").Values.Should().Equal(new decimal?[] { 0 });
            Line(r, "inverse").Values.Should().Equal(new decimal?[] { null }, "除以 0 仍是空白");
        }
        JsonSerializer.Serialize(sql.Statement).Should().Be(JsonSerializer.Serialize(memory.Statement));

        var avg = Def(primary: MainF(Due), range: new ReportDateRange("thisMonth", null), measures: [W("a", "avg", MainF(Amount), null)]) with
        { Layout = new ReportLayout(ReportLayout.Kinds.Statement, null, lines), Viz = "table" };
        var (avgMemory, avgSql) = await Both(avg);
        foreach (var r in new[] { avgMemory, avgSql })
            Line(r, "gp").Values.Should().Equal(new decimal?[] { null }, "平均沒有資料就沒有值，不當 0");
    }

    /// <summary>
    /// s3c I-59 修正：只有「該格零筆來源」的加總當 0；有來源記錄但數值全部未填（或不可計算）時是未知，引用它的公式維持空白，
    /// 不把未知的成本當成零成本。量值自己的條件也算在來源內：記錄存在但不符合量值條件，仍是零筆來源。兩條路徑逐格相同。
    /// </summary>
    [Fact]
    public async Task Statement_Formula_SourceExistsButValuesMissing_StaysBlank_OnlyEmptySourceCountsAsZero()
    {
        await Prepare();
        await Seed("2026-09-05", "A1", 10, OptOpen);
        await Seed("2026-10-05", "A1", 600, OptOpen);
        await Seed("2026-10-06", "C1", 100, OptDone);   // 有成本記錄，牌價未填

        // 欄分組：九月成本零筆來源 → 毛利 10；十月成本有記錄但牌價未填 → 毛利空白；合計欄同十月
        var byMonth = new List<ReportLine>
        {
            Data("rev", "收入", [F(MainF(Status), "eq", OptOpen)]),
            Data("cost", "成本（牌價）", [F(MainF(Status), "eq", OptDone)], valueField: MainF(Price)),
            Formula("gp", "毛利", "{rev} - {cost}"),
        };
        var o = new ReportRunOptions(null, null, Window: (new DateOnly(2026, 9, 1), new DateOnly(2026, 10, 31)));
        var (memory, sql) = await Both(Statement(byMonth, new ReportColumnGroup(MainF(Due), "month")), o);
        foreach (var r in new[] { memory, sql })
        {
            Line(r, "cost").Values.Should().Equal(new decimal?[] { null, null, null });
            Line(r, "gp").Values.Should().Equal(new decimal?[] { 10, null, null }, "十月與合計有成本記錄但數值未知，不當 0");
        }
        JsonSerializer.Serialize(sql.Statement).Should().Be(JsonSerializer.Serialize(memory.Statement));

        // 多量值：牌價欄（收入、成本都有記錄、全未填）→ 空白；大額欄（量值條件 > 1000，沒有記錄符合）→ 零筆來源當 0
        var lines = new List<ReportLine>
        {
            Data("rev", "收入", [F(MainF(Status), "eq", OptOpen)]),
            Data("cost", "成本", [F(MainF(Status), "eq", OptDone)]),
            Formula("gp", "毛利", "{rev} - {cost}"),
        };
        var multi = MultiMeasureStatement(lines, measures: [M("s", "sum", MainF(Amount)), M("p", "sum", MainF(Price)), M("big", "sum", MainF(Amount), F(MainF(Amount), "gt", 1000))]);
        var (multiMemory, multiSql) = await Both(multi);
        foreach (var r in new[] { multiMemory, multiSql })
        {
            Line(r, "gp").Values.Should().Equal(new decimal?[] { 500, null, 0 });
            Line(r, "cost").Values.Should().Equal(new decimal?[] { 100, null, null }, "資料列本身照常空白");
        }
        multiSql.FallbackReasons.Should().BeEmpty();
        JsonSerializer.Serialize(multiSql.Statement).Should().Be(JsonSerializer.Serialize(multiMemory.Statement));
    }

    /// <summary>
    /// s3c I-59 修正第三輪：來源筆數數的是加總實際看的記錄。合併子模組時，加總子模組欄位、條件用主模組欄位：
    /// 符合條件的主記錄沒有任何子記錄 → 成本零筆來源，公式當 0；有子記錄但單價全未填 → 空白。
    /// 合併報表 SQL 不支援，Auto 退回記憶體路徑，兩者逐格相同。
    /// </summary>
    [Fact]
    public async Task Statement_MergedChildSum_SourcesAreTheChildRows()
    {
        await Prepare();
        var order = await Seed("2026-10-05", "A1", 600, OptDone);
        var lines = new List<ReportLine>
        {
            Data("rev", "收入", null, valueField: MainF(Amount)),
            Data("cost", "成本", null),
            Formula("gp", "毛利", "{rev} - {cost}"),
        };
        var d = Def(Shipments, primary: MainF(Due), range: new ReportDateRange("thisMonth", null),
            measures: [W("s", "sum", ChildF(ShipPrice), null, F(MainF(Status), "eq", OptDone))]) with
        { Layout = new ReportLayout(ReportLayout.Kinds.Statement, null, lines), Viz = "table" };

        var memory = await RunWith(d, ReportEngineMode.MemoryOnly);
        var auto = await RunWith(d, ReportEngineMode.Auto);
        foreach (var r in new[] { memory, auto })
        {
            Line(r, "rev").Values.Should().Equal(new decimal?[] { 600 });
            Line(r, "gp").Values.Should().Equal(new decimal?[] { 600 }, "主記錄沒有子記錄：成本零筆來源，當 0");
        }
        auto.FallbackReasons.Should().Contain("mergedNotSupported");
        JsonSerializer.Serialize(auto.Statement).Should().Be(JsonSerializer.Serialize(memory.Statement));

        await SeedShipment(order, (Qty, 1), (Warehouse, "X"));   // 子記錄存在、單價未填
        foreach (var r in new[] { await RunWith(d, ReportEngineMode.MemoryOnly), await RunWith(d, ReportEngineMode.Auto) })
            Line(r, "gp").Values.Should().Equal(new decimal?[] { null }, "有子記錄但單價未知，不當 0");
    }

    /// <summary>
    /// 資料列改用主模組欄位時，原本加總子模組欄位的子模組條件不適用（Y1），來源筆數也跟著不套：
    /// 主記錄存在、牌價未填 → 未知，公式空白（不因子記錄不符合條件就當 0）。
    /// </summary>
    [Fact]
    public async Task Statement_ValueFieldSwitchesToMain_SourcesFollowTheSwitchedSum()
    {
        await Prepare();
        var order = await Seed("2026-10-05", "A1", 600, OptOpen);
        await SeedShipment(order, (Qty, 1), (Warehouse, "Y"), (ShipPrice, 5));
        var lines = new List<ReportLine>
        {
            Data("x", "X 倉出貨", null),
            Data("price", "牌價", null, valueField: MainF(Price)),
            Formula("f", "牌價減 X 倉", "{price} - {x}"),
        };
        var d = Def(Shipments, primary: MainF(Due), range: new ReportDateRange("thisMonth", null),
            measures: [W("s", "sum", ChildF(ShipPrice), null, F(ChildF(Warehouse), "eq", "X"))]) with
        { Layout = new ReportLayout(ReportLayout.Kinds.Statement, null, lines), Viz = "table" };

        foreach (var r in new[] { await RunWith(d, ReportEngineMode.MemoryOnly), await RunWith(d, ReportEngineMode.Auto) })
        {
            Line(r, "price").Values.Should().Equal(new decimal?[] { null });
            Line(r, "f").Values.Should().Equal(new decimal?[] { null }, "主記錄存在但牌價未知；X 倉零筆來源當 0 也不能讓結果變成 0");
        }
    }

    /// <summary>修正第三輪必修 2：公開量值 Id 長得像內部伴隨量值也照常是欄，不被移除、不和伴隨量值撞鍵。</summary>
    [Fact]
    public async Task Statement_PublicMeasureIdsThatLookInternal_StayColumns()
    {
        await Prepare();
        await Seed("2026-10-05", "A1", 600, OptOpen);
        var lines = new List<ReportLine>
        {
            Data("rev", "收入", [F(MainF(Status), "eq", OptOpen)]),
            Data("cost", "成本", [F(MainF(Status), "eq", OptDone)]),
            Formula("gp", "毛利", "{rev} - {cost}"),
        };
        var ids = new[] { "s", "\u0000src:s", "__src_s", "__sourceCount:s", "\u0000src:custom" };
        var d = MultiMeasureStatement(lines, measures: [.. ids.Select(id => M(id, "sum", MainF(Amount)))]);

        var (memory, sql) = await Both(d);
        foreach (var r in new[] { memory, sql })
        {
            r.Statement!.Columns.Select(c => c.MeasureId).Should().Equal(ids);
            Line(r, "rev").Values.Should().Equal(new decimal?[] { 600, 600, 600, 600, 600 });
            Line(r, "gp").Values.Should().Equal(new decimal?[] { 600, 600, 600, 600, 600 }, "每欄的成本都是零筆來源（含和產生的伴隨 Id 同名的公開量值）");
        }
        JsonSerializer.Serialize(sql.Statement).Should().Be(JsonSerializer.Serialize(memory.Statement));
    }

    private List<ReportLine> CostLines() =>
    [
        Data("rev", "收入", [F(MainF(Status), "eq", OptOpen)]),
        Data("cost", "成本", [F(MainF(Status), "eq", OptDone)]),
        Formula("gp", "毛利", "{rev} - {cost}"),
    ];

    /// <summary>#523：定義 JSON 帶 sourceCounts 鍵不生效：與公開量值 Id 同名的量值照常是欄、結果和不帶時完全相同。</summary>
    [Fact]
    public async Task Statement_JsonInjectedSourceCounts_HasNoEffect()
    {
        await Prepare();
        await Seed("2026-10-05", "A1", 600, OptOpen);
        var d = MultiMeasureStatement(CostLines(), measures: [M("s", "sum", MainF(Amount)), M("n", "countMain")]);
        var node = System.Text.Json.Nodes.JsonNode.Parse(ReportDefinition.Serialize(d))!.AsObject();
        node["sourceCounts"] = new System.Text.Json.Nodes.JsonObject { ["s"] = "n" };
        var injected = ReportDefinition.Parse(node.ToJsonString());
        injected.SourceCounts.Should().BeNull();

        var (memory, sql) = await Both(d);
        var (injectedMemory, injectedSql) = await Both(injected);

        foreach (var r in new[] { memory, sql, injectedMemory, injectedSql })
        {
            r.Statement!.Columns.Select(c => c.MeasureId).Should().Equal("s", "n");
            Line(r, "gp").Values.Should().Equal(new decimal?[] { 600, 1 });
        }
        JsonSerializer.Serialize(injectedMemory.Statement).Should().Be(JsonSerializer.Serialize(memory.Statement));
        JsonSerializer.Serialize(injectedSql.Statement).Should().Be(JsonSerializer.Serialize(sql.Statement));
    }

    /// <summary>#523：公開量值種類 sourceCount 是內部伴隨量值專用，存檔驗證（ReportRules）拒絕。</summary>
    [Fact]
    public async Task Statement_PublicSourceCountKind_IsRejectedBySaveValidation()
    {
        await Prepare();
        var d = MultiMeasureStatement(CostLines(), measures: [M("s", "sum", MainF(Amount)), M("c", ReportCalculator.SourceCountKind, MainF(Amount))]);

        var created = await Send(new CreateReportRequest(T("報表"), d));

        created.IsSuccess.Should().BeFalse();
        JsonSerializer.Serialize(created.Errors, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping })
            .Should().Contain("量值 c 的種類不合法");
        (await Send(new CreateReportRequest(T("報表"), MultiMeasureStatement(CostLines(), measures: [M("s", "sum", MainF(Amount))])))).IsSuccess.Should().BeTrue();
    }

    /// <summary>#523：同一份定義物件連跑兩次（含兩條路徑交錯）結果逐字相同，執行不改定義、對照表不殘留也不累加。</summary>
    [Fact]
    public async Task Statement_SameDefinitionRunTwice_SameResultAndDefinitionUntouched()
    {
        await Prepare();
        await Seed("2026-10-05", "A1", 600, OptOpen);
        await Seed("2026-10-06", "C1", 100, OptDone);
        var d = MultiMeasureStatement(CostLines(), measures: [M("s", "sum", MainF(Amount)), M("p", "sum", MainF(Price))]);
        var before = ReportDefinition.Serialize(d);

        var first = await Both(d);
        var second = await Both(d);

        foreach (var r in new[] { first.Memory, first.Sql, second.Memory, second.Sql })
        {
            r.Statement!.Columns.Select(c => c.MeasureId).Should().Equal("s", "p");
            Line(r, "gp").Values.Should().Equal(new decimal?[] { 500, null }, "金額有成本記錄；牌價有成本記錄但未填 → 空白");
        }
        JsonSerializer.Serialize(second.Memory.Statement).Should().Be(JsonSerializer.Serialize(first.Memory.Statement));
        JsonSerializer.Serialize(second.Sql.Statement).Should().Be(JsonSerializer.Serialize(first.Sql.Statement));
        d.SourceCounts.Should().BeNull();
        d.Measures.Should().HaveCount(2);
        ReportDefinition.Serialize(d).Should().Be(before);
    }

    /// <summary>
    /// #523：有窗口時，某個資料列在某個窗口沒有資料，該窗口的來源筆數補 0（公式當 0）；兩條路徑逐格相同。
    /// 收入只有期初窗口有記錄、成本只有本期有記錄：期初欄成本零筆來源 → 毛利 10；本期欄收入零筆來源 → 毛利 -100。
    /// </summary>
    [Fact]
    public async Task Statement_WindowWithoutSourceRows_FormulaTreatsSumAsZero_BothEnginesIdentical()
    {
        await Prepare();
        await Seed("2026-09-10", "A1", 10, OptOpen);
        await Seed("2026-10-06", "C1", 100, OptDone);
        var d = MultiMeasureStatement(CostLines(), measures: [W("open", "sum", MainF(Amount), Opening), W("in", "sum", MainF(Amount), null)]);
        d = d with { PrimaryDateField = MainF(Due), DateRange = new ReportDateRange("thisMonth", null) };

        var (memory, sql) = await Both(d);

        foreach (var r in new[] { memory, sql })
        {
            Line(r, "rev").Values.Should().Equal(new decimal?[] { 10, null });
            Line(r, "cost").Values.Should().Equal(new decimal?[] { null, 100 });
            Line(r, "gp").Values.Should().Equal(new decimal?[] { 10, -100 });
        }
        sql.FallbackReasons.Should().BeEmpty();
        JsonSerializer.Serialize(sql.Statement).Should().Be(JsonSerializer.Serialize(memory.Statement));
    }

    /// <summary>
    /// #523：伴隨量值讓 SQL 查詢跨過 statementTooWide 門檻（欄數上限 1500）時整張退回記憶體路徑，結果與記憶體路徑相同。
    /// 20 列 × 15 個加總：公開量值 900 欄、含伴隨 1200 欄 → 走 SQL；20 × 20：公開 1200 欄（單看沒超過），含伴隨 1600 欄 → 退回。
    /// </summary>
    [Fact]
    public async Task Statement_CompanionMeasuresPushQueryOverWidthLimit_FallsBackToMemory()
    {
        await Prepare();
        await SeedIncome();
        ReportDefinition Wide(int measures)
        {
            var lines = Enumerable.Range(0, 20).Select(i => Data($"l{i}", $"列{i}", [F(MainF(Status), "eq", i % 2 == 0 ? OptOpen : OptDone)])).ToList();
            lines.Add(Formula("gp", "差額", "{l0} - {l1}"));
            return MultiMeasureStatement(lines, measures: [.. Enumerable.Range(0, measures).Select(i => M($"m{i}", "sum", MainF(Amount)))]);
        }

        var fits = await RunWith(Wide(15), ReportEngineMode.Auto);
        fits.Engine.Should().Be("sql");
        fits.FallbackReasons.Should().BeEmpty();

        var wide = Wide(20);
        var auto = await RunWith(wide, ReportEngineMode.Auto);
        var memory = await RunWith(wide, ReportEngineMode.MemoryOnly);

        auto.Engine.Should().Be("memory");
        auto.FallbackReasons.Should().Contain("statementTooWide");
        auto.Statement!.Columns.Should().HaveCount(20, "伴隨量值不成為欄");
        Line(auto, "gp").Values.Should().Equal(Enumerable.Repeat<decimal?>(1600m, 20));
        JsonSerializer.Serialize(auto.Statement).Should().Be(JsonSerializer.Serialize(memory.Statement));
    }

    protected override void ConfigureServices(IServiceCollection services)
    {
        base.ConfigureServices(services);
        // 數記憶體路徑載入記錄的次數（列結構報表要載入一次，不隨列數增加）
        services.AddScoped<IRecordRepository>(sp =>
        {
            var proxy = DispatchProxy.Create<IRecordRepository, CallCounter<IRecordRepository>>();
            ((CallCounter<IRecordRepository>)(object)proxy).Inner = ActivatorUtilities.CreateInstance<RecordRepository>(sp);
            return proxy;
        });
    }

    private int RecordLoads => ((CallCounter<IRecordRepository>)(object)Svc<IRecordRepository>()).Calls.GetValueOrDefault(nameof(IRecordRepository.ListForReportAsync));

    private ReportDefinition MultiMeasureStatement(List<ReportLine> lines, ReportColumnGroup? columnGroup = null, List<ReportMeasure>? measures = null) =>
        Def(primary: MainF(Due), range: new ReportDateRange("thisMonth", null), measures: measures ??
        [
            M("s", "sum", MainF(Amount)), M("n", "countMain"), M("a", "avg", MainF(Amount)), M("lo", "min", MainF(Amount)), M("hi", "max", MainF(Amount)),
            M("r", "ratio", null, F(MainF(Amount), "gt", 0)), M("c", "countIf", null, F(MainF(Amount), "gt", 0)),
        ]) with { Layout = new ReportLayout(ReportLayout.Kinds.Statement, columnGroup, lines), Viz = "table" };

    [Fact]
    public async Task Statement_LineConditionedMeasures_EveryKind_BothEnginesIdentical_T_ST7()
    {
        await Prepare();
        await SeedIncome();
        var lines = new List<ReportLine>
        {
            Data("all", "全部", null),
            Data("open", "進行中", [F(MainF(Status), "eq", OptOpen)]),
            Data("none", "沒有符合", [F(MainF(Note), "eq", "ZZ")]),
            Data("big", "大額", [F(MainF(Amount), "gte", 400)]),
            Data("two", "進行中且大額", [F(MainF(Status), "eq", OptOpen), F(MainF(Amount), "gte", 400)]),
        };

        var (memory, sql) = await Both(MultiMeasureStatement(lines));

        sql.Engine.Should().Be("sql");
        sql.FallbackReasons.Should().BeEmpty();
        foreach (var r in new[] { memory, sql })
        {
            // 欄依序：s、n、a、lo、hi、r、c
            Line(r, "all").Values.Select(v => v).Should().Equal(new decimal?[] { 150, 5, 30, -600, 600, 0.4m, 2 });
            var open = Line(r, "open").Values;
            (open[0], open[1], open[3], open[4], open[6]).Should().Be((1000m, 3m, 0m, 600m, 2m));
            open[5].Should().BeApproximately(2m / 3, 0.0000001m);
            Line(r, "none").Values.Should().Equal(new decimal?[] { null, 0, null, null, null, null, 0 });
            Line(r, "big").Values.Should().Equal(new decimal?[] { 1000, 2, 500, 400, 600, 1, 2 });
            Line(r, "two").Values.Should().Equal(new decimal?[] { 1000, 2, 500, 400, 600, 1, 2 });
        }
        JsonSerializer.Serialize(sql.Statement).Should().Be(JsonSerializer.Serialize(memory.Statement));
    }

    [Fact]
    public async Task Statement_LineConditionedRatioWithColumnGroup_BothEnginesIdentical_T_ST7()
    {
        await Prepare();
        await Seed("2026-08-05", "A1", 10, OptOpen);
        await Seed("2026-08-06", "A2", -4, OptOpen);
        await Seed("2026-09-05", "A1", 20, OptDone);
        await Seed("2026-10-05", "A1", 30, OptOpen);
        await Seed("2026-10-06", "A2", 5, OptOpen);
        var lines = new List<ReportLine>
        {
            Data("all", "全部", null, new ReportExpand(MainF(Note), false)),
            Data("open", "進行中", [F(MainF(Status), "eq", OptOpen)]),
        };
        var d = MultiMeasureStatement(lines, new ReportColumnGroup(MainF(Due), "month"), [M("r", "ratio", null, F(MainF(Amount), "gt", 0))]);
        var o = new ReportRunOptions(null, null, Window: (new DateOnly(2026, 8, 1), new DateOnly(2026, 10, 31)));

        var (memory, sql) = await Both(d, o);

        sql.FallbackReasons.Should().BeEmpty();
        Line(sql, "all").Values.Should().Equal(new decimal?[] { 0.5m, 1, 1, 0.8m });
        Line(sql, "open").Values.Should().Equal(new decimal?[] { 0.5m, null, 1, 0.75m }, "九月沒有進行中的記錄：分母為 0 是空白");
        JsonSerializer.Serialize(sql.Statement).Should().Be(JsonSerializer.Serialize(memory.Statement));
    }

    [Fact]
    public async Task Statement_QueryCountDoesNotGrowWithLines_RecordsLoadedOnce_Section8_3()
    {
        await Prepare();
        await SeedIncome();
        var queries = (ScopeCheckingReportQueries)Svc<IReportQueryRepository>();
        List<ReportLine> Lines(int count, bool expand = false) =>
        [
            .. Enumerable.Range(0, count).Select(i => Data($"l{i}", $"列{i}", [F(MainF(Status), "eq", i % 2 == 0 ? OptOpen : OptDone)])),
            .. (expand ? [Data("x", "展開", [F(MainF(Status), "eq", OptOpen)], new ReportExpand(MainF(Note), true))] : Array.Empty<ReportLine>()),
        ];
        async Task<int> AggregatesOf(ReportDefinition d)
        {
            var before = queries.Aggregates;
            var r = await RunWith(d, ReportEngineMode.SqlOnly);
            r.Engine.Should().Be("sql");
            return queries.Aggregates - before;
        }
        async Task<int> LoadsOf(ReportDefinition d)
        {
            var before = RecordLoads;
            var r = await RunWith(d, ReportEngineMode.MemoryOnly);
            r.Engine.Should().Be("memory");
            return RecordLoads - before;
        }

        // 沒有展開列：一個窗口一條查詢（含總計，是同一次聚合），與資料列數無關
        (await AggregatesOf(Statement(Lines(3)))).Should().Be(1);
        (await AggregatesOf(Statement(Lines(60)))).Should().Be(1);
        // 每個展開列另一條；有欄分組時多一條依欄分組鍵與展開鍵的
        (await AggregatesOf(Statement(Lines(3, expand: true)))).Should().Be(2);
        (await AggregatesOf(Statement(Lines(60, expand: true)))).Should().Be(2);
        (await AggregatesOf(Statement(Lines(60, expand: true), new ReportColumnGroup(MainF(Due), "month")))).Should().Be(3);
        // 兩個窗口：每個窗口各一輪
        var windowed = Statement(Lines(60, expand: true)) with { Measures = [W("a", "sum", MainF(Amount), null), W("b", "sum", MainF(Amount), Closing)] };
        (await AggregatesOf(windowed)).Should().Be(4);

        // 記憶體路徑：記錄只載入一次
        (await LoadsOf(Statement(Lines(3)))).Should().Be(1);
        (await LoadsOf(Statement(Lines(60, expand: true), new ReportColumnGroup(MainF(Due), "month")))).Should().Be(1);
    }

    [Fact]
    public async Task Statement_UnsupportedLineCondition_WholeReportFallsBackToMemory()
    {
        await Prepare();
        await SeedIncome();
        // 子模組欄位的列條件：SQL 路徑不支援合併，整張退回記憶體路徑，結果仍相同
        var d = Statement([Data("a", "甲", [F(MainF(Status), "eq", OptOpen)])]) with { Child = Shipments };
        var auto = await RunWith(d, ReportEngineMode.Auto);
        auto.Engine.Should().Be("memory");
        auto.FallbackReasons.Should().Contain("mergedNotSupported");
    }

    [Fact]
    public async Task Statement_ValueField_UsesAnotherNumericField()
    {
        await Prepare();
        var id = await Seed("2026-10-05", "A1", 600, OptOpen);
        var withPrice = Db.Context.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Single(r => r.Id == id);
        _ = withPrice;
        var lines = new List<ReportLine> { Data("amt", "金額", [F(MainF(Status), "eq", OptOpen)]), Data("other", "改用牌價", [F(MainF(Status), "eq", OptOpen)], valueField: MainF(Price)) };

        var (memory, sql) = await Both(Statement(lines));

        foreach (var r in new[] { memory, sql })
        {
            Line(r, "amt").Values[0].Should().Be(600);
            Line(r, "other").Values[0].Should().BeNull("牌價沒有值");
        }
    }

    [Fact]
    public async Task Statement_Permission_HiddenFieldInLineCondition_WholeReportRestricted_T_ST5()
    {
        await Prepare();
        await SeedIncome();
        var lines = new List<ReportLine> { Data("rev", "收入", [F(MainF(Status), "eq", OptOpen)]), Data("secret", "機密", [F(MainF(Secret), "eq", "x")]) };
        var d = Statement(lines);
        (await RunWith(d, ReportEngineMode.Auto)).State.Should().BeOneOf("ok", "empty");

        As("sales01");
        var r = await RunWith(d, ReportEngineMode.Auto);

        r.State.Should().Be("restricted");
        r.Statement.Should().BeNull("不回部分結果");
    }

    [Fact]
    public async Task Statement_Drill_LineCellAndExpandedChild_T_ST6()
    {
        await Prepare();
        await SeedIncome();
        var d = Statement(IncomeLines(hideZero: false)) with { Columns = [MainF(Note), MainF(Due), MainF(Amount)] };

        foreach (var engine in new[] { ReportEngineMode.MemoryOnly, ReportEngineMode.Auto })
        {
            var rev = await RunWith(d, engine, new ReportRunOptions(null, null, Window: October, DrillLine: new StatementDrill("rev", null, null, "s")));
            rev.DetailRows.Should().HaveCount(3, "收入列：三筆進行中的分錄");
            var child = await RunWith(d, engine, new ReportRunOptions(null, null, Window: October, DrillLine: new StatementDrill("rev", null, "A2", "s")));
            child.DetailRows.Should().ContainSingle();
            (await RunWith(d, engine, new ReportRunOptions(null, null, Window: October, DrillLine: new StatementDrill("gp", null, null, "s")))).DetailRows.Should().BeNullOrEmpty("公式列不能下鑽");
            (await RunWith(d, engine, new ReportRunOptions(null, null, Window: October, DrillLine: new StatementDrill("h", null, null, "s")))).DetailRows.Should().BeNullOrEmpty("標題列不能下鑽");
        }
    }

    /// <summary>
    /// 帳齡分段（s3c K-06）：欄分組依日期距基準日（測試的營運今天 2026-11-04）分段，界線是定義資料；
    /// 未到期、1–30、31–60、超過 90 各一欄（沒有資料的 61–90 不出欄），排序照段的順序，標籤由界線組成；SQL 不分這種段，自動走記憶體路徑。
    /// </summary>
    [Fact]
    public async Task Statement_AgeColumnGroup_BucketsByDaysPastBasis_K06()
    {
        await Prepare();
        await Seed("2026-11-10", "A1", 1, OptOpen);    // 未到期
        await Seed("2026-11-04", "A1", 2, OptOpen);    // 當天到期：0 天，算未到期
        await Seed("2026-10-20", "A1", 10, OptOpen);   // 15 天
        await Seed("2026-10-05", "A2", 20, OptOpen);   // 30 天：落在 1–30
        await Seed("2026-09-20", "A2", 100, OptOpen);  // 45 天
        await Seed("2026-07-01", "A1", 1000, OptOpen); // 126 天
        var lines = new List<ReportLine> { Data("ar", "應收", [F(MainF(Status), "eq", OptOpen)], new ReportExpand(MainF(Note), true)) };
        var d = Def(measures: [M("s", "sum", MainF(Amount))]) with
        {
            Layout = new ReportLayout(ReportLayout.Kinds.Statement, new ReportColumnGroup(MainF(Due), ReportAging.Bucket, [30, 60, 90]), lines), Viz = "table",
        };

        foreach (var engine in new[] { ReportEngineMode.MemoryOnly, ReportEngineMode.Auto })
        {
            var r = await RunWith(d, engine, new ReportRunOptions(null, null));
            r.Statement!.Columns.Select(c => c.Key).Should().Equal("age|00", "age|01", "age|02", "age|04", ReportRunner.TotalColumnKey);
            r.Statement.Columns.Take(4).Select(c => c.Label).Should().Equal("未到期", "1–30 天", "31–60 天", "超過 90 天");
            Line(r, "ar").Values.Should().Equal(new decimal?[] { 3, 30, 100, 1000, 1133 });
            Line(r, "ar").Children!.Single(c => c.Label == "A2").Values.Should().Equal(new decimal?[] { null, 20, 100, null, 120 });
        }
    }

    [Fact]
    public async Task Group_AgeBucket_AlsoWorksAsRowGroup_K06()
    {
        await Prepare();
        await Seed("2026-10-20", "A1", 10, OptOpen);
        await Seed("2026-07-01", "A1", 1000, OptOpen);
        var d = Def(measures: [M("s", "sum", MainF(Amount))], groups: [new ReportGroup(MainF(Due), ReportAging.Bucket, AgeBreaks: [30])]);
        var r = await RunWith(d, ReportEngineMode.Auto, new ReportRunOptions(null, null));
        r.Groups!.Select(x => (x.GroupLabels[0], x.Values["s"])).Should().Equal(("1–30 天", (decimal?)10), ("超過 30 天", (decimal?)1000));
    }

    [Fact]
    public async Task Statement_Validation_Rules_T_ST4()
    {
        await Prepare();
        async Task<string> Save(ReportDefinition d)
        {
            var r = await Send(new CreateReportRequest(T("報表"), d));
            return r.IsSuccess ? "" : JsonSerializer.Serialize(r.Errors, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        }
        var ok = Statement(IncomeLines());
        (await Save(ok)).Should().BeEmpty();

        var withGroups = ok with { Groups = [G(MainF(Note))] };
        (await Save(withGroups)).Should().Contain("不能設定分組");
        (await Save(ok with { Viz = "bar" })).Should().Contain("只能用表格");
        (await Save(ok with { Subtotals = true })).Should().Contain("小計");

        string Expr(string expr, string? hid = null)
        {
            var lines = new List<ReportLine> { Heading("h", "標題"), Data("a", "甲", null), Formula("f", "公式", expr) };
            return Save(Statement(lines)).Result;
        }
        Expr("{zzz} + 1").Should().Contain("第 3 列（公式）的公式引用了不存在的列");
        Expr("{h} + 1").Should().Contain("引用了標題列");
        Expr("{f} + 1").Should().Contain("引用了自己");
        Expr("TODAY()").Should().Contain("第 3 列");
        var cycle = new List<ReportLine> { Data("a", "甲", null), Formula("x", "乙", "{y} + 1"), Formula("y", "丙", "{x} + 1") };
        (await Save(Statement(cycle))).Should().Contain("循環");

        var twoMeasures = Statement(IncomeLines(), new ReportColumnGroup(MainF(Due), "month")) with { Measures = [M("s", "sum", MainF(Amount)), M("n", "countMain")] };
        (await Save(twoMeasures)).Should().Contain("只能有一個量值");
        var windowed = Statement(IncomeLines(), new ReportColumnGroup(MainF(Due), "month"), Closing);
        (await Save(windowed)).Should().Contain("只能是本期");
        (await Save(Statement([Data("a", "甲", null), Data("a", "乙", null)]))).Should().Contain("重複");
        // 帳齡分段一定要帶遞增的正整數界線；其他分桶不能帶界線（s3c K-06）
        (await Save(Statement(IncomeLines(), new ReportColumnGroup(MainF(Due), ReportAging.Bucket)))).Should().Contain("帳齡分段要有 1 到");
        (await Save(Statement(IncomeLines(), new ReportColumnGroup(MainF(Due), ReportAging.Bucket, [60, 30])))).Should().Contain("由小到大");
        (await Save(Statement(IncomeLines(), new ReportColumnGroup(MainF(Due), "month", [30])))).Should().Contain("只有帳齡分段");
        (await Save(Statement(IncomeLines(), new ReportColumnGroup(MainF(Note), ReportAging.Bucket, [30])))).Should().Contain("不是日期欄位");
        (await Save(Statement(IncomeLines(), new ReportColumnGroup(MainF(Due), ReportAging.Bucket, [30, 60, 90])))).Should().BeEmpty();
    }

    [Fact]
    public async Task Statement_MaxLines_PolicyIsRaiseOnly()
    {
        await Prepare();
        var lines = Enumerable.Range(0, 12).Select(i => Data($"l{i}", $"列{i}", null)).ToList();
        var created = await Send(new CreateReportRequest(T("報表"), Statement(lines)));
        created.IsSuccess.Should().BeTrue();
        var id = ((ReportDetail)created.Data!).Id;

        (await Send(new UpdateSystemPolicyRequest(PolicyCatalog.ReportMaxStatementLines.Code, JsonSerializer.SerializeToElement(10)))).IsSuccess.Should().BeTrue();
        Svc<IPolicyReader>().Invalidate();

        (await Send(new CreateReportRequest(T("報表"), Statement(lines)))).IsSuccess.Should().BeFalse("新增超過上限");
        (await Send(new UpdateReportRequest(id, T("改名"), Statement(lines)))).IsSuccess.Should().BeTrue("既有 12 列照常存");
        (await Send(new UpdateReportRequest(id, T("改名"), Statement([.. lines, Data("more", "更多", null)])))).IsSuccess.Should().BeFalse("增加才檢查");
        var run = await RunWith(Statement(lines), ReportEngineMode.Auto);
        run.State.Should().BeOneOf("ok", "empty");
    }

    [Fact]
    public async Task Statement_Export_KeepsIndentBoldAndPercent_T_ST10()
    {
        await Prepare();
        await SeedIncome();
        var d = Statement(IncomeLines());
        var created = await Send(new CreateReportRequest(T("損益"), d));
        created.IsSuccess.Should().BeTrue();
        var id = ((ReportDetail)created.Data!).Id;

        // 匯出走報表自己的區間（本月）；測試資料在 10 月，所以另用固定窗口的結果核對畫面，這裡只驗版面
        var r = await Send(new ExportReportRequest(id, "zh-TW"));
        r.IsSuccess.Should().BeTrue(r.Message);
        using var wb = new XLWorkbook(new MemoryStream(((ExportFile)r.Data!).Content));
        var ws = wb.Worksheets.Single();
        var rows = ws.RowsUsed().Skip(1).ToList();
        rows.Select(x => x.Cell(1).GetString()).Should().Equal("損益", "營業收入", "營業成本", "營業毛利", "營業費用", "營業利益", "毛利率");
        rows[3].Style.Font.Bold.Should().BeTrue();
        rows[1].Cell(1).Style.Alignment.Indent.Should().Be(1);
        rows[0].Cell(1).Style.Alignment.Indent.Should().Be(0);
    }

    // ---- 試算表預演（T-ST9）：分組＋小計＋量值期間 ----

    [Fact]
    public async Task TrialBalance_OpeningPlusMovementEqualsClosing_PerGroupAndSubtotals_T_ST9()
    {
        await Prepare();
        // 分類（狀態）→ 科目（備註）：期初資料在 9 月，本期 10 月的借（正）貸（負）
        await Seed("2026-09-01", "A1", 100, OptOpen);
        await Seed("2026-10-02", "A1", 30, OptOpen);
        await Seed("2026-10-03", "A1", -10, OptOpen);
        await Seed("2026-09-05", "A2", 50, OptOpen);
        await Seed("2026-10-04", "C1", -5, OptDone);
        var d = Def(groups: [G(MainF(Status)), G(MainF(Note))], primary: MainF(Due), range: new ReportDateRange("thisMonth", null), measures:
        [
            W("open", "sum", MainF(Amount), Opening), W("debit", "sum", MainF(Amount), null, F(MainF(Amount), "gt", 0)),
            W("credit", "sum", MainF(Amount), null, F(MainF(Amount), "lt", 0)), W("close", "sum", MainF(Amount), Closing),
        ]) with { Subtotals = true };

        var (memory, sql) = await Both(d);

        foreach (var r in new[] { memory, sql })
        {
            foreach (var g in r.Groups!)
                (g.Values["open"] ?? 0).Should().Be((g.Values["close"] ?? 0) - (g.Values["debit"] ?? 0) - (g.Values["credit"] ?? 0), string.Join("/", g.GroupKeys));
            var open = r.Subtotals!.Single(s => s.Keys[0] == OptOpen);
            open.Values["open"].Should().Be(150);
            open.Values["close"].Should().Be(170);
            r.Total!["close"].Should().Be(165);
        }
        JsonSerializer.Serialize(sql.Subtotals).Should().Be(JsonSerializer.Serialize(memory.Subtotals));
        sql.Groups!.Select(g => string.Join("/", g.GroupKeys)).Should().Equal(memory.Groups!.Select(g => string.Join("/", g.GroupKeys)));
    }
}

/// <summary>數方法被呼叫幾次（測試用）：只轉呼叫內部實作，名稱計次。</summary>
public class CallCounter<T> : DispatchProxy where T : class
{
    public T Inner { get; set; } = null!;
    public Dictionary<string, int> Calls { get; } = [];

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        lock (Calls) Calls[targetMethod!.Name] = Calls.GetValueOrDefault(targetMethod.Name) + 1;
        try
        {
            return targetMethod.Invoke(Inner, args);
        }
        catch (TargetInvocationException e)
        {
            ExceptionDispatchInfo.Capture(e.InnerException!).Throw();
            throw;
        }
    }
}
