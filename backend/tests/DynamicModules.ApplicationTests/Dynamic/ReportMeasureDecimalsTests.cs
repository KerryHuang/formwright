using DynamicModules.Application.Dynamic.AppService.Upgrade;
using DynamicModules.Application.Dynamic.ReportService;
using DynamicModules.Application.Dynamic.ReportService.Data;
using DynamicModules.Domain.Reports;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>平均與中位數量值的小數位數（#153）：量值設定，只管顯示，不改計算值。</summary>
public class ReportMeasureDecimalsTests
{
    private static ReportDefinition Def(ReportMeasure m) =>
        new(1, "", null, [], [], [m], [], null, null, [], "table", ReportDatasets.Tasks);

    private static ReportMeasure Avg(int? decimals, string kind = "avg") => new("a", kind, new("main", 1, null), null, Decimals: decimals);

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(6)]
    public void WithinRange_Passes(int? decimals) => ReportRules.CheckShape(Def(Avg(decimals)), 3650).Should().BeEmpty();

    [Theory]
    [InlineData(-1)]
    [InlineData(7)]
    public void OutOfRange_Rejected_WithLimit(int decimals) =>
        ReportRules.CheckShape(Def(Avg(decimals)), 3650).Select(e => e.Resolve("zh-TW")).Should().Equal("量值 a 的小數位數必須是 0 到 6");

    [Theory]
    [InlineData("sum")]
    [InlineData("min")]
    [InlineData("countMain")]
    public void OtherKinds_DropIt(string kind) =>
        ReportRules.DropIgnoredConditions(Def(Avg(2, kind))).Measures.Single().Decimals.Should().BeNull();

    [Fact]
    public void AvgAndMedian_KeepIt() =>
        new[] { "avg", "median" }.Select(k => ReportRules.DropIgnoredConditions(Def(Avg(2, k))).Measures.Single().Decimals).Should().Equal(2, 2);

    [Fact]
    public void Json_OmittedWhenUnset_RoundTripsWhenSet()
    {
        ReportDefinition.Serialize(Def(Avg(null))).Should().NotContain("decimals");
        ReportDefinition.Parse(ReportDefinition.Serialize(Def(Avg(1)))).Measures.Single().Decimals.Should().Be(1);
    }

    [Fact]
    public void PackageUpgrade_KeepsCurrentDecimals_ForSameMeasureOnly()
    {
        var current = Def(Avg(2));
        AppUpgrader.KeepMeasureDecimals(current, Def(Avg(null))).Measures.Single().Decimals.Should().Be(2);
        AppUpgrader.KeepMeasureDecimals(current, Def(Avg(null, "median"))).Measures.Single().Decimals.Should().BeNull();
    }

    [Fact]
    public void BuiltInDayAverages_UseOneDecimal()
    {
        var averages = BuiltInReports.All.SelectMany(r => r.Definition.Measures).Where(m => m.Kind == "avg").ToList();
        averages.Should().NotBeEmpty().And.OnlyContain(m => m.Decimals == 1);
    }
}
