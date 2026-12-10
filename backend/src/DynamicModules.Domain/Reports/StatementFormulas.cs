using System.Text.RegularExpressions;
using DynamicModules.Domain.Formulas;

namespace DynamicModules.Domain.Reports;

/// <summary>
/// 列結構報表的公式列（s3b4 設計 §8.2、D-18）：驗證與逐欄計算，純函式。運算式沿用 <see cref="FormulaParser"/>，只收四則、括號、ROUND、IF，
/// 用 {列代號} 引用其他資料列或公式列；引用的是顯示值（反號之後，U-11）；除以 0、任一運算元為空白都是空白。
/// </summary>
public static partial class StatementFormulas
{
    /// <summary>Missing 不存在的列、Heading 標題列、Self 自己、Cycle 循環、Syntax 運算式本身有問題（Message 是原因）。</summary>
    public enum Problem { Missing, Heading, Self, Cycle, Syntax }

    public sealed record Issue(int LineIndex, Problem Problem, string? Message = null);

    [GeneratedRegex(@"\{([^{}]*)\}")]
    private static partial Regex RefPattern();

    /// <summary>每一個公式列的問題（一列只回報第一個）；列代號重複由呼叫端另外檢查。</summary>
    public static IReadOnlyList<Issue> Validate(IReadOnlyList<ReportLine> lines)
    {
        var index = IndexOf(lines);
        var issues = new List<Issue>();
        var deps = new Dictionary<int, HashSet<int>>();
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].Type != ReportLine.Types.Formula) continue;
            var refs = RefPattern().Matches(lines[i].Expression ?? "").Select(m => m.Groups[1].Value).ToList();
            var problem = refs.Select(code => !index.TryGetValue(code, out var j) ? Problem.Missing
                : j == i ? Problem.Self
                : lines[(int)j].Type == ReportLine.Types.Heading ? Problem.Heading
                : (Problem?)null).FirstOrDefault(p => p is not null);
            if (problem is { } p) { issues.Add(new Issue(i, p)); continue; }
            var parsed = FormulaParser.ParseStatement(lines[i].Expression, index);
            if (parsed.Error is { } error) { issues.Add(new Issue(i, Problem.Syntax, error)); continue; }
            deps[i] = parsed.FieldRefs.Select(r => (int)r).ToHashSet();
        }

        // 循環：只看已通過上面檢查的公式列；每一列只回報一次
        var state = new Dictionary<int, int>();   // 1 走訪中、2 完成
        bool Cyclic(int node)
        {
            if (state.TryGetValue(node, out var s)) return s == 1;
            state[node] = 1;
            var cyclic = deps.TryGetValue(node, out var next) && next.Any(n => deps.ContainsKey(n) && Cyclic(n));
            state[node] = 2;
            return cyclic;
        }
        foreach (var node in deps.Keys.Order().ToList())
            if (issues.All(x => x.LineIndex != node) && Cyclic(node)) issues.Add(new Issue(node, Problem.Cycle));
        return issues.OrderBy(x => x.LineIndex).ToList();
    }

    private static Dictionary<string, long> IndexOf(IReadOnlyList<ReportLine> lines)
    {
        var index = new Dictionary<string, long>();
        for (var i = 0; i < lines.Count; i++) index.TryAdd(lines[i].Id, i);
        return index;
    }

    /// <summary>
    /// 逐欄算出每一列的值。<paramref name="data"/>[i] 是第 i 列的顯示值（資料列才有，其餘為 null）；回傳的陣列補上公式列。
    /// 通過 <see cref="Validate"/> 的列結構才呼叫；萬一仍有問題的公式列（定義被直接改壞）整列空白，不丟例外。
    /// </summary>
    public static decimal?[]?[] Evaluate(IReadOnlyList<ReportLine> lines, IReadOnlyList<decimal?[]?> data, int columns)
    {
        var index = IndexOf(lines);
        var result = new decimal?[lines.Count][];
        for (var i = 0; i < lines.Count; i++) result[i] = data[i]!;
        var issues = Validate(lines).Select(x => x.LineIndex).ToHashSet();
        var done = new Dictionary<int, decimal?[]>();

        decimal?[] Row(int i)
        {
            if (done.TryGetValue(i, out var cached)) return cached;
            var blank = new decimal?[columns];
            done[i] = blank;   // 防循環（Validate 已擋，這裡只是保險）
            if (lines[i].Type != ReportLine.Types.Formula || issues.Contains(i)) return done[i] = data[i] ?? blank;
            var node = FormulaParser.ParseStatement(lines[i].Expression, index).Node!;
            var rows = new Dictionary<long, decimal?[]>();
            foreach (var j in Refs(node)) rows[j] = Row((int)j);
            var values = new decimal?[columns];
            for (var c = 0; c < columns; c++)
                values[c] = Eval(node, j => rows[j][c]) is decimal d ? d : null;
            return done[i] = values;
        }
        for (var i = 0; i < lines.Count; i++)
            if (lines[i].Type == ReportLine.Types.Formula) result[i] = Row(i);
        return result;
    }

    private static IEnumerable<long> Refs(FormulaNode node) => node switch
    {
        FieldRefNode r => [r.FieldId],
        NegateNode n => Refs(n.Operand),
        BinaryNode b => Refs(b.Left).Concat(Refs(b.Right)),
        CompareNode c => Refs(c.Left).Concat(Refs(c.Right)),
        RoundNode r => Refs(r.Value).Concat(Refs(r.Digits)),
        IfNode i => Refs(i.Condition).Concat(Refs(i.Then)).Concat(Refs(i.Else)),
        _ => [],
    };

    /// <summary>decimal 求值：任一運算元沒有值、除以 0、溢位都是 null；IF 的條件是比較。</summary>
    private static object? Eval(FormulaNode node, Func<long, decimal?> value)
    {
        try
        {
            switch (node)
            {
                case NumberNode n: return n.Value;
                case FieldRefNode r: return value(r.FieldId);
                case NegateNode neg: return Eval(neg.Operand, value) is decimal v ? -v : null;
                case BinaryNode b:
                    if (Eval(b.Left, value) is not decimal l || Eval(b.Right, value) is not decimal r2) return null;
                    return b.Op switch { '+' => l + r2, '-' => l - r2, '*' => l * r2, _ => r2 == 0 ? null : (object)(l / r2) };
                case RoundNode rn:
                    if (Eval(rn.Value, value) is not decimal rv || Eval(rn.Digits, value) is not decimal rd) return null;
                    return Math.Round(rv, (int)Math.Clamp(decimal.Truncate(rd), 0, ReportLine.MaxDecimals), MidpointRounding.AwayFromZero);
                case CompareNode c:
                    if (Eval(c.Left, value) is not decimal cl || Eval(c.Right, value) is not decimal cr) return null;
                    var cmp = cl.CompareTo(cr);
                    return c.Op switch { "=" => cmp == 0, "<>" => cmp != 0, "<" => cmp < 0, "<=" => cmp <= 0, ">" => cmp > 0, _ => cmp >= 0 };
                case IfNode i:
                    return Eval(i.Condition, value) is bool cond ? Eval(cond ? i.Then : i.Else, value) : null;
                default: return null;
            }
        }
        catch (OverflowException) { return null; }
    }
}
