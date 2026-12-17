using DynamicModules.Application.Dynamic.FieldService.Data;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>查表帶值的相依排序與循環判斷（#502）：穩定排序、自我引用不算相依、循環回 null。</summary>
public class LookupOrderTests
{
    /// <summary>欄位 id 依條件讀取 reads 的值；取值欄位隨便填。</summary>
    private static (long Id, LookupConfig Lookup) Node(long id, params long[] reads) =>
        (id, new LookupConfig(1, [.. reads.Select(r => new LookupMatchItem(99, r, null, false, null))], null, 98, null, null, null, false, false));

    [Fact]
    public void NoDependency_KeepsOriginalOrder() =>
        LookupOrder.Sort([Node(1, 50), Node(2, 51), Node(3)]).Should().Equal(0, 1, 2);

    [Fact]
    public void Dependent_MovesAfterItsSource_OthersKeepPlace()
    {
        // 費率(1) 讀 級距(3)；其他沒相依：級距排到費率前面，其餘維持原順序
        LookupOrder.Sort([Node(1, 3), Node(2), Node(3, 50), Node(4)]).Should().Equal(1, 2, 0, 3);
    }

    [Fact]
    public void Chain_ResolvedTransitively() =>
        LookupOrder.Sort([Node(1, 2), Node(2, 3), Node(3)]).Should().Equal(2, 1, 0);

    [Fact]
    public void ReadsNonLookupField_NotADependency() =>
        LookupOrder.Sort([Node(1, 7), Node(2)]).Should().Equal(0, 1);

    [Fact]
    public void ReadsItself_NotACycle() =>
        LookupOrder.Sort([Node(1, 1), Node(2, 1)]).Should().Equal(0, 1);

    [Fact]
    public void Cycle_ReturnsNull()
    {
        LookupOrder.Sort([Node(1, 2), Node(2, 1)]).Should().BeNull();
        LookupOrder.Sort([Node(1, 2), Node(2, 3), Node(3, 1), Node(4)]).Should().BeNull();
    }

    [Fact]
    public void InCycle_OnlyNodesOnTheCycle()
    {
        var nodes = new[] { Node(1, 2), Node(2, 1), Node(3, 1), Node(4) };
        LookupOrder.InCycle(nodes, 1).Should().BeTrue();
        LookupOrder.InCycle(nodes, 2).Should().BeTrue();
        LookupOrder.InCycle(nodes, 3).Should().BeFalse("3 讀到循環但自己不在循環上");
        LookupOrder.InCycle(nodes, 4).Should().BeFalse();
    }

    [Fact]
    public void CycleEdges_OnlyEdgesInsideCycles_SelfReferenceExcluded()
    {
        // 1↔2 是環；3 讀 1（不在環內）；4 讀自己
        var edges = LookupOrder.CycleEdges([Node(1, 2), Node(2, 1), Node(3, 1), Node(4, 4)]);
        edges.Should().BeEquivalentTo(new HashSet<(long, long)> { (1, 2), (2, 1) });
    }

    [Fact]
    public void CycleEdges_RewiringTwoCyclesIntoOne_HasNewEdgesEvenWithSameMembers()
    {
        // 舊：1↔2、3↔4；重接成 1→4→3→2→1：成員同為四欄，但 1→4、3→2 是新的環內邊
        var before = LookupOrder.CycleEdges([Node(1, 2), Node(2, 1), Node(3, 4), Node(4, 3)]);
        var after = LookupOrder.CycleEdges([Node(1, 4), Node(2, 1), Node(3, 2), Node(4, 3)]);
        after.Except(before).Should().BeEquivalentTo(new HashSet<(long, long)> { (1, 4), (3, 2) });
        // 純粹移除相依：2、4 改讀別的，環全拆，沒有新邊
        LookupOrder.CycleEdges([Node(1, 2), Node(2, 9), Node(3, 4), Node(4, 9)]).Except(before).Should().BeEmpty();
        // 原封不動
        LookupOrder.CycleEdges([Node(1, 2), Node(2, 1), Node(3, 4), Node(4, 3)]).Except(before).Should().BeEmpty();
    }

    private static Module ModuleOf(params (long Id, LookupConfig? Lookup)[] fields) => new()
    {
        Blocks = [new Block { Fields = [.. fields.Select(f => new Field
        {
            Id = f.Id, Status = FieldStatus.Active, Config = new FieldConfig { Lookup = f.Lookup }
        })] }]
    };

    [Fact]
    public void CheckLookupCycle_SavingFieldThatClosesCycle_Rejected()
    {
        // 1 讀 2；現在存 2 讀 1 → 形成循環
        var module = ModuleOf((1, Node(1, 2).Lookup), (2, null));
        var closing = Node(2, 1).Lookup;
        var result = FieldRules.CheckLookupCycle(module, module.Blocks[0].Fields[1], "級距", closing);
        result.Should().NotBeNull();
        result!.IsInvalid.Should().BeTrue();
        result.Errors["Config.Lookup"].Single().Should().Contain("形成循環").And.Contain("級距");
    }

    [Fact]
    public void CheckLookupCycle_NoCycle_AndLegacyCycleElsewhereIgnored()
    {
        // 1、2 是舊的循環；存無關的 3（讀 4）不受影響，新欄位（Id 0）讀 1 也不在循環上
        var module = ModuleOf((1, Node(1, 2).Lookup), (2, Node(2, 1).Lookup), (3, null), (4, null));
        FieldRules.CheckLookupCycle(module, module.Blocks[0].Fields[2], "x", Node(3, 4).Lookup).Should().BeNull();
        FieldRules.CheckLookupCycle(module, new Field { Id = 0 }, "x", Node(0, 1).Lookup).Should().BeNull();
    }
}
