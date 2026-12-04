using System.Diagnostics.CodeAnalysis;

namespace DynamicModules.Domain.Text;

/// <summary>全系統唯一的截字函式（#228）。</summary>
public static class TextCut
{
    /// <summary>
    /// 截到最多 <paramref name="max"/> 個 UTF-16 字元，不留下落單的高位代理字元（emoji 落在邊界就整個不要）。
    /// 給了 <paramref name="ellipsis"/> 時，只在真的截斷時補在結尾，總長仍不超過 <paramref name="max"/>。null 照樣回 null。
    /// </summary>
    [return: NotNullIfNotNull(nameof(s))]
    public static string? Cut(string? s, int max, string? ellipsis = null)
    {
        if (s is null || s.Length <= max) return s;
        var keep = Math.Max(0, max - (ellipsis?.Length ?? 0));
        if (keep > 0 && char.IsHighSurrogate(s[keep - 1])) keep--;
        return s[..keep] + ellipsis;
    }
}
