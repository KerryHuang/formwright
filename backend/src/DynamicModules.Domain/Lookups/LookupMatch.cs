using System.Globalization;
using System.Text.Json;

namespace DynamicModules.Domain.Lookups;

/// <summary>查表的一列候選：Date 是日期條件欄位的值，Value 是要取的值。</summary>
public record LookupRow(long Id, DateOnly? Date, DateTime ModifiedTime, JsonElement? Value);

/// <summary>Ambiguous：沒有日期條件卻有多列符合（取 Id 最小的一列；唯一性由套件的檢查保證）。</summary>
public record LookupPick(LookupRow? Row, bool Ambiguous);

public static class LookupMatch
{
    /// <summary>有 <paramref name="onOrBefore"/> 時取日期不晚於它的最新一列，同日取最後修改；沒有時取 Id 最小的一列。</summary>
    public static LookupPick Pick(IReadOnlyList<LookupRow> rows, DateOnly? onOrBefore)
    {
        if (onOrBefore is not { } limit)
            return new LookupPick(rows.OrderBy(r => r.Id).FirstOrDefault(), rows.Count > 1);
        return new LookupPick(
            rows.Where(r => r.Date is { } d && d <= limit)
                .OrderByDescending(r => r.Date).ThenByDescending(r => r.ModifiedTime).ThenByDescending(r => r.Id).FirstOrDefault(),
            false);
    }

    /// <summary>條件比對用的正規形式：空值回 null；數字去掉多餘的零，參照存成數字或字串都一樣。</summary>
    public static string? KeyOf(JsonElement? value) => value is not { } v ? null : v.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.String => string.IsNullOrEmpty(v.GetString()) ? null : v.GetString(),
        JsonValueKind.Number => v.GetDecimal().ToString("G29", CultureInfo.InvariantCulture),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => v.GetRawText()
    };
}
