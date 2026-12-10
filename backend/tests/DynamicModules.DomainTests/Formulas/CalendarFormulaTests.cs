using System.Text.Json;
using DynamicModules.Domain.Calendars;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Formulas;
using DynamicModules.Domain.ValueObjects;
using Xunit;
using static DynamicModules.DomainTests.Formulas.FormulaTestKit;

namespace DynamicModules.DomainTests.Formulas;

/// <summary>日曆與日期公式函數（HRM 設計 §6.3，驗收 T-HR01～T-HR03）。</summary>
public class CalendarFormulaTests
{
    private static readonly string[] Weekdays = ["work", "work", "work", "work", "work", "rest", "off"];

    public static readonly WorkScheduleSpec Day = new(1, "day", new TimeOnly(9, 0), new TimeOnly(18, 0),
        [new WorkBreak(new TimeOnly(12, 0), new TimeOnly(13, 0))], Weekdays);

    public static readonly WorkScheduleSpec Night = new(2, "night", new TimeOnly(20, 0), new TimeOnly(5, 0),
        [new WorkBreak(new TimeOnly(0, 0), new TimeOnly(1, 0))], Weekdays);

    /// <summary>T-HR01 前置：12/25（四）放假、12/27（六）補班。</summary>
    public static WorkCalendar Calendar() => new([Day, Night], Day.Id, new Dictionary<DateOnly, string>
    {
        [new DateOnly(2025, 12, 25)] = CalendarDayKinds.Holiday,
        [new DateOnly(2025, 12, 27)] = CalendarDayKinds.Workday,
    });

    /// <summary>1、2 日期；3、4 日期時間；5 數字。</summary>
    private static Module M() => Mod(Fld(1, FieldType.Date), Fld(2, FieldType.Date), Fld(3, FieldType.DateTime), Fld(4, FieldType.DateTime),
        Fld(5, FieldType.Decimal));

    private static FormulaEnv Env => new(new DateOnly(2026, 1, 1), Calendar(), TimeSpan.FromHours(8));

    private static (JsonElement? Value, string? Issue) Run(string expr, params (long id, string json)[] values)
    {
        var m = M();
        var p = FormulaParser.Parse(expr, m);
        Assert.Null(p.Error);
        return FormulaEvaluator.EvaluateWithIssue(p.Node!, m, Values(values), Env, null);
    }

    private static decimal Num(string expr, params (long id, string json)[] values) => Run(expr, values).Value!.Value.GetDecimal();

    private static string? ParseError(string expr) => FormulaParser.Parse(expr, M()).Error;

    // ---- T-HR01 ----

    [Fact]
    public void T_HR01_Workdays_counts_exceptions() =>
        Assert.Equal(5m, Num("WORKDAYS({1}, {2})", (1, "\"2025-12-22\""), (2, "\"2025-12-28\"")));

    [Fact]
    public void T_HR01_Workhours_skips_breaks_and_holidays() =>
        Assert.Equal(4m, Num("WORKHOURS({3}, {4})", (3, "\"2025-12-24T16:00:00+08:00\""), (4, "\"2025-12-26T11:00:00+08:00\"")));

    [Fact]
    public void Workhours_converts_other_offsets_to_business_time() =>
        // 08:00Z ＝ 16:00 +08:00
        Assert.Equal(4m, Num("WORKHOURS({3}, {4})", (3, "\"2025-12-24T08:00:00Z\""), (4, "\"2025-12-26T11:00:00+08:00\"")));

    [Fact]
    public void Workhours_reversed_is_negative() =>
        Assert.Equal(-4m, Num("WORKHOURS({4}, {3})", (3, "\"2025-12-24T16:00:00+08:00\""), (4, "\"2025-12-26T11:00:00+08:00\"")));

    [Fact]
    public void Workhours_two_decimals() =>
        Assert.Equal(0.33m, Num("WORKHOURS({3}, {4})", (3, "\"2025-12-22T09:00:00+08:00\""), (4, "\"2025-12-22T09:20:00+08:00\"")));

    // ---- T-HR02 ----

    [Fact]
    public void T_HR02_Night_shift_workhours() =>
        Assert.Equal(4m, Num("WORKHOURS({3}, {4}, \"night\")", (3, "\"2026-01-06T22:00:00+08:00\""), (4, "\"2026-01-07T03:00:00+08:00\"")));

    [Fact]
    public void T_HR02_Night_shift_end_is_next_day()
    {
        Assert.Equal((new DateTime(2026, 1, 6, 20, 0, 0), new DateTime(2026, 1, 7, 5, 0, 0)), Calendar().Shift(new DateOnly(2026, 1, 6), Night));
        // SHIFTEND 是日期時間，公式欄位的結果只到日期；用分鐘差驗它落在 1/7 05:00
        Assert.Equal(300m, Num("MINUTESBETWEEN({3}, SHIFTEND({1}, \"night\"))", (1, "\"2026-01-06\""), (3, "\"2026-01-07T00:00:00+08:00\"")));
    }

    [Fact]
    public void Shiftstart_and_shifthours()
    {
        Assert.Equal(-30m, Num("MINUTESBETWEEN({3}, SHIFTSTART({1}))", (1, "\"2026-01-06\""), (3, "\"2026-01-06T09:30:00+08:00\"")));
        Assert.Equal(8m, Num("SHIFTHOURS()"));
        Assert.Equal(8m, Num("SHIFTHOURS(\"night\")"));
    }

    [Fact]
    public void Shift_on_a_day_off_is_empty() =>
        Assert.Null(Run("MINUTESBETWEEN({3}, SHIFTSTART({1}))", (1, "\"2025-12-25\""), (3, "\"2025-12-25T09:30:00+08:00\"")).Value);

    // ---- T-HR03 ----

    [Theory]
    [InlineData("2026-03-15", "2027-03-14", 11)]
    [InlineData("2026-03-15", "2027-03-15", 12)]
    [InlineData("2027-01-31", "2027-02-28", 1)]
    [InlineData("2027-03-15", "2026-03-15", -12)]
    public void T_HR03_Monthsbetween(string d1, string d2, int expected) =>
        Assert.Equal(expected, Num("MONTHSBETWEEN({1}, {2})", (1, $"\"{d1}\""), (2, $"\"{d2}\"")));

    [Fact]
    public void T_HR03_Addmonths_month_end()
    {
        var m = Mod(Fld(1, FieldType.Date));
        var p = FormulaParser.Parse("ADDMONTHS({1}, 1)", m);
        Assert.Null(p.Error);
        Assert.Equal(FormulaValueType.Date, p.Type);
        Assert.Equal("2027-02-28", FormulaEvaluator.Evaluate(p.Node!, m, Values((1, "\"2027-01-31\"")), Env, null)!.Value.GetString());
    }

    [Fact]
    public void T_HR03_Ceiling() => Assert.Equal(2.5m, Num("CEILING(2.2, 0.5)"));

    [Fact]
    public void Ceiling_with_non_positive_unit_is_empty() => Assert.Null(Run("CEILING(2.2, {5})", (5, "0")).Value);

    [Fact]
    public void Year_month() =>
        Assert.Equal(202603m, Num("YEAR({1}) * 100 + MONTH({1})", (1, "\"2026-03-15\"")));

    [Fact]
    public void Year_of_datetime_uses_date_part() =>
        Assert.Equal(2026m, Num("YEAR({3})", (3, "\"2026-12-31T23:30:00+08:00\"")));

    // ---- 其他函數 ----

    [Theory]
    [InlineData("2025-12-25", 1)]   // 例外日放假
    [InlineData("2025-12-27", 2)]   // 補班
    [InlineData("2025-12-28", 1)]   // 週日
    public void Isworkday_in_if(string d, int expected) =>
        Assert.Equal(expected, Num("IF(ISWORKDAY({1}), 2, 1)", (1, $"\"{d}\"")));

    [Theory]
    [InlineData("2025-12-25", "holiday")]
    [InlineData("2025-12-27", "work")]
    [InlineData("2025-12-20", "rest")]
    [InlineData("2025-12-28", "off")]
    public void Daykind(string d, string kind) =>
        Assert.Equal(1m, Num($"IF(DAYKIND({{1}}) = \"{kind}\", 1, 0)", (1, $"\"{d}\"")));

    [Fact]
    public void Addminutes_crosses_midnight() =>
        Assert.Equal(60m, Num("MINUTESBETWEEN({3}, ADDMINUTES({3}, 60))", (3, "\"2026-12-08T23:30:00+08:00\"")));

    [Fact]
    public void Range_longer_than_366_days_is_empty_with_issue()
    {
        var (value, issue) = Run("WORKDAYS({1}, {2})", (1, "\"2025-01-01\""), (2, "\"2026-01-03\""));
        Assert.Null(value);
        Assert.Equal(FormulaIssues.RangeTooLong, issue);
        Assert.Null(Run("WORKDAYS({1}, {2})", (1, "\"2025-01-01\""), (2, "\"2026-01-02\"")).Issue);
    }

    [Fact]
    public void Schedule_codes_are_collected_from_calendar_calls_only()
    {
        const string expr = "IF(DAYKIND(TODAY(), \"night\") = \"holiday\", SHIFTHOURS((\"day\")), WORKDAYS(TODAY(), TODAY()))";
        Assert.Null(FormulaParser.Parse(expr, M()).Error);
        Assert.Equal(new[] { "day", "night" }, FormulaParser.ScheduleCodes(expr)!.Order());
        Assert.Empty(FormulaParser.ScheduleCodes("SHIFTHOURS() + 1")!);
        Assert.Empty(FormulaParser.ScheduleCodes("IF(DAYKIND(TODAY()) = \"night\", 1, 0)")!);   // 比較裡的文字不是班別參數
        Assert.Equal(new[] { "x" }, FormulaParser.ScheduleCodes("WORKHOURS({1}, IF(ISWORKDAY({2}, \"x\"), {2}, {1}))")!);
        Assert.Null(FormulaParser.ScheduleCodes("SHIFTHOURS(\"night)"));   // 切不出 token：交給呼叫端保守處理
    }

    [Fact]
    public void Unknown_schedule_code_is_empty() =>
        Assert.Null(Run("SHIFTHOURS(\"nope\")").Value);

    [Fact]
    public void Without_calendar_calendar_functions_are_empty()
    {
        var m = M();
        var p = FormulaParser.Parse("WORKDAYS({1}, {2})", m);
        Assert.Null(FormulaEvaluator.Evaluate(p.Node!, m, Values((1, "\"2025-12-22\""), (2, "\"2025-12-28\"")), new DateOnly(2026, 1, 1)));
    }

    [Fact]
    public void Schedule_reference_field_is_resolved_by_id()
    {
        var m = Mod(Fld(1, FieldType.Date), Fld(2, FieldType.Date),
            Fld(9, FieldType.Reference, new FieldConfig { RefTarget = new ReferenceTarget(ReferenceTarget.EntityKind, WorkCalendarRefs.ScheduleEntityKey) }));
        var p = FormulaParser.Parse("WORKDAYS({1}, {2}, {9})", m);
        Assert.Null(p.Error);
        var v = FormulaEvaluator.Evaluate(p.Node!, m, Values((1, "\"2025-12-22\""), (2, "\"2025-12-28\""), (9, "\"2\"")), Env, null);
        Assert.Equal(5m, v!.Value.GetDecimal());
    }

    // ---- 邊界（審查 r2 #8，預期寫在設計 §6.5）----

    [Fact]
    public void Add_work_time_starting_inside_a_break_counts_from_the_break_end() =>
        // 週一 12:30 在午休裡：13:00 起算 1 小時
        Assert.Equal(new DateTime(2025, 12, 22, 14, 0, 0), Calendar().AddWorkTime(new DateTime(2025, 12, 22, 12, 30, 0), TimeSpan.FromHours(1), Day));

    [Fact]
    public void Add_work_time_without_any_workday_is_null()
    {
        var never = Day with { Id = 3, Code = "never", WeekPattern = ["off", "off", "off", "off", "off", "rest", "off"] };
        Assert.Null(new WorkCalendar([never], never.Id, new Dictionary<DateOnly, string>()).AddWorkTime(new DateTime(2025, 12, 22, 9, 0, 0), TimeSpan.FromHours(8), never));
    }

    [Fact]
    public void Overnight_shift_belongs_to_the_day_it_starts()
    {
        // 12/24（三）20:00 的夜班跨進 12/25 放假日仍照算；12/25 本身不上班，晚上沒有班
        Assert.Equal(8m, Num("WORKHOURS({3}, {4}, \"night\")", (3, "\"2025-12-24T18:00:00+08:00\""), (4, "\"2025-12-26T06:00:00+08:00\"")));
        // 12/27（六）補班：夜班延伸到 12/28（日，例假）05:00 也照算
        Assert.Equal(8m, Num("WORKHOURS({3}, {4}, \"night\")", (3, "\"2025-12-27T19:00:00+08:00\""), (4, "\"2025-12-28T06:00:00+08:00\"")));
        Assert.Null(Run("MINUTESBETWEEN({3}, SHIFTSTART({1}, \"night\"))", (1, "\"2025-12-25\""), (3, "\"2025-12-25T00:00:00+08:00\"")).Value);
        Assert.Equal(1200m, Num("MINUTESBETWEEN({3}, SHIFTSTART({1}, \"night\"))", (1, "\"2025-12-27\""), (3, "\"2025-12-27T00:00:00+08:00\"")));
    }

    /// <summary>
    /// 審查 r2 #7：班別參照欄位空白（沒值、null、空字串）用公司預設班別（設計 §6.3「省略或空白用公司預設」）；
    /// 指到不存在的班別仍是空值。日班 09:00 上班＝540 分，夜班 20:00＝1200 分。
    /// </summary>
    [Theory]
    [InlineData("\"2\"", 1200)]
    [InlineData(null, 540)]
    [InlineData("null", 540)]
    [InlineData("\"\"", 540)]
    [InlineData("\"99\"", null)]
    public void Blank_schedule_reference_uses_the_default_schedule(string? json, int? minutes)
    {
        var m = Mod(Fld(1, FieldType.Date), Fld(3, FieldType.DateTime),
            Fld(9, FieldType.Reference, new FieldConfig { RefTarget = new ReferenceTarget(ReferenceTarget.EntityKind, WorkCalendarRefs.ScheduleEntityKey) }));
        var p = FormulaParser.Parse("MINUTESBETWEEN({3}, SHIFTSTART({1}, {9}))", m);
        Assert.Null(p.Error);
        (long, string)[] values = json is null
            ? [(1, "\"2025-12-22\""), (3, "\"2025-12-22T00:00:00+08:00\"")]
            : [(1, "\"2025-12-22\""), (3, "\"2025-12-22T00:00:00+08:00\""), (9, json)];
        var v = FormulaEvaluator.Evaluate(p.Node!, m, Values(values), Env, null);
        Assert.Equal(minutes, v is { } x ? (int?)x.GetDecimal() : null);
    }

    [Theory]
    [InlineData("WORKHOURS({1}, {2})", "WORKHOURS 的參數必須是日期時間")]
    [InlineData("WORKDAYS({1})", "WORKDAYS 的參數數量不正確")]
    [InlineData("WORKDAYS({1}, {2}, 5)", "WORKDAYS 的班別必須是班別代號或指向班別的參照欄位")]
    [InlineData("ADDMINUTES({1}, 5)", "ADDMINUTES 的參數必須是日期時間")]
    [InlineData("{3}", "日期時間不能當公式結果，請用 MINUTESBETWEEN 或 WORKHOURS 換成數字")]
    [InlineData("DAYKIND({1})", "文字只能用在 IF 條件的比較")]
    [InlineData("ISWORKDAY({1})", "比較只能用在 IF 裡")]
    [InlineData("IF(DAYKIND({1}) > \"a\", 1, 0)", "文字只能比較等於或不等於")]
    [InlineData("\"a\" + 1", "文字只能用在 IF 條件的比較")]
    [InlineData("IF(\"a = 1, 1, 0)", "語法錯誤")]
    [InlineData("CEILING({1}, 1)", "CEILING 的參數必須是數字")]
    public void Parse_errors(string expr, string error) => Assert.Equal(error, ParseError(expr));
}
