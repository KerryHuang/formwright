using DynamicModules.Application.Dynamic.DemoService;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.ApplicationTests.Dynamic.Demo;

/// <summary>Demo 的工作日曆（HRM 設計 §21 hr0 列）：夜班跨午夜、停用班別示範、今年與明年的放假與補班。</summary>
[Collection(DemoGeneratedCollection.Name)]
public class DemoWorkCalendarTests(DemoGeneratedFixture fx)
{
    [Fact]
    public async Task Demo_has_night_and_inactive_shifts_besides_the_factory_default()
    {
        fx.Result.IsSuccess.Should().BeTrue();
        var schedules = await fx.Host.Db.Context.Set<WorkSchedule>().AsNoTracking().ToListAsync();
        schedules.Select(s => (s.Code, s.IsDefault, s.Active)).Should().BeEquivalentTo(new[]
        {
            ("day", true, true), (DemoWorkCalendar.NightCode, false, true), (DemoWorkCalendar.HalfDayCode, false, false),
        });
        var night = schedules.Single(s => s.Code == DemoWorkCalendar.NightCode);
        (night.Start, night.End).Should().Be((new TimeOnly(20, 0), new TimeOnly(5, 0)));
    }

    [Fact]
    public async Task Demo_has_this_and_next_year_holidays_and_a_make_up_workday()
    {
        var days = await fx.Host.Db.Context.Set<WorkCalendarDay>().AsNoTracking().ToListAsync();
        var today = DemoTestHost.Today;
        days.Should().Contain(d => d.Date == new DateOnly(today.Year, 1, 1) && d.Kind == "holiday");
        days.Should().Contain(d => d.Date == new DateOnly(today.Year + 1, 1, 1) && d.Kind == "holiday");
        days.Where(d => d.Kind == "workday").Select(d => d.Date.Year).Distinct().Should().BeEquivalentTo(new[] { today.Year, today.Year + 1 });
        days.Where(d => d.Kind == "workday").Should().OnlyContain(d => d.Date.DayOfWeek == DayOfWeek.Saturday, "補班補在週六");
        days.Should().OnlyContain(d => d.NameI18n.Resolve("zh-TW").Length > 0);
    }

    [Fact]
    public void Days_for_a_year_without_lunar_table_skip_lunar_new_year()
    {
        DemoWorkCalendar.DaysOf(2040).Should().HaveCount(5).And.OnlyContain(d => d.Kind == "holiday");
        DemoWorkCalendar.DaysOf(2027).Should().Contain(d => d.Date == new DateOnly(2027, 2, 5) && d.Kind == "holiday");
    }
}
