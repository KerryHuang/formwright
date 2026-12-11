using System.Text;

namespace DynamicModules.Domain.Formulas;

/// <summary>
/// 公式文字裡 <c>{…}</c> 引用的唯一掃描與替換點（欄位 Id、範本代號、積木包的「模組.欄位」都是）：
/// 引號內的文字常值（<c>"…"</c>，不支援跳脫，和 <see cref="FormulaParser"/> 相同）不參與，裡面的大括號原樣保留；
/// 沒有收尾的引號之後都當文字。大括號不巢狀：<c>{a{b}</c> 只算 <c>{b}</c>，和原本 <c>\{([^{}]*)\}</c> 的判定相同。
/// </summary>
public static class FormulaReferences
{
    /// <summary>引號外每個 <c>{…}</c> 的內容（不含大括號），依出現順序。</summary>
    public static IEnumerable<string> Tokens(string? expr)
    {
        foreach (var (start, end) in Spans(expr ?? "")) yield return expr![(start + 1)..end];
    }

    /// <summary>引號外、內容全是數字的引用（欄位 Id）。</summary>
    public static IEnumerable<long> FieldIds(string? expr) =>
        Tokens(expr).Where(IsId).Select(t => long.Parse(t, System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>把引號外每個 <c>{…}</c> 的內容換成 <paramref name="map"/> 的結果（不含大括號）；回 null 表示原樣保留。</summary>
    public static string Replace(string? expr, Func<string, string?> map)
    {
        var s = expr ?? "";
        var sb = new StringBuilder(s.Length);
        var at = 0;
        foreach (var (start, end) in Spans(s))
        {
            sb.Append(s, at, start - at);
            var inner = s[(start + 1)..end];
            sb.Append('{').Append(map(inner) ?? inner).Append('}');
            at = end + 1;
        }
        return sb.Append(s, at, s.Length - at).ToString();
    }

    public static bool IsId(string token) => token.Length > 0 && token.All(char.IsAsciiDigit);

    /// <summary>明細公式引用表頭欄位的前綴（<c>{$parent.x}</c>，s3c K-03）；x 在資料庫是欄位 Id，在套件與範本是欄位代號。</summary>
    public const string ParentPrefix = "$parent.";

    /// <summary>引用是否為 <c>$parent.x</c>（x 不空、不含點與空白）。</summary>
    public static bool IsParent(string token) =>
        token.StartsWith(ParentPrefix, StringComparison.Ordinal) && token.Length > ParentPrefix.Length
        && !token.AsSpan(ParentPrefix.Length).ContainsAny(". \t");

    /// <summary><c>$parent.&lt;Id&gt;</c> 的表頭欄位 Id；不是這種寫法回 null。</summary>
    public static long? ParentIdOf(string token) =>
        IsParent(token) && IsId(token[ParentPrefix.Length..])
            ? long.Parse(token.AsSpan(ParentPrefix.Length), System.Globalization.CultureInfo.InvariantCulture) : null;

    /// <summary>引號外以 <c>{$parent.&lt;Id&gt;}</c> 引用的表頭欄位 Id。</summary>
    public static IEnumerable<long> ParentFieldIds(string? expr) =>
        Tokens(expr).Select(ParentIdOf).OfType<long>();

    /// <summary>公式是否引用表頭（任何 <c>$parent.</c> 寫法）。</summary>
    public static bool HasParent(string? expr) => Tokens(expr).Any(IsParent);

    /// <summary>積木包的「模組.欄位」引用：剛好一個點、兩邊不空、沒有空白。</summary>
    public static bool IsQualified(string token) =>
        !IsParent(token) && token.Split('.') is [{ Length: > 0 } m, { Length: > 0 } f] && !m.Any(char.IsWhiteSpace) && !f.Any(char.IsWhiteSpace);

    /// <summary>引號外每個引用的（左大括號位置、右大括號位置）。</summary>
    private static IEnumerable<(int Start, int End)> Spans(string s)
    {
        var i = 0;
        while (i < s.Length)
        {
            var c = s[i];
            if (c == '"')
            {
                var close = s.IndexOf('"', i + 1);
                if (close < 0) yield break;
                i = close + 1;
            }
            else if (c == '{')
            {
                var j = i + 1;
                while (j < s.Length && s[j] is not ('{' or '}' or '"')) j++;
                if (j < s.Length && s[j] == '}') { yield return (i, j); i = j + 1; }
                else i = j;   // 碰到另一個 { 或引號：從那裡重新判斷
            }
            else i++;
        }
    }
}
