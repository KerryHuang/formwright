using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.Persistence.Repositories.Dynamic;

public class WorkCalendarRepository(DynamicDbContext db) : IWorkCalendarRepository
{
    public Task<List<WorkSchedule>> ListSchedulesAsync(CancellationToken ct) =>
        db.Set<WorkSchedule>().AsNoTracking().OrderBy(s => s.SortOrder).ThenBy(s => s.Code).ToListAsync(ct);

    public Task<WorkSchedule?> GetScheduleTrackedAsync(long id, CancellationToken ct) =>
        db.Set<WorkSchedule>().FirstOrDefaultAsync(s => s.Id == id, ct);

    public Task<List<WorkSchedule>> ListDefaultSchedulesTrackedAsync(CancellationToken ct) =>
        db.Set<WorkSchedule>().Where(s => s.IsDefault).ToListAsync(ct);

    public Task<bool> ScheduleCodeExistsAsync(string code, CancellationToken ct) =>
        db.Set<WorkSchedule>().AnyAsync(s => s.Code == code, ct);

    public void AddSchedule(WorkSchedule s) => db.Set<WorkSchedule>().Add(s);

    public void RemoveSchedule(WorkSchedule s) => db.Set<WorkSchedule>().Remove(s);

    public Task<List<WorkCalendarDay>> ListDaysAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var q = db.Set<WorkCalendarDay>().AsNoTracking();
        if (from is { } f) q = q.Where(d => d.Date >= f);
        if (to is { } t) q = q.Where(d => d.Date <= t);
        return q.OrderBy(d => d.Date).ToListAsync(ct);
    }

    public async Task<Dictionary<DateOnly, WorkCalendarDay>> GetDaysTrackedAsync(IReadOnlyCollection<DateOnly> dates, CancellationToken ct)
    {
        var list = dates.Distinct().ToList();
        return list.Count == 0 ? [] : await db.Set<WorkCalendarDay>().Where(d => list.Contains(d.Date)).ToDictionaryAsync(d => d.Date, ct);
    }

    public void AddDay(WorkCalendarDay d) => db.Set<WorkCalendarDay>().Add(d);

    public void RemoveDay(WorkCalendarDay d) => db.Set<WorkCalendarDay>().Remove(d);

    public async Task<List<string>> ListFormulaExpressionsAsync(CancellationToken ct) =>
        (await db.Set<Field>().AsNoTracking().Where(f => f.Type == FieldType.Formula && f.Status == FieldStatus.Active).Select(f => f.Config).ToListAsync(ct))
        .Select(c => c.Formula ?? "").ToList();
}
