using System.Text.Json;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.PeriodLocks;
using FluentAssertions;
using Xunit;

namespace DynamicModules.DomainTests.PeriodLocks;

/// <summary>期間鎖定的判斷規則（s3b 設計 §4.3、T-PL14）。</summary>
public class PeriodLockRulesTests
{
    private static readonly DateOnly Oct31 = new(2026, 10, 31);
    private static readonly TimeSpan Taipei = TimeSpan.FromHours(8);

    private static Field DateField(FieldType type) => new() { Id = 7, Key = "f_7", Type = type };

    private static Dictionary<string, JsonElement?> Values(string? raw) =>
        new() { ["f_7"] = raw is null ? null : JsonSerializer.SerializeToElement(raw) };

    [Fact]
    public void TPL14_IsLocked_EmptyDate_EqualToThrough_AndNoThrough()
    {
        PeriodLockRules.IsLocked(null, Oct31).Should().BeFalse("空日期不鎖定");
        PeriodLockRules.IsLocked(Oct31, Oct31).Should().BeTrue("含鎖定日當天");
        PeriodLockRules.IsLocked(new DateOnly(2026, 10, 1), Oct31).Should().BeTrue();
        PeriodLockRules.IsLocked(new DateOnly(2026, 11, 1), Oct31).Should().BeFalse();
        PeriodLockRules.IsLocked(Oct31, null).Should().BeFalse("鎖定日為空表示還沒鎖過");
    }

    [Fact]
    public void TPL14_DateTime_UsesBusinessWallDate()
    {
        var field = DateField(FieldType.DateTime);
        // 10/31 23:30（+08:00）是 10/31；11/1 00:10（+08:00）是 11/1
        PeriodLockRules.DateOf(field, Values("2026-10-31T23:30:00+08:00"), Taipei).Should().Be(Oct31);
        PeriodLockRules.IsLocked(PeriodLockRules.DateOf(field, Values("2026-10-31T23:30:00+08:00"), Taipei), Oct31).Should().BeTrue();
        PeriodLockRules.IsLocked(PeriodLockRules.DateOf(field, Values("2026-11-01T00:10:00+08:00"), Taipei), Oct31).Should().BeFalse();
        // 同一個時刻以 UTC 存（10/31 16:10Z ＝ 台北 11/1 00:10）也照營運時區判斷
        PeriodLockRules.DateOf(field, Values("2026-10-31T16:10:00Z"), Taipei).Should().Be(new DateOnly(2026, 11, 1));
    }

    [Fact]
    public void DateOf_DateField_AndMissingOrWrongValues()
    {
        var field = DateField(FieldType.Date);
        PeriodLockRules.DateOf(field, Values("2026-10-15"), Taipei).Should().Be(new DateOnly(2026, 10, 15));
        PeriodLockRules.DateOf(field, Values(null), Taipei).Should().BeNull();
        PeriodLockRules.DateOf(field, new Dictionary<string, JsonElement?>(), Taipei).Should().BeNull();
        PeriodLockRules.DateOf(DateField(FieldType.Text), Values("2026-10-15"), Taipei).Should().BeNull("不是日期欄位");
    }

    [Fact]
    public void Touches_EitherSideCounts_ButNewRecordsOnlyAfter()
    {
        var oct30 = new DateOnly(2026, 10, 30);
        var nov2 = new DateOnly(2026, 11, 2);
        PeriodLockRules.Touches(nov2, oct30, Oct31, isNew: false).Should().BeTrue("改進鎖定期間");
        PeriodLockRules.Touches(oct30, nov2, Oct31, isNew: false).Should().BeTrue("改出鎖定期間");
        PeriodLockRules.Touches(oct30, null, Oct31, isNew: false).Should().BeTrue("清空已鎖定記錄的日期");
        PeriodLockRules.Touches(null, nov2, Oct31, isNew: false).Should().BeFalse();
        PeriodLockRules.Touches(null, oct30, Oct31, isNew: true).Should().BeTrue();
    }

    [Theory]
    [InlineData(null, "2026-12-05", "2026-11-30")]
    [InlineData("2026-10-31", "2026-12-05", "2026-11-30")]
    [InlineData("2026-10-15", "2026-12-05", "2026-10-31")]
    [InlineData("2026-11-30", "2026-12-05", "2026-11-30")]
    public void DefaultLockDate_IsNextMonthEnd_NotLaterThanToday(string? current, string today, string expected) =>
        PeriodLockRules.DefaultLockDate(current is null ? null : DateOnly.Parse(current), DateOnly.Parse(today))
            .Should().Be(DateOnly.Parse(expected));
}
