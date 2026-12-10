using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Dynamic.WorkCalendarService;
using DynamicModules.Domain.Calendars;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.DemoService;

/// <summary>
/// 工作日曆的 Demo 資料（HRM 設計 §6、§21 hr0 列）：夜班 20:00–05:00（跨午夜）、停用的「週六半天班」（停用示範），
/// 今年與明年的放假與補班例外日。和其他平台設定一樣走一般指令（系統管理員身分），驗證與稽核照常；
/// 同代號的班別或同一天已有例外日就略過，不蓋掉客戶自己的設定。任何一步失敗就回 Failed，由外層回滾。
/// </summary>
public static class DemoWorkCalendar
{
    private const string Admin = "admin";

    public const string NightCode = "night", HalfDayCode = "saturday-half";

    /// <summary>除夕（農曆，每年不同）；表外的年份不建春節與補班。</summary>
    private static readonly Dictionary<int, DateOnly> LunarNewYearsEve = new()
    {
        [2025] = new(2025, 1, 28), [2026] = new(2026, 2, 16), [2027] = new(2027, 2, 5), [2028] = new(2028, 1, 25), [2029] = new(2029, 2, 12),
    };

    /// <summary>某年的例外日：固定日期的國定假日、除夕起四天春節，以及春節前一週的週六補班。</summary>
    public static IReadOnlyList<(DateOnly Date, string Kind, I18nText Name)> DaysOf(int year)
    {
        var days = new List<(DateOnly, string, I18nText)>
        {
            (new(year, 1, 1), CalendarDayKinds.Holiday, DemoText.Of("元旦", "New Year's Day", "วันขึ้นปีใหม่", "Tết Dương lịch")),
            (new(year, 2, 28), CalendarDayKinds.Holiday, DemoText.Of("和平紀念日", "Peace Memorial Day", "วันรำลึกสันติภาพ", "Ngày Tưởng niệm Hòa bình")),
            (new(year, 4, 4), CalendarDayKinds.Holiday, DemoText.Of("兒童節", "Children's Day", "วันเด็ก", "Ngày Thiếu nhi")),
            (new(year, 5, 1), CalendarDayKinds.Holiday, DemoText.Of("勞動節", "Labor Day", "วันแรงงาน", "Ngày Quốc tế Lao động")),
            (new(year, 10, 10), CalendarDayKinds.Holiday, DemoText.Of("國慶日", "National Day", "วันชาติ", "Quốc khánh")),
        };
        if (LunarNewYearsEve.TryGetValue(year, out var eve))
        {
            for (var i = 0; i < 4; i++)
                days.Add((eve.AddDays(i), CalendarDayKinds.Holiday, DemoText.Of("春節", "Lunar New Year", "ตรุษจีน", "Tết Nguyên đán")));
            var makeUp = eve.AddDays(-7);
            while (makeUp.DayOfWeek != DayOfWeek.Saturday) makeUp = makeUp.AddDays(-1);
            days.Add((makeUp, CalendarDayKinds.Workday, DemoText.Of("春節補班", "Make-up workday", "วันทำงานชดเชย", "Ngày làm bù")));
        }
        return days;
    }

    private static WorkScheduleInput Night() => new(NightCode, DemoText.Of("夜班", "Night shift", "กะกลางคืน", "Ca đêm"), "20:00", "05:00",
        [new WorkBreakInput("00:00", "01:00")], ["work", "work", "work", "work", "work", "rest", "off"], IsDefault: false, Active: true, SortOrder: 1);

    private static WorkScheduleInput HalfDay() => new(HalfDayCode, DemoText.Of("週六半天班", "Saturday half day", "ครึ่งวันวันเสาร์", "Nửa ngày thứ Bảy"),
        "08:00", "12:00", [], ["rest", "rest", "rest", "rest", "rest", "work", "off"], IsDefault: false, Active: false, SortOrder: 2);

    public static async Task<ServiceResult?> ApplyAsync(DemoContext demo, CancellationToken ct)
    {
        using var _ = ActingScope.Begin(Admin, demo.Today.ToDateTime(new TimeOnly(9, 0)));
        var read = await demo.Sender.Send(new GetWorkCalendarRequest(null, null), ct);
        if (!read.IsSuccess) return Failed(read);
        var current = (WorkCalendarResponse)read.Data!;
        foreach (var input in new[] { Night(), HalfDay() })
            if (current.Schedules.All(s => s.Code != input.Code)
                && await demo.Sender.Send(new CreateWorkScheduleRequest(input), ct) is { IsSuccess: false } created)
                return Failed(created);
        var taken = current.Days.Select(d => d.Date).ToHashSet();
        foreach (var (date, kind, name) in DaysOf(demo.Today.Year).Concat(DaysOf(demo.Today.Year + 1)))
            if (!taken.Contains(date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture))
                && await demo.Sender.Send(new SetCalendarDayRequest(date, kind, name), ct) is { IsSuccess: false } set)
                return Failed(set);
        return null;
    }

    private static ServiceResult Failed(ServiceResult r) => ServiceResult.Invalid(new Dictionary<string, string[]>
    {
        ["demo"] = [$"工作日曆：{r.Message ?? string.Join("；", r.Errors.SelectMany(e => e.Value.Select(v => $"{e.Key}: {v}")))}"]
    });
}
