using DynamicModules.Domain.Text;
using FluentAssertions;

namespace DynamicModules.DomainTests.Text;

/// <summary>安全截字（#228）：以 UTF-16 長度計，不切開代理字元對；可在截斷時補省略符號。</summary>
public class TextCutTests
{
    private const string Smile = "😀";   // 一個代理字元對（2 個 UTF-16 字元）

    [Fact]
    public void ShortString_Unchanged() => TextCut.Cut("abc", 5).Should().Be("abc");

    [Fact]
    public void ExactLength_Unchanged() => TextCut.Cut("abcde", 5).Should().Be("abcde");

    [Fact]
    public void Longer_CutToMax() => TextCut.Cut("abcdef", 5).Should().Be("abcde");

    [Fact]
    public void Null_StaysNull() => TextCut.Cut(null, 5).Should().BeNull();

    [Fact]
    public void EmojiAcrossBoundary_DropsWholePair()
    {
        // "abcd😀" 長度 6，max 5 會落在代理字元對中間：整個 emoji 不要，不留落單的高位代理字元
        var cut = TextCut.Cut("abcd" + Smile, 5);
        cut.Should().Be("abcd");
        char.IsHighSurrogate(cut[^1]).Should().BeFalse();
    }

    [Fact]
    public void EmojiEndingAtBoundary_Kept() => TextCut.Cut("abc" + Smile + "x", 5).Should().Be("abc" + Smile);

    [Fact]
    public void EmojiExactLength_Unchanged() => TextCut.Cut("abc" + Smile, 5).Should().Be("abc" + Smile);

    [Fact]
    public void MaxZero_Empty() => TextCut.Cut(Smile, 0).Should().BeEmpty();

    [Fact]
    public void Ellipsis_AppendedOnlyWhenCut()
    {
        TextCut.Cut("abcdef", 5, "…").Should().Be("abcd…");
        TextCut.Cut("abcde", 5, "…").Should().Be("abcde");
        TextCut.Cut("abc", 5, "…").Should().Be("abc");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void NonPositiveMax_Empty_EvenWithEllipsis(int max)
    {
        TextCut.Cut("abc", max).Should().BeEmpty();
        TextCut.Cut("abc", max, "…").Should().BeEmpty();
        TextCut.Cut("", max, "...").Should().BeEmpty();
        TextCut.Cut(null, max, "…").Should().BeNull();
    }

    [Fact]
    public void EllipsisLongerThanMax_EllipsisItselfCut() =>
        TextCut.Cut("abcdef", 2, "...").Should().Be("..");

    [Fact]
    public void EllipsisLongerThanMax_DoesNotSplitPairInEllipsis() =>
        TextCut.Cut("abcdef", 2, "." + Smile).Should().Be(".");

    [Fact]
    public void EllipsisEqualToMax_OnlyEllipsis() =>
        TextCut.Cut("abcdef", 3, "...").Should().Be("...");

    [Fact]
    public void Ellipsis_DoesNotSplitPair()
    {
        // 留 4 個字元給內文會切開 emoji：退一格，總長仍不超過 max
        var cut = TextCut.Cut("abc" + Smile + "xyz", 5, "…");
        cut.Should().Be("abc…");
        cut.Length.Should().BeLessThanOrEqualTo(5);
    }
}
