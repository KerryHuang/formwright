using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Domain.Repositories.Dynamic;

/// <summary>排程觸發的執行紀錄（s2g4 C-10）。</summary>
public interface IEventScheduleRunRepository
{
    /// <summary>不追蹤。</summary>
    Task<EventScheduleRun?> GetAsync(string eventKey, CancellationToken ct);
    /// <summary>新增或覆寫一列，並存檔。</summary>
    Task SaveAsync(EventScheduleRun run, CancellationToken ct);
}
