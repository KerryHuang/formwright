using System.Globalization;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Domain.Calendars;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Formulas;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.WorkCalendarService;

/// <summary>
/// 載入工作日曆快照（HRM 設計 §6.3、T-05），同一個請求只讀一次。例外日整張表一起載入：一年幾十筆，
/// 比先算出公式要用的日期範圍再查簡單，結果也一樣。
/// </summary>
public sealed class WorkCalendarLoader(IWorkCalendarRepository repo)
{
    private WorkCalendar? _cached;

    public async Task<WorkCalendar> LoadAsync(CancellationToken ct)
    {
        if (_cached is not null) return _cached;
        var schedules = await repo.ListSchedulesAsync(ct);
        var days = await repo.ListDaysAsync(null, null, ct);
        return _cached = new WorkCalendar(
            schedules.Select(ToSpec).ToList(), schedules.FirstOrDefault(s => s.IsDefault)?.Id, days.ToDictionary(d => d.Date, d => d.Kind));
    }

    /// <summary>同一個請求寫過日曆後，後面的計算要讀新值。</summary>
    public void Invalidate() => _cached = null;

    /// <summary>存檔時已驗過格式；讀到壞資料直接丟例外，不默默當成沒有休息。</summary>
    public static WorkScheduleSpec ToSpec(WorkSchedule s) =>
        new(s.Id, s.Code, s.Start, s.End, s.Breaks.Select(b => new WorkBreak(ParseTime(b.Start), ParseTime(b.End))).ToList(), s.WeekPattern);

    public static TimeOnly ParseTime(string text) => TimeOnly.ParseExact(text, "HH:mm", CultureInfo.InvariantCulture);
}

/// <summary>公式求值環境（今天、日曆快照、營運時區）。模組沒有用到日曆函數的公式時不讀日曆。</summary>
public sealed class FormulaEnvSource(WorkCalendarLoader loader, IBusinessTime time, CachedSystemPolicy system)
{
    public async Task<FormulaEnv> ForAsync(Module module, CancellationToken ct) =>
        new(time.Today, UsesCalendar(module) ? await loader.LoadAsync(ct) : WorkCalendar.Empty, system.BusinessOffset);

    /// <summary>單一運算式（事件效果的公式）的求值環境。</summary>
    public async Task<FormulaEnv> ForExpressionAsync(string? expression, CancellationToken ct) =>
        new(time.Today, FormulaParser.UsesCalendar(expression) ? await loader.LoadAsync(ct) : WorkCalendar.Empty, system.BusinessOffset);

    private static bool UsesCalendar(Module module) =>
        module.Blocks.SelectMany(b => b.Fields)
            .Any(f => f.Type == FieldType.Formula && f.Status == FieldStatus.Active && FormulaParser.UsesCalendar(f.Config.Formula));
}
