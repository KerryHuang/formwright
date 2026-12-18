using DynamicModules.Domain.Reports;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;

namespace DynamicModules.DomainTests.Reports;

/// <summary>量值期間的窗口換算、會計年度、窗口結果合併（s3b4 T-WN）與列結構公式規則（T-ST4）。</summary>
public class StatementAndWindowTests
{
    private static readonly (DateOnly From, DateOnly To) October = (new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 31));

    [Theory]
    [InlineData("rangeStart", "rangeEnd", "2026-10-01", "2026-10-31")]
    [InlineData("beginning", "beforeRangeStart", "0001-01-01", "2026-09-30")]
    [InlineData("beginning", "rangeEnd", "0001-01-01", "2026-10-31")]
    [InlineData("fiscalYearStart", "rangeEnd", "2026-01-01", "2026-10-31")]
    [InlineData("fiscalYearStart", "beforeRangeStart", "2026-01-01", "2026-09-30")]
    public void Resolve_FiscalYearStartsInJanuary(string from, string to, string expectFrom, string expectTo)
    {
        var (f, t) = ReportWindows.Resolve(new ReportWindow(from, to), October, 1);

        f.Should().Be(DateOnly.Parse(expectFrom));
        t.Should().Be(DateOnly.Parse(expectTo));
    }

    [Fact]
    public void Resolve_FiscalYearStartsInJuly_UsesTheYearOfRangeStart()
    {
        ReportWindows.Resolve(new ReportWindow("fiscalYearStart", "rangeEnd"), October, 7).From.Should().Be(new DateOnly(2026, 7, 1));
        // 區間開始日在 7 月以前：會計年度從去年 7 月開始
        var march = (new DateOnly(2026, 3, 1), new DateOnly(2026, 3, 31));
        ReportWindows.Resolve(new ReportWindow("fiscalYearStart", "rangeEnd"), march, 7).From.Should().Be(new DateOnly(2025, 7, 1));
    }

    [Fact]
    public void ThisYearAndLastYear_FollowTheFiscalYear()
    {
        var basis = new DateOnly(2026, 10, 15);

        ReportDates.Resolve(new ReportDateRange("thisYear", null), basis, DayOfWeek.Monday, 7)
            .Should().Be((new DateOnly(2026, 7, 1), new DateOnly(2027, 6, 30)));
        ReportDates.Resolve(new ReportDateRange("lastYear", null), basis, DayOfWeek.Monday, 7)
            .Should().Be((new DateOnly(2025, 7, 1), new DateOnly(2026, 6, 30)));
        ReportDates.Resolve(new ReportDateRange("thisYear", null), basis, DayOfWeek.Monday)
            .Should().Be((new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31)));
    }

    [Fact]
    public void Plan_OnlyThisPeriod_IsNull_ElseThisPeriodFirst()
    {
        ReportMeasure M(string id, ReportWindow? w) => new(id, "sum", null, null, Window: w);
        ReportWindows.Plan([M("a", null), M("b", new ReportWindow("rangeStart", "rangeEnd"))]).Should().BeNull();

        var plan = ReportWindows.Plan([M("open", new ReportWindow("beginning", "beforeRangeStart")), M("in", null), M("close", new ReportWindow("beginning", "beforeRangeStart"))])!;

        plan.Select(p => p.Window is null).Should().Equal(true, false);
        plan[1].Measures.Select(m => m.Id).Should().Equal("open", "close");
    }

    [Fact]
    public void Merge_GroupMissingInAWindow_GetsEmptyCollectionValues()
    {
        var sum = new ReportMeasure("opening", "sum", new ReportFieldRef("main", 1, null), null);
        var count = new ReportMeasure("cnt", "countMain", null, null);
        var thisPeriod = new ReportCalcResult([new ReportGroupResult(["A"], ["A"], new Dictionary<string, decimal?> { ["cnt"] = 2 })],
            new Dictionary<string, decimal?> { ["cnt"] = 2 }, false, 2);
        var opening = new ReportCalcResult([new ReportGroupResult(["B"], ["B"], new Dictionary<string, decimal?> { ["opening"] = 10 })],
            new Dictionary<string, decimal?> { ["opening"] = 10 }, false, 1);

        var merged = ReportCalculator.Merge([thisPeriod, opening], [[count], [sum]], [sum, count], false, null);

        merged.Groups.Select(g => g.GroupKeys[0]).Should().Equal("A", "B");
        merged.Groups[0].Values["opening"].Should().BeNull();   // A 沒有期初資料：加總空白
        merged.Groups[0].Values["cnt"].Should().Be(2);
        merged.Groups[1].Values["cnt"].Should().Be(0);          // B 本期沒有資料：筆數 0
        merged.Groups[1].Values["opening"].Should().Be(10);
        merged.Total.Should().Contain(new KeyValuePair<string, decimal?>("opening", 10)).And.Contain(new KeyValuePair<string, decimal?>("cnt", 2));
    }

    /// <summary>#523：窗口合併時某分組在某窗口沒有資料，內部伴隨量值（來源筆數）補 0（零筆來源），不是空白（未知）。</summary>
    [Fact]
    public void Merge_GroupMissingInAWindow_SourceCountIsZeroNotBlank()
    {
        var opening = new ReportMeasure("opening", "sum", new ReportFieldRef("main", 1, null), null);
        var openingCount = new ReportMeasure("__sourceCount:opening", ReportCalculator.SourceCountKind, new ReportFieldRef("main", 1, null), null);
        var current = new ReportMeasure("in", "sum", new ReportFieldRef("main", 1, null), null);
        var currentCount = new ReportMeasure("__sourceCount:in", ReportCalculator.SourceCountKind, new ReportFieldRef("main", 1, null), null);
        var thisPeriod = new ReportCalcResult([new ReportGroupResult(["A"], ["A"], new Dictionary<string, decimal?> { ["in"] = 5, ["__sourceCount:in"] = 1 })],
            new Dictionary<string, decimal?> { ["in"] = 5, ["__sourceCount:in"] = 1 }, false, 1);
        var before = new ReportCalcResult([new ReportGroupResult(["B"], ["B"], new Dictionary<string, decimal?> { ["opening"] = 10, ["__sourceCount:opening"] = 2 })],
            new Dictionary<string, decimal?> { ["opening"] = 10, ["__sourceCount:opening"] = 2 }, false, 2);

        var merged = ReportCalculator.Merge([thisPeriod, before], [[current, currentCount], [opening, openingCount]], [current, currentCount, opening, openingCount], false, null);

        merged.Groups[0].Values["opening"].Should().BeNull();
        merged.Groups[0].Values["__sourceCount:opening"].Should().Be(0, "A 在期初窗口零筆來源");
        merged.Groups[1].Values["in"].Should().BeNull();
        merged.Groups[1].Values["__sourceCount:in"].Should().Be(0, "B 在本期窗口零筆來源");
        merged.Groups[1].Values["__sourceCount:opening"].Should().Be(2);
    }

    private static ReportLine Line(string id, string type, string? expr = null, bool negate = false) =>
        new(id, type, new I18nText(new Dictionary<string, string> { ["zh-TW"] = id }), null, null, null, expr, negate, 0, false, "number", null);

    [Fact]
    public void Evaluate_UsesDisplayValues_AndDivisionByZeroIsBlank()
    {
        var lines = new List<ReportLine>
        {
            Line("rev", "data"), Line("cogs", "data", negate: true), Line("gp", "formula", "{rev} - {cogs}"),
            Line("margin", "formula", "ROUND({gp} / {rev}, 2)"), Line("bad", "formula", "{gp} / ({rev} - {rev})"),
            Line("flag", "formula", "IF({gp} > 0, 1, 0)"),
        };
        // 資料列的值已是顯示值：成本 600 是反號後的畫面數字
        decimal?[]?[] data = [[1000m, null], [600m, null], null, null, null, null];

        var result = StatementFormulas.Evaluate(lines, data, 2);

        result[2].Should().Equal(new decimal?[] { 400m, null });        // 毛利＝收入 − 成本
        result[3].Should().Equal(new decimal?[] { 0.4m, null });        // 毛利率
        result[4].Should().Equal(new decimal?[] { null, null });        // 除以 0 為空白
        result[5].Should().Equal(new decimal?[] { 1m, null });          // 空白欄的條件算不出來，整格空白
    }

    [Theory]
    [InlineData("{nope} + 1", StatementFormulas.Problem.Missing)]
    [InlineData("{h} + 1", StatementFormulas.Problem.Heading)]
    [InlineData("{me} + 1", StatementFormulas.Problem.Self)]
    [InlineData("{a} + 1", StatementFormulas.Problem.Cycle)]
    [InlineData("TODAY()", StatementFormulas.Problem.Syntax)]
    [InlineData("DATEDIFF({d}, {d})", StatementFormulas.Problem.Syntax)]
    [InlineData("1 +", StatementFormulas.Problem.Syntax)]
    public void Validate_ReportsTheOffendingLine(string expression, StatementFormulas.Problem problem)
    {
        var lines = new List<ReportLine>
        {
            Line("d", "data"), Line("h", "heading"), Line("me", "formula", expression == "{me} + 1" ? expression : "1"),
            Line("a", "formula", expression == "{a} + 1" ? "{b} + 1" : expression), Line("b", "formula", "{a} + 1"),
        };
        if (problem != StatementFormulas.Problem.Self) lines[2] = Line("me", "formula", "1");
        if (problem != StatementFormulas.Problem.Cycle) lines[4] = Line("b", "formula", "1");

        var issues = StatementFormulas.Validate(lines);

        issues.Should().Contain(i => i.Problem == problem);
        issues.Where(i => i.Problem != problem).Should().BeEmpty();
    }

    [Fact]
    public void Validate_ValidFormulas_HaveNoIssues()
    {
        var lines = new List<ReportLine> { Line("rev", "data"), Line("cogs", "data"), Line("gp", "formula", "({rev} - {cogs}) * 1") };

        StatementFormulas.Validate(lines).Should().BeEmpty();
    }
}
