using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Domain.Repositories.Dynamic;

/// <summary>履約來源與基準量（s2e §4.4、§5.4）。</summary>
public interface ITraceTotalRepository
{
    /// <summary>全部來源列（不追蹤），依 Id 排序。</summary>
    Task<List<TraceTotalSource>> ListSourcesAsync(CancellationToken ct);

    /// <summary>某個整合登記的來源列（追蹤，可直接 Remove）。</summary>
    Task<List<TraceTotalSource>> ListSourcesOfAsync(long appId, string integrationCode, CancellationToken ct);

    /// <summary>引用任一指定欄位（目標、追溯、合計）或模組（來源、狀態判斷、目標欄位所在）的來源列（追蹤）。</summary>
    Task<List<TraceTotalSource>> ListSourcesTouchingAsync(IReadOnlyCollection<long> fieldIds, IReadOnlyCollection<long> moduleIds, CancellationToken ct);

    void AddSource(TraceTotalSource source);
    void RemoveSource(TraceTotalSource source);

    /// <summary>指定記錄、欄位的基準量（追蹤）。</summary>
    Task<List<TraceTotalBaseline>> ListBaselinesAsync(IReadOnlyCollection<long> recordIds, IReadOnlyCollection<long> fieldIds, CancellationToken ct);

    void AddBaseline(TraceTotalBaseline baseline);

    /// <summary>刪除這些欄位的所有基準量（欄位、模組、積木包刪除時，同一交易）。</summary>
    Task RemoveBaselinesOfFieldsAsync(IReadOnlyCollection<long> fieldIds, CancellationToken ct);
}
