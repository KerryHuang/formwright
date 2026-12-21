using DynamicModules.Domain.ValueObjects;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Structures;
using FluentAssertions;
using Xunit;

namespace DynamicModules.DomainTests.Structures;

/// <summary>結構（s4p2 K-02）的純函式：版本選擇、循環、層數、低階碼、需求量。</summary>
public class StructureGraphTests
{
    private static Dictionary<long, IReadOnlyCollection<long>> Edges(params (long From, long To)[] pairs) =>
        pairs.GroupBy(p => p.From).ToDictionary(g => g.Key, g => (IReadOnlyCollection<long>)g.Select(p => p.To).ToList());

    [Fact]
    public void PickVersion_LatestFromOnOrBeforeDate_IgnoresBlankAndFuture()
    {
        var candidates = new (long, DateOnly?)[] { (1, new DateOnly(2026, 1, 1)), (2, new DateOnly(2026, 12, 1)), (3, null), (4, new DateOnly(2027, 1, 1)) };
        StructureGraph.PickVersion(candidates, new DateOnly(2026, 12, 5)).Should().Be(2);
        StructureGraph.PickVersion(candidates, new DateOnly(2026, 11, 20)).Should().Be(1);
        StructureGraph.PickVersion(candidates, new DateOnly(2026, 12, 1)).Should().Be(2, "生效日當天算");
        StructureGraph.PickVersion(candidates, new DateOnly(2025, 12, 31)).Should().BeNull();
    }

    [Fact]
    public void PickVersion_SameDay_HighestIdWins()
    {
        StructureGraph.PickVersion([(5, new DateOnly(2026, 1, 1)), (9, new DateOnly(2026, 1, 1))], new DateOnly(2026, 2, 1)).Should().Be(9);
    }

    [Fact]
    public void FindCycle_ReturnsPathBackToStart()
    {
        StructureGraph.FindCycle(Edges((1, 2), (2, 3), (3, 1)), 1).Should().Equal(1, 2, 3, 1);
        StructureGraph.FindCycle(Edges((1, 2), (2, 3), (1, 3)), 1).Should().BeNull();
        StructureGraph.FindCycle(Edges((1, 1)), 1).Should().Equal(new long[] { 1, 1 }, "自己用自己");
    }

    [Fact]
    public void FindCycle_CycleNotThroughStart_NotReported()
    {
        // 2 ↔ 3 的循環不經過 1：只回報經過起點的（起點是這次生效的那一張）
        StructureGraph.FindCycle(Edges((1, 2), (2, 3), (3, 2)), 1).Should().BeNull();
    }

    [Fact]
    public void DownAndUp_CountLongestEdges()
    {
        var edges = Edges((1, 2), (2, 3), (3, 4), (1, 4), (0, 1));
        StructureGraph.Down(edges, 1).Should().Be(3);
        StructureGraph.Up(edges, 1).Should().Be(1);
        StructureGraph.Down(edges, 4).Should().Be(0);
        StructureGraph.Up(edges, 4).Should().Be(4);
    }

    [Fact]
    public void LowLevelCodes_DeepestOccurrence()
    {
        var codes = StructureGraph.LowLevelCodes(Edges((1, 2), (2, 3), (1, 3)));
        codes[1].Should().Be(0);
        codes[2].Should().Be(1);
        codes[3].Should().Be(2, "3 同時是 1 的第一層與 2 的元件，取最深");
    }

    [Theory]
    [InlineData(7, 0.5, 1, 10.0, 3.85)]
    [InlineData(7, 0.2, 1, null, 1.4)]
    [InlineData(120, 2.5, 50, 2.0, 6.12)]
    public void Requirement_ParentTimesQtyOverBaseWithScrap(decimal parent, decimal qty, decimal baseQty, double? scrap, decimal expected) =>
        StructureGraph.Requirement(parent, qty, baseQty, scrap is { } s ? (decimal)s : null).Should().Be(expected);

    [Fact]
    public void Requirement_NonPositiveBase_Null() => StructureGraph.Requirement(1, 1, 0, null).Should().BeNull();

    [Theory]
    [InlineData(FieldType.Rollup, FieldType.Integer, "number", true)]
    [InlineData(FieldType.Formula, FieldType.Decimal, "number", true)]
    [InlineData(FieldType.Rollup, FieldType.Integer, "date", false)]
    [InlineData(FieldType.Rollup, FieldType.Text, "number", false)]
    [InlineData(FieldType.Integer, FieldType.Decimal, null, false)]
    public void DefaultChain_NumericFormulaOrRollup_FillsIntegerOrDecimal(FieldType source, FieldType own, string? resultType, bool ok) =>
        DefaultChain.Compatible(source, own, resultType).Should().Be(ok);
}
