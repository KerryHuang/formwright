using DynamicModules.Domain.Plans;
using Xunit;

namespace DynamicModules.DomainTests.Plans;

/// <summary>s4p5 淨需求逐層展開（s4p 設計 §10.3）的純計算；數字取自驗收案例。</summary>
public class NetPlanTests
{
    private static readonly DateOnly Today = new(2027, 1, 12);
    private static readonly NetRule Make = new(HasOutput: true, Explodes: true, Otherwise: null, Fixable: false, BaseUnitUsable: true, Decimals: 0);
    private static readonly NetRule Buy = Make with { Explodes = false };
    private static readonly NetRule Unset = new(false, false, "supplyUnset", Fixable: true, BaseUnitUsable: true, Decimals: 0);

    private sealed class Case
    {
        public Dictionary<long, List<NetDemand>> Demands { get; } = [];
        public Dictionary<long, NetSupply> Supply { get; } = [];
        public Dictionary<long, NetStructure> Structures { get; } = [];
        public Dictionary<long, NetRule?> Rules { get; } = [];

        public Case Item(long id, NetRule? rule, decimal supply = 0, bool supplyMissing = false)
        {
            Rules[id] = rule;
            Supply[id] = new NetSupply(supply, supplyMissing);
            return this;
        }

        public Case Need(long id, decimal? qty, string? due = null, long? origin = null)
        {
            if (!Demands.TryGetValue(id, out var list)) Demands[id] = list = [];
            list.Add(new NetDemand(qty, due is null ? null : DateOnly.Parse(due), origin));
            return this;
        }

        public Case Made(long id, decimal per, params (long Id, decimal? Qty, decimal? Scrap)[] components)
        {
            Structures[id] = new NetStructure(per, components.Select(c => new NetComponent(c.Id, c.Qty, c.Scrap)).ToList());
            return this;
        }

        public Dictionary<long, NetLine> Run() => NetPlan.Compute(Demands, Supply, Structures, id => Rules.GetValueOrDefault(id), Today).ToDictionary(l => l.Subject);
    }

    [Fact]
    public void T_P32_two_levels_match_the_design_table()
    {
        // 1 餐桌、2 桌面板、3 桌腳、4 螺絲包、5 板材、6 塗料；工令 WO-0040 的用料是 2～4 的需求，它的未完工量是餐桌的供給
        var lines = new Case().Item(1, Make, 12).Item(2, Make, 3).Item(3, Buy, 20).Item(4, Buy, 50).Item(5, Buy, 1).Item(6, Buy with { Decimals = 1 })
            .Need(1, 10, "2027-01-15", 900).Need(2, 10, "2027-01-15", 900).Need(3, 40, "2027-01-15", 900).Need(4, 10, "2027-01-15", 900)
            .Made(1, 1, (2, 1, null), (3, 4, null), (4, 1, null)).Made(2, 2, (5, 1, 10), (6, 0.4m, null)).Run();

        void Check(long id, int level, decimal demand, decimal net, decimal? qty, string result)
        {
            var l = lines[id];
            Assert.Equal((level, (decimal?)demand, (decimal?)net, qty, result), (l.Level, l.Demand, l.Net, l.Quantity, l.Result));
            Assert.Empty(l.Notes);
            Assert.Equal((new DateOnly(2027, 1, 15), 900), (l.Due!.Value, l.Origin!.Value));
        }
        Check(1, 0, 10, 0, null, PlanResults.NotNeeded);
        Check(2, 1, 10, 7, 7, PlanResults.Suggested);
        Check(3, 1, 40, 20, 20, PlanResults.Suggested);
        Check(4, 1, 10, 0, null, PlanResults.NotNeeded);
        Check(5, 2, 3.85m, 2.85m, 3, PlanResults.Suggested);
        Check(6, 2, 1.4m, 1.4m, 1.4m, PlanResults.Suggested);
        Assert.Equal(6, lines.Count);
    }

    [Fact]
    public void T_P62a_rounds_the_made_quantity_before_exploding()
    {
        var lines = new Case().Item(1, Make).Item(2, Make).Item(3, Buy).Need(1, 1).Made(1, 10, (2, 11, null)).Made(2, 1, (3, 10, null)).Run();
        Assert.Equal((1.1m, 2m), (lines[2].Demand!.Value, lines[2].Quantity!.Value));
        Assert.Equal(20, lines[3].Demand);   // 照 2 個備料，不是 11
    }

    [Fact]
    public void T_P62b_keeps_passing_the_mark_through_a_covered_subject()
    {
        var lines = new Case().Item(1, Make).Item(2, Make, 10).Item(3, Buy).Need(1, null).Need(2, 5, "2027-02-01").Made(1, 1, (2, 1, null)).Made(2, 1, (3, 1, null)).Run();
        Assert.Equal(PlanResults.Incomplete, lines[1].Result);
        Assert.Equal((PlanResults.NotNeeded, 5m), (lines[2].Result, lines[2].Demand!.Value));
        Assert.Equal([PlanResults.UpstreamIncomplete], lines[2].Notes);
        Assert.Equal((PlanResults.NotNeeded, 0m), (lines[3].Result, lines[3].Demand!.Value));
        Assert.Equal([PlanResults.UpstreamIncomplete], lines[3].Notes);   // 沒有「需求沒有交期」
    }

    [Fact]
    public void T_P62c_unknown_supply_without_demand_is_not_listed_and_passes_nothing()
    {
        Assert.Empty(new Case().Item(1, Make, supplyMissing: true).Item(2, Buy).Made(1, 1, (2, 1, null)).Run());
        // 有需求列但都已出完（0）也一樣
        Assert.Empty(new Case().Item(1, Make, supplyMissing: true).Item(2, Buy).Need(1, 0, "2027-01-01").Made(1, 1, (2, 1, null)).Run());
    }

    [Fact]
    public void T_P62d_unusable_unit_does_not_explode()
    {
        var lines = new Case().Item(1, Make with { BaseUnitUsable = false }).Item(2, Buy).Need(1, 10).Made(1, 1, (2, 4, null)).Run();
        Assert.Equal((PlanResults.NoUnit, (decimal?)null), (lines[1].Result, lines[1].Quantity));
        Assert.Equal((PlanResults.NotNeeded, 0m), (lines[2].Result, lines[2].Demand!.Value));
        Assert.Equal([PlanResults.UpstreamIncomplete], lines[2].Notes);
    }

    [Fact]
    public void T_P62eg_marks_go_down_every_level_and_expose_unknown_supply()
    {
        var lines = new Case().Item(1, Make).Item(2, Buy).Item(3, Buy).Item(4, Buy, supplyMissing: true).Need(1, null)
            .Made(1, 1, (2, 1, null), (4, 1, null)).Made(2, 1, (3, 1, null)).Run();
        Assert.Equal([PlanResults.UpstreamIncomplete], lines[2].Notes);
        Assert.Equal([PlanResults.UpstreamIncomplete], lines[3].Notes);
        Assert.Equal((PlanResults.Incomplete, 0m), (lines[4].Result, lines[4].Demand!.Value));
        Assert.Equal([PlanResults.UpstreamIncomplete], lines[4].Notes);
    }

    [Fact]
    public void T_P62f_a_subject_that_never_explodes_starts_no_mark()
    {
        Assert.Equal([1L], new Case().Item(1, Buy).Item(2, Buy).Need(1, 5).Made(1, 1, (2, 1, null)).Run().Keys);
        // 外購品自己算不出需求，也不會自己開始標記
        Assert.Equal([1L], new Case().Item(1, Buy).Item(2, Buy).Need(1, null).Made(1, 1, (2, 1, null)).Run().Keys);
        // 走到保底結果的（這次安裝沒有產出會處理它）也一樣
        Assert.Equal([1L], new Case().Item(1, Unset with { Otherwise = "buyNotOpen", Fixable = false }).Item(2, Buy).Need(1, 5).Made(1, 1, (2, 1, null)).Run().Keys);
    }

    [Fact]
    public void T_P35_otherwise_marks_the_components_and_known_demand_is_still_suggested()
    {
        var c = new Case().Item(1, Unset).Item(2, Buy, 10).Need(1, 7).Need(2, 40).Made(1, 1, (2, 1, null));
        var lines = c.Run();
        Assert.Equal("supplyUnset", lines[1].Result);
        Assert.Equal((PlanResults.Suggested, 30m), (lines[2].Result, lines[2].Quantity!.Value));
        Assert.Contains(PlanResults.UpstreamIncomplete, lines[2].Notes);
        lines = c.Need(1, null).Run();   // 改成需求算不出來：先標資料不完整，下層一樣
        Assert.Equal(PlanResults.Incomplete, lines[1].Result);
        Assert.Equal((30m, true), (lines[2].Quantity!.Value, lines[2].Notes.Contains(PlanResults.UpstreamIncomplete)));
    }

    [Fact]
    public void T_P35_made_without_a_structure_is_still_suggested()
    {
        var line = new Case().Item(1, Make).Need(1, 3, "2027-01-11").Run()[1];
        Assert.Equal((PlanResults.Suggested, 3m), (line.Result, line.Quantity!.Value));
        Assert.Equal([PlanResults.NoStructure, PlanResults.Overdue], line.Notes);
        // 不缺就不用展開，不必提示
        Assert.Empty(new Case().Item(1, Make, 3).Need(1, 3, "2027-01-20").Run()[1].Notes);
    }

    [Fact]
    public void Incomplete_wins_over_the_other_results()
    {
        Assert.Equal(PlanResults.Incomplete, new Case().Item(1, Unset, supplyMissing: true).Need(1, 5).Run()[1].Result);
        Assert.Equal(PlanResults.NotNeeded, new Case().Item(1, Unset with { BaseUnitUsable = false }, 5).Need(1, 5).Run()[1].Result);
    }

    [Fact]
    public void T_P53_due_date_is_the_earliest_filled_one()
    {
        var lines = new Case().Item(1, Buy).Item(2, Buy).Item(4, Buy).Item(5, Make).Item(6, Buy).Item(7, Buy).Item(8, Buy, 5)
            .Need(1, 1, "2027-01-20").Need(1, 1).Need(2, 1, "2027-01-10").Need(4, 1).Need(5, 1).Need(7, 1, "2027-01-25").Need(7, 1, "2027-01-18").Need(8, 5)
            .Made(5, 1, (6, 1, null)).Run();
        Assert.Equal(new DateOnly(2027, 1, 20), lines[1].Due);
        Assert.Empty(lines[1].Notes);
        Assert.Equal([PlanResults.Overdue], lines[2].Notes);
        foreach (var id in new[] { 4L, 5, 6 })
        {
            Assert.Null(lines[id].Due);
            Assert.Equal([PlanResults.NoDate], lines[id].Notes);
        }
        Assert.Equal(new DateOnly(2027, 1, 18), lines[7].Due);
        Assert.Empty(lines[8].Notes);   // 不缺：沒有「需求沒有交期」
    }

    [Fact]
    public void T_P38_origin_only_when_every_effective_demand_agrees()
    {
        long? Origin(params NetDemand[] demands)
        {
            var c = new Case().Item(1, Make).Item(2, Make).Made(1, 1, (2, 1, null));
            c.Demands[1] = [.. demands];
            var lines = c.Run();
            Assert.Equal(lines[1].Origin, lines[2].Origin);   // 展開的需求沿用上層的來源
            return lines[1].Origin;
        }
        Assert.Equal(7, Origin(new(5, null, 7), new(1, null, 7)));
        Assert.Null(Origin(new(5, null, 7), new(1, null, 8)));
        Assert.Null(Origin(new(5, null, 7), new(1, null, null)));
        // 已出完、已領完的列不參與來源與需求日
        Assert.Equal(7, Origin(new(5, null, 7), new(0, new(2027, 1, 1), 8), new(0, null, null)));
        Assert.Null(new Case().Item(1, Make).Need(1, 5, null, 7).Need(1, 0, "2027-01-01").Run()[1].Due);
    }

    [Fact]
    public void T_P38_a_shared_component_of_two_origins_has_the_earliest_date_and_no_origin()
    {
        var line = new Case().Item(1, Make).Item(2, Make).Item(3, Make).Need(1, 1, "2027-01-20", 7).Need(2, 1, "2027-01-15", 8)
            .Made(1, 1, (3, 1, null)).Made(2, 1, (3, 1, null)).Run()[3];
        Assert.Equal((new DateOnly(2027, 1, 15), (long?)null, 2m), (line.Due!.Value, line.Origin, line.Quantity!.Value));
    }

    [Fact]
    public void T_P55_sums_the_components_before_rounding()
    {
        var c = new Case().Item(1, Make).Item(2, Make).Item(3, Make).Item(9, Buy);
        foreach (var id in new[] { 1L, 2, 3 }) c.Need(id, 1).Made(id, 10, (9, 11, null));
        Assert.Equal((3.3m, 4m), (c.Run()[9].Demand!.Value, c.Run()[9].Quantity!.Value));
    }

    [Fact]
    public void Endless_decimals_do_not_round_up_an_extra_unit()
    {
        // 三個各需 2/3：加起來是 2，除不盡的尾數不能多進位成 3
        var c = new Case().Item(1, Make).Item(2, Make).Item(3, Make).Item(9, Buy);
        foreach (var id in new[] { 1L, 2, 3 }) c.Need(id, 2).Made(id, 3, (9, 1, null));
        Assert.Equal((2m, 2m), (c.Run()[9].Demand!.Value, c.Run()[9].Quantity!.Value));
    }

    /// <summary>
    /// 需求合計精確到小數 12 位（s4p 設計 D-19、§10.3）：缺 10⁻¹² 以上一定算缺、照樣進位建議；更小的是除不盡的尾數，不算缺。
    /// </summary>
    [Theory]
    [InlineData("0.000000000001", 1)]
    [InlineData("0.000000000002", 1)]
    [InlineData("0.001", 1)]
    [InlineData("1.000000000001", 2)]
    [InlineData("0.0000000000001", null)]
    [InlineData("0", null)]
    public void Shortage_counts_down_to_twelve_decimals(string shortage, int? expected)
    {
        var missing = decimal.Parse(shortage, System.Globalization.CultureInfo.InvariantCulture);
        // 直接的需求，以及由上層展開來的需求，邊界相同
        var direct = new Case().Item(9, Buy, supply: 5).Need(9, 5 + missing).Run()[9];
        var exploded = new Case().Item(1, Make).Item(9, Buy, supply: 5).Need(1, 1).Made(1, 1, (9, 5 + missing, null)).Run()[9];
        foreach (var line in new[] { direct, exploded })
        {
            Assert.Equal(expected, (int?)line.Quantity);
            Assert.Equal(expected is null ? PlanResults.NotNeeded : PlanResults.Suggested, line.Result);
        }
    }

    [Fact]
    public void A_component_waits_for_every_parent_level()
    {
        // 3 同時是 1 與 2 的元件，2 又是 1 的元件：3 要等 2 算完
        var lines = new Case().Item(1, Make).Item(2, Make).Item(3, Buy).Need(1, 2).Made(1, 1, (2, 1, null), (3, 1, null)).Made(2, 1, (3, 5, null)).Run();
        Assert.Equal((2, 12m), (lines[3].Level, lines[3].Demand!.Value));
    }

    [Fact]
    public void Broken_structure_numbers_make_the_component_incomplete()
    {
        Assert.Equal(PlanResults.Incomplete, new Case().Item(1, Make).Item(2, Buy).Need(1, 2).Made(1, 0, (2, 1, null)).Run()[2].Result);
        Assert.Equal(PlanResults.Incomplete, new Case().Item(1, Make).Item(2, Buy).Need(1, 2).Made(1, 1, (2, null, null)).Run()[2].Result);
    }

    [Fact]
    public void Subjects_out_of_scope_are_ignored()
    {
        // 對象條件不成立（例：服務）的元件與需求
        Assert.Equal([1L], new Case().Item(1, Make).Item(2, null).Need(1, 2).Need(2, 3).Made(1, 1, (2, 1, null)).Run().Keys);
    }

    [Fact]
    public void Finds_a_cycle_before_computing()
    {
        var c = new Case().Made(1, 1, (2, 1, null)).Made(2, 1, (3, 1, null)).Made(3, 1, (2, 1, null));
        Assert.Equal([2L, 3, 2], NetPlan.FindCycle(c.Structures)!);
        Assert.Null(NetPlan.FindCycle(new Case().Made(1, 1, (2, 1, null)).Made(2, 1, (3, 1, null)).Structures));
    }
}
