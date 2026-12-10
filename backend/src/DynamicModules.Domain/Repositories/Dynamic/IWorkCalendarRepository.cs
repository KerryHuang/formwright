using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Domain.Repositories.Dynamic;

/// <summary>核心工作日曆：班別與例外日（HRM 設計 §6.1）。寫入由 IUnitOfWork 提交。</summary>
public interface IWorkCalendarRepository
{
    /// <summary>全部班別（含停用），不追蹤，依 SortOrder、Code 排序。</summary>
    Task<List<WorkSchedule>> ListSchedulesAsync(CancellationToken ct);

    Task<WorkSchedule?> GetScheduleTrackedAsync(long id, CancellationToken ct);

    /// <summary>目前標為預設的班別（追蹤中）。</summary>
    Task<List<WorkSchedule>> ListDefaultSchedulesTrackedAsync(CancellationToken ct);

    Task<bool> ScheduleCodeExistsAsync(string code, CancellationToken ct);

    void AddSchedule(WorkSchedule s);

    void RemoveSchedule(WorkSchedule s);

    /// <summary>例外日，不追蹤，依日期排序；from、to 為 null 表示不限。</summary>
    Task<List<WorkCalendarDay>> ListDaysAsync(DateOnly? from, DateOnly? to, CancellationToken ct);

    /// <summary>指定日期中已存在的例外日（追蹤中）。</summary>
    Task<Dictionary<DateOnly, WorkCalendarDay>> GetDaysTrackedAsync(IReadOnlyCollection<DateOnly> dates, CancellationToken ct);

    void AddDay(WorkCalendarDay d);

    void RemoveDay(WorkCalendarDay d);

    /// <summary>所有公式欄位（含停用）的運算式（刪班別前檢查是否以代號引用）。</summary>
    Task<List<string>> ListFormulaExpressionsAsync(CancellationToken ct);
}
