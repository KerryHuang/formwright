using DynamicModules.Domain.Plans;
using Xunit;

namespace DynamicModules.DomainTests.Plans;

/// <summary>s4p4 計畫執行的計算（設計 §8.1、§8.4、§9.2；T-P25、T-P49、T-P59 的數字）。</summary>
public class PlanMathTests
{
    [Theory]
    [InlineData(200, 500, 150, 500)]       // 一倍就夠
    [InlineData(2000, 1440, 100, 2880)]    // 兩倍
    [InlineData(50, null, 20, 30)]         // 沒有批量補到剛好
    [InlineData(100, 0, 40, 60)]           // 既有資料的 0 當空白（§9.2）
    [InlineData(100, -5, 40, 60)]
    [InlineData(100, 50, 100, 0)]          // 剛好等於門檻不補
    [InlineData(100, 50, 120, 0)]
    public void Suggests_smallest_multiple_reaching_the_threshold(int threshold, int? lot, int supply, int expected) =>
        Assert.Equal(expected, PlanMath.Suggest(threshold, lot, supply));

    [Fact]
    public void Rounds_up_in_the_output_unit()
    {
        Assert.Equal(new PlanQuantity(2, false, null), PlanMath.InUnit(30, 24, 0, 0));       // T-P25：30 → 2 箱
        Assert.Equal(new PlanQuantity(2, false, null), PlanMath.InUnit(2880, 1440, 0, 0));
        Assert.Equal(new PlanQuantity(1.3m, false, null), PlanMath.InUnit(1.25m, 1, 1, 1));
    }

    [Fact]
    public void Falls_back_to_the_base_unit_with_the_original_suggestion()
    {
        Assert.Equal(new PlanQuantity(2880, true, PlanResults.UnitInactive), PlanMath.InUnit(2880, null, 0, 0));   // T-P49 N
        Assert.Equal(new PlanQuantity(1, true, PlanResults.UnitScale), PlanMath.InUnit(1, 24, 1, 0));              // T-P49 I：0.1 箱＝2.4 個
        Assert.Equal(new PlanQuantity(3, true, PlanResults.UnitInactive), PlanMath.InUnit(2.1m, 0, 0, 0));
    }

    [Fact]
    public void Decides_in_the_fixed_order()
    {
        Assert.Equal(PlanResults.Incomplete, PlanMath.Decide(true, false, false, "selfMade", false));
        Assert.Equal(PlanResults.NotNeeded, PlanMath.Decide(false, false, true, "selfMade", false));     // T-P59 乙
        Assert.Equal("selfMade", PlanMath.Decide(false, true, false, "selfMade", false));                // T-P59 甲
        Assert.Equal(PlanResults.NoUnit, PlanMath.Decide(false, true, true, "selfMade", false));         // T-P59 丙
        Assert.Equal(PlanResults.Suggested, PlanMath.Decide(false, true, true, null, true));
        Assert.Throws<InvalidOperationException>(() => PlanMath.Decide(false, true, false, null, true));
    }
}
