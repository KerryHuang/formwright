using DynamicModules.Domain.Conversions;
using FluentAssertions;
using Xunit;

namespace DynamicModules.DomainTests.Conversions;

/// <summary>分組拆單（K-01）的複合分組鍵：值裡含任何字元都不能讓兩組不同的值撞成同一個鍵（s4p1 修正第一輪必修 2）。</summary>
public class ConversionGroupingTests
{
    [Fact]
    public void Composite_key_does_not_collide_when_values_contain_the_old_separator()
    {
        var a = ConversionGrouping.CompositeKey(["a\u001fb", "c"]);
        var b = ConversionGrouping.CompositeKey(["a", "b\u001fc"]);
        a.Should().NotBeNull();
        b.Should().NotBeNull();
        a.Should().NotBe(b);
        ConversionGrouping.Group(new[] { a!, b! }, k => k).Should().HaveCount(2, "兩列分組值不同，要產生兩張");
    }

    [Fact]
    public void Tuple_key_does_not_collide_on_separator_null_or_empty()
    {
        ConversionGrouping.TupleKey(["a\u001fb", "c"]).Should().NotBe(ConversionGrouping.TupleKey(["a", "b\u001fc"]));
        ConversionGrouping.TupleKey(["1", null]).Should().NotBe(ConversionGrouping.TupleKey(["1", ""]), "空白（null）與空字串是不同的維度值");
        ConversionGrouping.TupleKey(["1"]).Should().NotBe(ConversionGrouping.TupleKey(["1", null]), "長度不同不能撞");
        ConversionGrouping.TupleKey(["1", "2"]).Should().Be(ConversionGrouping.TupleKey(["1", "2"]));
    }

    [Fact]
    public void Composite_key_is_stable_and_blank_part_gives_null()
    {
        ConversionGrouping.CompositeKey(["x", "1"]).Should().Be(ConversionGrouping.CompositeKey(["x", "1"]));
        ConversionGrouping.CompositeKey(["x", null]).Should().BeNull();
        ConversionGrouping.CompositeKey(["甲"]).Should().Be("甲", "單一分組欄位的鍵就是正規化後的值");
    }
}
