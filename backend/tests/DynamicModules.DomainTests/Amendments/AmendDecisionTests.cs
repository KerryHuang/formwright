using DynamicModules.Domain.Amendments;
using FluentAssertions;

namespace DynamicModules.DomainTests.Amendments;

/// <summary>再確認時對每個既有目標的處理（s2f 設計 §6.3 第 1～4 條）。</summary>
public class AmendDecisionTests
{
    [Theory]
    // 第 1 條：來源列沒變 → 不動（其他條件都不看）
    [InlineData(false, false, "12", true, true, true, AmendAction.None)]
    [InlineData(false, true, "5", true, true, true, AmendAction.None)]
    [InlineData(false, false, "0", true, true, true, AmendAction.None)]
    // 第 2 條：目標已刪或取消 → 數量 > 0 通知重新開立，否則不動
    [InlineData(true, true, "5", true, true, true, AmendAction.NotifyReopen)]
    [InlineData(true, true, "5", false, false, false, AmendAction.NotifyReopen)]
    [InlineData(true, true, "0", true, true, true, AmendAction.None)]
    [InlineData(true, true, null, true, true, true, AmendAction.None)]
    // 第 3 條：數量歸零且宣告 cancelWhenZero → 在 updateWhen 取消，否則通知
    [InlineData(true, false, "0", true, true, true, AmendAction.Cancel)]
    [InlineData(true, false, "0", true, true, false, AmendAction.Cancel)]
    [InlineData(true, false, "0", true, false, true, AmendAction.NotifyChange)]
    // 歸零但沒宣告 cancelWhenZero → 照第 4 條
    [InlineData(true, false, "0", false, true, true, AmendAction.Update)]
    [InlineData(true, false, "0", false, false, true, AmendAction.NotifyChange)]
    // 第 4 條：在 updateWhen 且沒被改過 → 更新；被改過或不在 updateWhen → 通知
    [InlineData(true, false, "12", true, true, true, AmendAction.Update)]
    [InlineData(true, false, null, true, true, true, AmendAction.Update)]
    [InlineData(true, false, "12", true, true, false, AmendAction.NotifyChange)]
    [InlineData(true, false, "12", true, false, true, AmendAction.NotifyChange)]
    [InlineData(true, false, "12", false, false, false, AmendAction.NotifyChange)]
    public void Decide(bool lineChanged, bool targetGoneOrCancelled, string? qtyAfter, bool hasCancelWhenZero,
        bool targetInUpdateWhen, bool targetUntouched, AmendAction expected) =>
        AmendDecision.Decide(lineChanged, targetGoneOrCancelled, qtyAfter is null ? null : decimal.Parse(qtyAfter),
            hasCancelWhenZero, targetInUpdateWhen, targetUntouched).Should().Be(expected);
}
