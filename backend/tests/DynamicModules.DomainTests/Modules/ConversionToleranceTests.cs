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
}
