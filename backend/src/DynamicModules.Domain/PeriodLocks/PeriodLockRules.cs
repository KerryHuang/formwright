using System.Globalization;
using System.Text.Json;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;

namespace DynamicModules.Domain.PeriodLocks;

/// <summary>
/// 期間鎖定的判斷規則（s3b 設計 §4.3、D-01）：入口檢查、寫入後盾、鎖前檢查、整批重算共用這一份。純函式。
/// 可寫死清單（§17 第 1–3 點）：日期小於或等於鎖定日即鎖定（含當天）；空日期不鎖定；日期時間取營運時區的牆上日期。
/// </summary>
public static class PeriodLockRules
{
    /// <summary>依據欄位的日期在鎖定期間內。日期或鎖定日任一為空都不鎖定。</summary>
    public static bool IsLocked(DateOnly? date, DateOnly? through) => date is { } d && through is { } t && d <= t;

    /// <summary>依據欄位只能是日期或日期時間欄位（§4.8 完整性守衛）。</summary>
    public static bool IsDateField(Field field) => field.Type is FieldType.Date or FieldType.DateTime;

    /// <summary>
    /// 記錄值裡依據欄位的日期：日期欄位取 <c>yyyy-MM-dd</c>；日期時間欄位換成營運時區（<paramref name="businessOffset"/>）的牆上日期，
    /// 與索引存的牆上時間一致。沒有值、型別不是日期或格式錯誤時回 null（格式錯的值不會通過欄位驗證寫進資料庫）。
    /// </summary>
    public static DateOnly? DateOf(Field field, IReadOnlyDictionary<string, JsonElement?> values, TimeSpan businessOffset)
    {
        if (!values.TryGetValue(field.Key, out var raw) || raw is not { ValueKind: JsonValueKind.String } v) return null;
        var text = v.GetString()!;
        return field.Type switch
        {
            FieldType.Date => DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null,
            FieldType.DateTime => BusinessClock.TryParseWallClock(text, businessOffset, out var at) ? DateOnly.FromDateTime(at) : null,
            _ => null,
        };
    }

    /// <summary>
    /// 一筆寫入是否動到鎖定期間（§4.3 第 4 點）：修改前或修改後任一邊在鎖定期間就算。<paramref name="before"/> 為 null 表示新增。
    /// </summary>
    public static bool Touches(DateOnly? before, DateOnly? after, DateOnly? through, bool isNew) =>
        IsLocked(after, through) || (!isNew && IsLocked(before, through));

    /// <summary>某日所在月份的月底（鎖定對話框的預設值，§4.6）。</summary>
    public static DateOnly MonthEnd(DateOnly day) => new(day.Year, day.Month, DateTime.DaysInMonth(day.Year, day.Month));

    /// <summary>
    /// 鎖定對話框的預設鎖定日（§4.6 第 1 點）：沒鎖過是今天的上個月底；鎖過是目前鎖定日的下一個月底。
    /// 預設值晚於今天時回上個月底與目前鎖定日兩者較晚的（鎖定日不能晚於今天，§17 第 6 點）。
    /// </summary>
    public static DateOnly DefaultLockDate(DateOnly? current, DateOnly today)
    {
        var lastMonthEnd = MonthEnd(today.AddMonths(-1));
        if (current is not { } c) return lastMonthEnd;
        var next = MonthEnd(MonthEnd(c).AddDays(1));
        if (c < MonthEnd(c)) next = MonthEnd(c);
        return next <= today ? next : (lastMonthEnd > c ? lastMonthEnd : c);
    }
}
