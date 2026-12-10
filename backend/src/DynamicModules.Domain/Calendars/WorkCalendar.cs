namespace DynamicModules.Domain.Calendars;

/// <summary>日曆例外日的種類（HRM 設計 §6.1）：放假、補班（照班別時段上班）。</summary>
public static class CalendarDayKinds
{
    public const string Holiday = "holiday";
    public const string Workday = "workday";
    public static readonly IReadOnlyList<string> All = [Holiday, Workday];
}

/// <summary>班別的週型態：工作日、休息日、例假；公式 DAYKIND 另多回一種 holiday（例外日放假）。</summary>
public static class WeekDayKinds
{
    public const string Work = "work";
    public const string Rest = "rest";
    public const string Off = "off";
    public static readonly IReadOnlyList<string> All = [Work, Rest, Off];
}

/// <summary>班別當參照目標時的 entity 代號（HRM 設計 §7.1；提供者在 hr1a 接上，公式先認得這種參照欄位）。</summary>
public static class WorkCalendarRefs
{
    public const string ScheduleEntityKey = "workSchedule";
}

/// <summary>一段休息（牆上時間，可跨午夜）。</summary>
public sealed record WorkBreak(TimeOnly Start, TimeOnly End);

/// <summary>
/// 班別的計算用形狀。<see cref="WeekPattern"/> 依週一到週日排七個（<see cref="WeekDayKinds"/>）；
/// End ≤ Start 是跨午夜班（相等是 24 小時）；休息段落在班內，以距上班時間的位移判斷（夜班 00:00 的休息屬於隔天凌晨）。
/// </summary>
public sealed record WorkScheduleSpec(long Id, string Code, TimeOnly Start, TimeOnly End, IReadOnlyList<WorkBreak> Breaks, IReadOnlyList<string> WeekPattern)
{
    public TimeSpan Length => Span(Start, End);

    /// <summary>a 到 b 的牆上時間長度（b ≤ a 視為跨午夜）。</summary>
    public static TimeSpan Span(TimeOnly a, TimeOnly b)
    {
        var d = b.ToTimeSpan() - a.ToTimeSpan();
        return d <= TimeSpan.Zero ? d + TimeSpan.FromDays(1) : d;
    }

    /// <summary>休息段換成距上班時間的位移區間 [from, to)。</summary>
    public IEnumerable<(TimeSpan From, TimeSpan To)> BreakOffsets() =>
        Breaks.Select(b =>
        {
            var from = Offset(b.Start);
            return (from, from + Span(b.Start, b.End));
        });

    private TimeSpan Offset(TimeOnly t)
    {
        var d = t.ToTimeSpan() - Start.ToTimeSpan();
        return d < TimeSpan.Zero ? d + TimeSpan.FromDays(1) : d;
    }

    /// <summary>每日工時（扣休息）。</summary>
    public TimeSpan DailyWork => Length - BreakOffsets().Aggregate(TimeSpan.Zero, (s, b) => s + (b.To - b.From));

    public string PatternOf(DayOfWeek day) => WeekPattern[((int)day + 6) % 7];
}

/// <summary>
/// 工作日曆快照（HRM 設計 §6.3、T-05）：Application 層載入後交給公式求值與簽核期限計算；這裡只有純函式，不碰 IO。
/// 一天上不上班：先看例外日（全公司共用），再看班別的週型態。
/// </summary>
public sealed class WorkCalendar(IReadOnlyList<WorkScheduleSpec> schedules, long? defaultScheduleId, IReadOnlyDictionary<DateOnly, string> exceptions)
{
    /// <summary>WORKDAYS、WORKHOURS 的區間上限（技術限制，可寫死清單 §24）。</summary>
    public const int MaxRangeDays = 366;

    public static readonly WorkCalendar Empty = new([], null, new Dictionary<DateOnly, string>());

    public IReadOnlyList<WorkScheduleSpec> Schedules { get; } = schedules;

    public IReadOnlyDictionary<DateOnly, string> Exceptions { get; } = exceptions;

    public WorkScheduleSpec? Default => defaultScheduleId is { } id ? Schedules.FirstOrDefault(s => s.Id == id) : null;

    public WorkScheduleSpec? ById(long id) => Schedules.FirstOrDefault(s => s.Id == id);

    public WorkScheduleSpec? ByCode(string code) => Schedules.FirstOrDefault(s => string.Equals(s.Code, code, StringComparison.Ordinal));

    /// <summary>DAYKIND：例外日放假是 holiday、補班是 work，其餘照班別的週型態。</summary>
    public string DayKind(DateOnly date, WorkScheduleSpec schedule) =>
        Exceptions.TryGetValue(date, out var kind)
            ? kind == CalendarDayKinds.Holiday ? CalendarDayKinds.Holiday : WeekDayKinds.Work
            : schedule.PatternOf(date.DayOfWeek);

    public bool IsWorkday(DateOnly date, WorkScheduleSpec schedule) => DayKind(date, schedule) == WeekDayKinds.Work;

    /// <summary>該日的上下班時間；不上班的日子沒有班（null）。</summary>
    public (DateTime Start, DateTime End)? Shift(DateOnly date, WorkScheduleSpec schedule)
    {
        if (!IsWorkday(date, schedule)) return null;
        var start = date.ToDateTime(schedule.Start);
        return (start, start + schedule.Length);
    }

    /// <summary>該日班內的工作區段（扣休息），依時間排序。</summary>
    public IEnumerable<(DateTime From, DateTime To)> WorkIntervals(DateOnly date, WorkScheduleSpec schedule)
    {
        if (Shift(date, schedule) is not { } shift) yield break;
        var cursor = TimeSpan.Zero;
        foreach (var (from, to) in schedule.BreakOffsets().Where(b => b.From < schedule.Length).OrderBy(b => b.From))
        {
            if (from > cursor) yield return (shift.Start + cursor, shift.Start + from);
            if (to > cursor) cursor = to;
        }
        if (cursor < schedule.Length) yield return (shift.Start + cursor, shift.End);
    }

    /// <summary>d1 到 d2（含兩端）的工作日數；d2 早於 d1 回負數；超過區間上限回 null。</summary>
    public int? Workdays(DateOnly d1, DateOnly d2, WorkScheduleSpec schedule)
    {
        if (d2 < d1) return -Workdays(d2, d1, schedule);
        if (d2.DayNumber - d1.DayNumber > MaxRangeDays) return null;
        var n = 0;
        for (var d = d1; d <= d2; d = d.AddDays(1)) if (IsWorkday(d, schedule)) n++;
        return n;
    }

    /// <summary>t1 到 t2 之間落在工作區段內的時間；t2 早於 t1 回負值；超過區間上限回 null。</summary>
    public TimeSpan? WorkTime(DateTime t1, DateTime t2, WorkScheduleSpec schedule)
    {
        if (t2 < t1) return -WorkTime(t2, t1, schedule);
        var first = DateOnly.FromDateTime(t1);
        var last = DateOnly.FromDateTime(t2);
        if (last.DayNumber - first.DayNumber > MaxRangeDays) return null;
        var total = TimeSpan.Zero;
        // 前一天的跨午夜班可能延伸進 t1 當天
        for (var d = first.AddDays(-1); d <= last; d = d.AddDays(1))
            foreach (var (from, to) in WorkIntervals(d, schedule))
            {
                var a = from > t1 ? from : t1;
                var b = to < t2 ? to : t2;
                if (b > a) total += b - a;
            }
        return total;
    }

    /// <summary>AddWorkTime 往後找的天數上限（技術限制：終止保護；簽核時數上限 8760 小時以每週 40 小時算約 4.2 年）。</summary>
    public const int MaxSearchDays = 3660;

    /// <summary>
    /// 從 start 起加上 amount 的工作時間後的時間點（簽核期限依工作時數，HRM 設計 §6.4）。
    /// 搜尋最多 <see cref="MaxSearchDays"/> 天；找不到（例如班別沒有任何工作日）回 null，由呼叫端決定退路。
    /// </summary>
    public DateTime? AddWorkTime(DateTime start, TimeSpan amount, WorkScheduleSpec schedule)
    {
        var left = amount;
        if (left <= TimeSpan.Zero) return start;
        var first = DateOnly.FromDateTime(start);
        for (var d = first.AddDays(-1); d.DayNumber - first.DayNumber <= MaxSearchDays; d = d.AddDays(1))
            foreach (var (from, to) in WorkIntervals(d, schedule))
            {
                var a = from > start ? from : start;
                if (to <= a) continue;
                if (to - a >= left) return a + left;
                left -= to - a;
            }
        return null;
    }
}
