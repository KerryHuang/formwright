using System.Globalization;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;

namespace DynamicModules.DomainTests.Modules;

/// <summary>#184 轉換超轉容許比例：上限算法與範圍檢查（設計 D-02～D-04、TD-01）。</summary>
public class ConversionToleranceTests
{
    private static decimal D(string s) => decimal.Parse(s, CultureInfo.InvariantCulture);

    [Theory]
    [InlineData("100", "5", "105")]
    [InlineData("10", "5", "10.5")] // D-04：不捨入
    [InlineData("100", "0", "100")]
    [InlineData("100", null, "100")]
    [InlineData("20", "2.55", "20.51")]
    [InlineData("3", "100", "6")]
    public void Limit_IsSourceQuantityPlusPercent(string quantity, string? percent, string expected) =>
        ConversionTolerance.Limit(D(quantity), percent is null ? null : D(percent)).Should().Be(D(expected));

    [Theory]
    [InlineData(null)]
    [InlineData("0")]
    [InlineData("2.55")]
    [InlineData("2.500")]
    [InlineData("100")]
    public void IsValid_AcceptsZeroToHundredWithTwoDecimals(string? percent) =>
        ConversionTolerance.IsValid(percent is null ? null : D(percent)).Should().BeTrue();

    [Theory]
    [InlineData("101")]
    [InlineData("100.01")]
    [InlineData("2.555")]
    [InlineData("-1")]
    [InlineData("-0.01")]
    public void IsValid_RejectsOutOfRange(string percent) => ConversionTolerance.IsValid(D(percent)).Should().BeFalse();

    /// <summary>s2f §8.4：前後各用自己的比例算上限；寫入後在上限內放行，已超量的舊資料只要沒變糟（量沒變多、上限沒變小）也放行。</summary>
    [Theory]
    [InlineData("105", "105", "5", "5", "100", "100", true)]    // 在上限內
    [InlineData("105", "105", "3", "5", "100", "100", false)]   // T-F23：比例調低到 3，上限 103 < 105
    [InlineData("105", "105", "8", "5", "100", "100", true)]    // T-F23：調高到 8
    [InlineData("10", "10", "5", "5", "9.6", "10", true)]       // T-F10：上限 10.08
    [InlineData("10", "10", "5", "5", "9.5", "10", false)]      // T-F10：上限 9.975
    [InlineData("105", "105", "0", "0", "100", "100", true)]    // 已超量的舊資料，數量與比例都沒動
    [InlineData("106", "105", "0", "0", "100", "100", false)]   // 已超量又多轉
    [InlineData("105", "105", "0", "1", "100", "100", false)]   // 已超量又調低比例
    public void Limit_SeparateBeforeAfter(string after, string before, string pAfter, string pBefore, string qtyAfter, string qtyBefore, bool allowed) =>
        ConversionTolerance.Allows(D(after), D(before),
            ConversionTolerance.Limit(D(qtyAfter), D(pAfter)), ConversionTolerance.Limit(D(qtyBefore), D(pBefore))).Should().Be(allowed);
}
