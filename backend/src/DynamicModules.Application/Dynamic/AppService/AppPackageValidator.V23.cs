using System.Text.RegularExpressions;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 23（tx1a，稅別與幣別核心）：參照欄位的 defaultChain 擴充（flagged、onCreateOnly）、fill.map[].convert、refGuard 陣列與布林條件、
// 公式取位（ROUNDUP、ROUNDDOWN、ROUND 的欄位位數）。22 以下出現新鍵整份拒絕（AppJson.Format23KeysInOlderFormat）。
public static partial class AppPackageValidator
{
    public const int TaxFormatVersion = 23;

    [GeneratedRegex(@"\bROUND\s*\(", RegexOptions.IgnoreCase)]
    private static partial Regex RoundCall();

    [GeneratedRegex(@"\bROUND(UP|DOWN)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RoundUpDown();

    /// <summary>公式用了格式 23 才有的取位：ROUNDUP、ROUNDDOWN，或 ROUND 的位數不是數字常數。位數是最後一個最外層逗號之後的運算式。</summary>
    internal static bool UsesTaxRounding(string formula)
    {
        if (RoundUpDown().IsMatch(formula)) return true;
        foreach (Match call in RoundCall().Matches(formula))
        {
            int depth = 1, lastComma = -1, i = call.Index + call.Length;
            for (; i < formula.Length && depth > 0; i++)
            {
                switch (formula[i])
                {
                    case '(': depth++; break;
                    case ')': depth--; break;
                    case ',' when depth == 1: lastComma = i; break;
                }
            }
            var digits = lastComma < 0 ? "" : formula[(lastComma + 1)..(i - 1)].Trim();
            if (!Regex.IsMatch(digits, @"^\d+(\.\d+)?$")) return true;
        }
        return false;
    }
}
