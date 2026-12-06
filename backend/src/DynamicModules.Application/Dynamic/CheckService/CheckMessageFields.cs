using System.Text.RegularExpressions;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.CheckService;

/// <summary>
/// 檢查訊息的欄位佔位（s2g5 D-107）：<c>{f:&lt;欄位&gt;}</c> 換成違規組來源列的欄位值（例：哪一列）。
/// 資料庫裡寫欄位 Id，積木包裡寫檢查模組的欄位代號（新增比對的訊息寫限定欄位名）；兩邊由 <see cref="Map"/> 互換。
/// </summary>
public static partial class CheckMessageFields
{
    [GeneratedRegex(@"\{f:([A-Za-z0-9_\-./]+)\}")]
    public static partial Regex Token();

    /// <summary>訊息各語系出現的欄位佔位（原文）。</summary>
    public static IEnumerable<string> Tokens(I18nText message) =>
        message.Values.Values.SelectMany(text => Token().Matches(text).Select(m => m.Groups[1].Value)).Distinct();

    /// <summary>把每個佔位換成 map 的結果；map 回 null 時整份回 null（引用不到的欄位）。</summary>
    public static I18nText? Map(I18nText message, Func<string, string?> map)
    {
        var failed = false;
        var result = new I18nText();
        foreach (var (locale, text) in message.Values)
            result.Set(locale, Token().Replace(text, m =>
            {
                var mapped = map(m.Groups[1].Value);
                failed |= mapped is null;
                return mapped is null ? m.Value : $"{{f:{mapped}}}";
            }));
        return failed ? null : result;
    }
}
