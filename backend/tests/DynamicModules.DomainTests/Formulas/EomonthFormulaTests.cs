using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Formulas;
using Xunit;
using static DynamicModules.DomainTests.Formulas.FormulaTestKit;

namespace DynamicModules.DomainTests.Formulas;

/// <summary>公式函數 EOMONTH（s3c 設計 §10 K-09，驗收 T-K5）：不綁套件格式。</summary>
public class EomonthFormulaTests
{
    /// <summary>1 日期、2 數字、3 文字。</summary>
    private static Module M() => Mod(Fld(1, FieldType.Date), Fld(2, FieldType.Decimal), Fld(3, FieldType.Text));

    private static string? Eval(string expr, params (long id, string json)[] values)
    {
        var m = M();
        var p = FormulaParser.Parse(expr, m);
        Assert.Null(p.Error);
        Assert.Equal(FormulaValueType.Date, p.Type);
        return FormulaEvaluator.Evaluate(p.Node!, m, Values(values), new DateOnly(2026, 1, 1))?.GetString();
    }

    [Theory]
    [InlineData("2026-02-10", 0, "2026-02-28")]   // T-K5 第一例
    [InlineData("2026-01-31", 1, "2026-02-28")]   // T-K5 第二例
    [InlineData("2028-01-15", 1, "2028-02-29")]   // 閏年
    [InlineData("2026-03-31", -1, "2026-02-28")]  // 往前
    [InlineData("2026-12-01", 1, "2027-01-31")]   // 跨年
    public void T_K5_Eomonth(string date, int months, string expected) =>
        Assert.Equal(expected, Eval("EOMONTH({1}, {2})", (1, $"\"{date}\""), (2, months.ToString(System.Globalization.CultureInfo.InvariantCulture))));

    [Fact]
    public void Constant_months_and_fractional_truncates() =>
        Assert.Equal("2026-03-31", Eval("EOMONTH({1}, 1.9)", (1, "\"2026-02-10\"")));

    [Fact]
    public void Empty_date_is_empty() => Assert.Null(Eval("EOMONTH({1}, 0)"));

    [Fact]
    public void Composes_with_dateadd() =>
        Assert.Equal("2026-03-30", Eval("DATEADD(EOMONTH({1}, 1), 30)", (1, "\"2026-01-20\"")));

    [Theory]
    [InlineData("EOMONTH({1})")]
    [InlineData("EOMONTH({2}, 1)")]
    [InlineData("EOMONTH({1}, {1})")]
    [InlineData("EOMONTH({3}, 1)")]
    public void Rejects_wrong_arguments(string expr) => Assert.NotNull(FormulaParser.Parse(expr, M()).Error);
}
