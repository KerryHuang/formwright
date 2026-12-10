using DynamicModules.Domain.Formulas;
using Xunit;

namespace DynamicModules.DomainTests.Formulas;

public class FormulaReferencesTests
{
    [Fact]
    public void Tokens_skip_braces_inside_text_literals()
    {
        Assert.Equal(["1", "a.b"], FormulaReferences.Tokens("IF(\"{tag}\" = \"{2}\", {1}, {a.b})").ToList());
    }

    [Fact]
    public void FieldIds_ignore_numeric_text_and_non_numeric_tokens()
    {
        Assert.Equal([7L], FormulaReferences.FieldIds("IF(\"{3}\" = \"x\", {7}, {f_9})").ToList());
    }

    [Fact]
    public void Unclosed_quote_turns_the_rest_into_text()
    {
        Assert.Equal(["1"], FormulaReferences.Tokens("{1} & \"{2}").ToList());
    }

    [Fact]
    public void Nested_open_brace_restarts_at_the_inner_one()
    {
        Assert.Equal(["b"], FormulaReferences.Tokens("{a{b}").ToList());
    }

    [Fact]
    public void Replace_rewrites_only_references_outside_quotes()
    {
        var result = FormulaReferences.Replace("\"{2}\" & {2} & {x}", t => t == "2" ? "f_2" : null);
        Assert.Equal("\"{2}\" & {f_2} & {x}", result);
    }

    [Theory]
    [InlineData("sales.qty", true)]
    [InlineData("sales.", false)]
    [InlineData("a.b.c", false)]
    [InlineData("a b.c", false)]
    [InlineData("12", false)]
    public void IsQualified_needs_exactly_one_dot_and_no_spaces(string token, bool expected)
    {
        Assert.Equal(expected, FormulaReferences.IsQualified(token));
    }
}
