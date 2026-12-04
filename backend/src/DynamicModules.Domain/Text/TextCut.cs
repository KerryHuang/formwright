using System.Diagnostics.CodeAnalysis;

namespace DynamicModules.Domain.Text;

/// <summary>全系統唯一的截字函式（#228）。</summary>
public static class TextCut
{
    /// <summary>
    /// 截到最多 <paramref name="max"/> 個 UTF-16 字元，不留下落單的高位代理字元（emoji 落在邊界就整個不要）。
    /// 給了 <paramref name="ellipsis"/> 時，只在真的截斷時補在結尾；省略符號不短於 <paramref name="max"/> 就只回截短的省略符號。
    /// 總長一律不超過 <paramref name="max"/>，<paramref name="max"/> ≤ 0 回空字串；null 照樣回 null。
    /// </summary>
    [return: NotNullIfNotNull(nameof(s))]
    public static string? Cut(string? s, int max, string? ellipsis = null)
    {
        if (s is null) return null;
        if (max <= 0) return "";
        if (s.Length <= max) return s;
        var tail = ellipsis ?? "";
        if (tail.Length >= max) return Prefix(tail, max);
        return Prefix(s, max - tail.Length) + tail;   // max > tail.Length ≥ 0，不會溢位
    }

    /// <summary>前 <paramref name="n"/> 個 UTF-16 字元（n ≥ 0），不留下落單的高位代理字元。</summary>
    private static string Prefix(string s, int n)
    {
        if (s.Length <= n) return s;
        if (n > 0 && char.IsHighSurrogate(s[n - 1])) n--;
        return s[..n];
    }
}
