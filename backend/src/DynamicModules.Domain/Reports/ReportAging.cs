using System.Globalization;

namespace DynamicModules.Domain.Reports;

/// <summary>
/// 依日期距基準日分段（s3c K-06，帳齡）：分組或欄分組的 Bucket 寫 <see cref="Bucket"/>，分段界線 AgeBreaks 是遞增的正整數天數（報表設定，不寫死）。
/// 天數＝基準日 − 日期：不大於 0 是第 0 段（未到期），1～第一個界線是第 1 段……超過最後一個界線是最後一段。
/// 分組鍵是 "age|00"、"age|01"…，兩位數補零，字串排序就是段的順序；標籤由呼叫端依段的起訖組成。
/// </summary>
public static class ReportAging
{
    public const string Bucket = "age";

    /// <summary>界線個數與天數的上限（技術限制，防病態定義）。</summary>
    public const int MaxBreaks = 10, MaxDays = 3650;

    private const string KeyPrefix = "age|", EncodedPrefix = "age:";

    /// <summary>界線不合法時回錯誤文字：1～<see cref="MaxBreaks"/> 個、每個 1～<see cref="MaxDays"/>、嚴格遞增。</summary>
    public static string? Validate(IReadOnlyList<int>? breaks)
    {
        if (breaks is not { Count: > 0 } || breaks.Count > MaxBreaks)
            return $"帳齡分段要有 1 到 {MaxBreaks} 個界線";
        for (var i = 0; i < breaks.Count; i++)
            if (breaks[i] < 1 || breaks[i] > MaxDays || i > 0 && breaks[i] <= breaks[i - 1])
                return $"帳齡分段的界線要是 1 到 {MaxDays} 之間、由小到大不重複的天數";
        return null;
    }

    /// <summary>落在第幾段（0 是未到期）。</summary>
    public static int IndexOf(DateOnly date, DateOnly basis, IReadOnlyList<int> breaks)
    {
        var days = basis.DayNumber - date.DayNumber;
        if (days <= 0) return 0;
        for (var i = 0; i < breaks.Count; i++)
            if (days <= breaks[i]) return i + 1;
        return breaks.Count + 1;
    }

    public static string Key(int index) => KeyPrefix + index.ToString("00", CultureInfo.InvariantCulture);

    public static bool TryParseKey(string key, out int index)
    {
        index = 0;
        return key.StartsWith(KeyPrefix, StringComparison.Ordinal)
               && int.TryParse(key.AsSpan(KeyPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out index);
    }

    /// <summary>
    /// 第 <paramref name="index"/> 段的天數起訖：第 0 段 (null, 0)（未到期）；中間各段 (上一個界線 + 1, 本界線)；最後一段 (最後界線, null)，表示「超過」。
    /// </summary>
    public static (int? From, int? To) Range(int index, IReadOnlyList<int> breaks) =>
        index <= 0 ? (null, 0)
        : index > breaks.Count ? (breaks[^1], null)
        : (index == 1 ? 1 : breaks[index - 2] + 1, breaks[index - 1]);

    /// <summary>執行時把界線併進分桶字串（「age:30,60,90」），分桶表的值仍是一個字串。</summary>
    public static string Encode(IReadOnlyList<int> breaks) =>
        EncodedPrefix + string.Join(",", breaks.Select(b => b.ToString(CultureInfo.InvariantCulture)));

    public static bool TryDecode(string bucket, out IReadOnlyList<int> breaks)
    {
        breaks = [];
        if (!bucket.StartsWith(EncodedPrefix, StringComparison.Ordinal)) return false;
        var list = new List<int>();
        foreach (var part in bucket[EncodedPrefix.Length..].Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return false;
            list.Add(n);
        }
        if (Validate(list) is not null) return false;
        breaks = list;
        return true;
    }
}
