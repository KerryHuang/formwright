using System.Text.Json;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Formulas;
using Xunit;
using static DynamicModules.DomainTests.Formulas.FormulaTestKit;

namespace DynamicModules.DomainTests.Formulas;

/// <summary>布林欄位當 IF 條件（s2e §4.11；驗收 T-B10(1)～(3)）。欄位 1 integer、8 boolean、9 boolean、10 enum。</summary>
public class FormulaBooleanTests
{
    private static readonly DateOnly Today = new(2026, 11, 3);

    private static Module M() => Mod(Fld(1, FieldType.Integer), Fld(8, FieldType.Boolean), Fld(9, FieldType.Boolean), Fld(10, FieldType.Enum));

    private static JsonElement? Eval(string expr, Dictionary<string, JsonElement?> values)
    {
        var m = M();
        var p = FormulaParser.Parse(expr, m);
        Assert.Null(p.Error);
        return FormulaEvaluator.Evaluate(p.Node!, m, values, Today);
    }

    [Theory]
    [InlineData("true", 7)]
    [InlineData("false", 0)]
    [InlineData("null", 0)]
    public void If_BooleanCondition(string b, int expected) =>
        Assert.Equal(expected, Eval("IF({8}, {1}, 0)", Values((1, "7"), (8, b)))!.Value.GetInt32());

    [Fact]
    public void If_BooleanMissing_IsFalse() =>
        Assert.Equal(0, Eval("IF({8}, {1}, 0)", Values((1, "7")))!.Value.GetInt32());

    [Theory]
    [InlineData("true", "true", 1)]
    [InlineData("true", "false", 2)]
    [InlineData("false", "true", 3)]
    [InlineData("false", "false", 3)]
    public void If_Nested(string b, string b2, int expected) =>
        Assert.Equal(expected, Eval("IF({8}, IF({9}, 1, 2), 3)", Values((8, b), (9, b2)))!.Value.GetInt32());

    [Theory]
    [InlineData("{8} + 1")]
    [InlineData("{8} = 1")]
    [InlineData("1 = {8}")]
    [InlineData("IF({1} > 0, {8}, 0)")]
    [InlineData("IF({1} > 0, 0, {8})")]
    [InlineData("{8}")]
    [InlineData("-{8}")]
    [InlineData("ROUND({8}, 0)")]
    public void Boolean_OutsideIfCondition_Rejected(string expr) =>
        Assert.Equal("布林欄位 8 只能當 IF 的條件", FormulaParser.Parse(expr, M()).Error);

    [Fact]
    public void Enum_StillRejected() =>
        Assert.Equal("欄位 10 的型別不能用在公式", FormulaParser.Parse("IF({10}, 1, 0)", M()).Error);

    [Fact]
    public void Boolean_Refs_Collected() =>
        Assert.Contains(8L, FormulaParser.Parse("IF({8}, {1}, 0)", M()).FieldRefs);
}
