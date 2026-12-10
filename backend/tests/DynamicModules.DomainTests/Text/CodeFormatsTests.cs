using System.Text.RegularExpressions;
using DynamicModules.Domain.Text;
using FluentAssertions;
using Xunit;

namespace DynamicModules.DomainTests.Text;

public class CodeFormatsTests
{
    [Theory]
    // 樣式, 單一字母可否, 大寫可否, 底線可否, 連字號可否
    [InlineData(CodeFormats.ModuleKey, false, false, false, true)]
    [InlineData(CodeFormats.ItemCode, true, false, false, true)]
    [InlineData(CodeFormats.MemberCode, true, true, true, false)]
    [InlineData(CodeFormats.OptionCode, true, false, true, true)]
    [InlineData(CodeFormats.ResultName, true, true, false, false)]
    public void AcceptedSet(string pattern, bool single, bool upper, bool underscore, bool hyphen)
    {
        bool Ok(string s) => Regex.IsMatch(s, pattern);

        Ok("a").Should().Be(single);
        Ok("aB").Should().Be(upper);
        Ok("a_").Should().Be(underscore);
        Ok("a-").Should().Be(hyphen);
        Ok("a1").Should().BeTrue();
        Ok("a" + new string('1', 39)).Should().BeTrue();
        Ok("a" + new string('1', 40)).Should().BeFalse();
        Ok("").Should().BeFalse();
        Ok("1a").Should().BeFalse();
        Ok("Ab").Should().BeFalse();
        Ok("a.b").Should().BeFalse();
        Ok("!ab").Should().BeFalse();
        Ok("ab!").Should().BeFalse();
        Ok(" ab").Should().BeFalse();
        Ok("ab ").Should().BeFalse();
    }

    /// <summary>.NET 的 <c>$</c> 允許結尾多一個換行。這是刻意鎖定的現行語意，不是期望的新規則；改成 <c>\z</c> 會讓本測試紅。</summary>
    [Theory]
    [InlineData(CodeFormats.ModuleKey)]
    [InlineData(CodeFormats.ItemCode)]
    [InlineData(CodeFormats.MemberCode)]
    [InlineData(CodeFormats.OptionCode)]
    [InlineData(CodeFormats.ResultName)]
    public void TrailingNewline_IsAccepted_LockingCurrentDollarAnchorSemantics(string pattern) =>
        Regex.IsMatch("ab\n", pattern).Should().BeTrue();
}
