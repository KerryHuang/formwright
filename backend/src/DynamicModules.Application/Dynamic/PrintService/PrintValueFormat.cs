using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Dynamic.Display;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.PrintService;

/// <summary>
/// 列印的欄位值格式：數字照畫面的規則（金額有千分位並依欄位小數位數補零，位數來自其他欄位的（例如單據幣別的金額位數）用解析後的位數；數字公式、彙總有千分位（#531），直接取位數的照金額位數補零（#532）；數量等一般數字不補多餘的零，例如 10 不是 10.00），
/// 其他型別沿用 <see cref="FieldDisplay"/>。匯出與歷程不走這裡，它們要固定小數位數，方便對帳與再匯入。
/// </summary>
internal static class PrintValueFormat
{
    private static readonly decimal TrimZeros = 1.000000000000000000000000000m;

    public static string Format(
        Field field, JsonElement? value, FieldDisplayContext display, ReferenceInfo? reference, IReadOnlyDictionary<string, string> userNames,
        int? scaleOverride = null)
    {
        if (value is { ValueKind: JsonValueKind.Number } v && NumberText(field, v.GetDecimal(), scaleOverride) is { } text) return text;
        return FieldDisplay.Format(field, value, display, reference, userNames);
    }

    private static string? NumberText(Field field, decimal n, int? scaleOverride) => field.Type switch
    {
        FieldType.Decimal when scaleOverride is { } pad && FieldDisplay.IsAmount(field) => Padded(n, pad, field.Config.Scale ?? 2),
        FieldType.Integer or FieldType.Decimal => Plain(n),
        FieldType.Currency => Money(n, scaleOverride ?? field.Config.Scale ?? 2),
        FieldType.Percent => Plain(n) + "%",
        FieldType.Formula or FieldType.Rollup => field.Config.ResultType switch
        {
            "currency" => Money(n, scaleOverride ?? field.Config.Scale ?? 2),
            "date" => null,
            _ => scaleOverride is { } pad && FieldDisplay.IsAmount(field) ? Padded(n, pad, field.Config.Scale ?? 2) : Grouped(n),
        },
        _ => null,
    };

    private static string Plain(decimal n) => (n / TrimZeros).ToString(CultureInfo.InvariantCulture);

    /// <summary>金額補零到這筆的位數，多的位數照留（#532）。</summary>
    private static string Padded(decimal n, int pad, int max) =>
        n.ToString("#,##0." + new string('0', pad) + new string('#', Math.Max(0, max - pad)), CultureInfo.InvariantCulture);

    private static string Grouped(decimal n) => n.ToString("#,##0.############################", CultureInfo.InvariantCulture);

    private static string Money(decimal n, int scale) => n.ToString("N" + scale, CultureInfo.InvariantCulture);
}
