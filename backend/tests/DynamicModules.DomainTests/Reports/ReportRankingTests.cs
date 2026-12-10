using DynamicModules.Domain.Reports;
using FluentAssertions;

namespace DynamicModules.DomainTests.Reports;

/// <summary>前 N 名的排名與「其他」（s3b3 設計 §6，T-TN1）。</summary>
public class ReportRankingTests
{
    [Fact]
    public void TopRanks_TieAtTheEdge_KeepsAllTiedGroups()
    {
        // 值 100、90、80、80、70，N＝3：第 3、4 名並列，留 4 組，名次 1、2、3、3
        var ranks = ReportRanking.TopRanks([100m, 90m, 80m, 80m, 70m], 3, desc: true);

        ranks.Should().Equal(1, 2, 3, 3, null);
    }

    [Fact]
    public void Rank_IsCompetitionRanking()
    {
        ReportRanking.Rank([100m, 90m, 90m, 70m], desc: true).Should().Equal(1, 2, 2, 4);
    }

    [Fact]
    public void TopRanks_NullValuesNeverRankedOrSelected()
    {
        var ranks = ReportRanking.TopRanks([null, 5m, null, 3m], 5, desc: true);

        ranks.Should().Equal(null, 1, null, 2);
    }

    [Fact]
    public void TopRanks_Ascending_SmallestFirst()
    {
        ReportRanking.TopRanks([30m, 10m, 20m, 10m], 2, desc: false).Should().Equal(null, 1, null, 1);
    }

    [Fact]
    public void TopRanks_NLargerThanGroups_KeepsAll()
    {
        ReportRanking.TopRanks([1m, 2m], 100, desc: true).Should().Equal(2, 1);
    }

    [Fact]
    public void OthersValues_AdditiveMeasuresAreWholeMinusShown_OthersAreBlank()
    {
        ReportMeasure Measure(string id, string kind) => new(id, kind, null, null);
        var measures = new[] { Measure("s", "sum"), Measure("c", "countMain"), Measure("a", "avg"), Measure("m", "max") };
        var whole = new Dictionary<string, decimal?> { ["s"] = 100m, ["c"] = 10m, ["a"] = 10m, ["m"] = 50m };
        var shown = new IReadOnlyDictionary<string, decimal?>[]
        {
            new Dictionary<string, decimal?> { ["s"] = 60m, ["c"] = 4m, ["a"] = 15m, ["m"] = 50m },
            new Dictionary<string, decimal?> { ["s"] = null, ["c"] = 3m, ["a"] = null, ["m"] = null },
        };

        var others = ReportRanking.OthersValues(measures, whole, shown);

        others.Should().Equal(new Dictionary<string, decimal?> { ["s"] = 40m, ["c"] = 3m, ["a"] = null, ["m"] = null });
    }

    [Fact]
    public void OthersValues_WholeSumIsNull_StaysNull()
    {
        var others = ReportRanking.OthersValues([new ReportMeasure("s", "sum", null, null)],
            new Dictionary<string, decimal?> { ["s"] = null }, []);

        others["s"].Should().BeNull();
    }

    [Fact]
    public void Definition_SubtotalsAndTopN_AbsentWhenUnused_AndRoundTrip()
    {
        var plain = new ReportDefinition(1, "m", null, [], [], [], [], null, null, [], "table");
        var json = ReportDefinition.Serialize(plain);
        json.Should().NotContain("subtotals").And.NotContain("topN");

        var withBoth = plain with { Subtotals = true, TopN = new ReportTopN(3, "s", true, ReportTopN.Scopes.PerParent, true) };
        var parsed = ReportDefinition.Parse(ReportDefinition.Serialize(withBoth));
        parsed.Subtotals.Should().BeTrue();
        parsed.TopN.Should().Be(withBoth.TopN);
    }
}
