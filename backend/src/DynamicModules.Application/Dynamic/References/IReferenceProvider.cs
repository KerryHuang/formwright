using System.Text.Json.Serialization;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.References;

/// <summary>Depth：樹狀來源（部門）的層級，樹根是 0，挑選器依它縮排；非樹狀來源為 null、不輸出。</summary>
public record LightItem(string Key, string Title)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Depth { get; init; }
}

public record LightPage(IReadOnlyList<LightItem> Items, int Total);

/// <summary>既有實體（外部系統的既有表、核心的部門與班別）的參照來源。</summary>
public interface IReferenceProvider
{
    string EntityKey { get; }
    I18nText Name { get; }

    /// <summary>候選：只列可以新選的（有啟用狀態的來源只列啟用中的）。</summary>
    Task<LightPage> LightAsync(string? keyword, int page, int size, CancellationToken ct);

    /// <summary>只回存在且未刪除的鍵（含停用中的，已存的值照常顯示）。</summary>
    Task<IReadOnlyDictionary<string, string>> TitlesAsync(IReadOnlyCollection<string> keys, CancellationToken ct);

    /// <summary>
    /// <paramref name="keys"/> 中存在但停用的鍵（HRM 設計 §7.1）：顯示時標「已停用」，寫入時不能新選。沒有啟用狀態的來源回空集合。
    /// </summary>
    Task<IReadOnlySet<string>> InactiveAsync(IReadOnlyCollection<string> keys, CancellationToken ct) =>
        Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());

    /// <summary>能不能當擴充模組的主機。核心的部門、班別不行：擴充記錄不經參照索引，刪除守衛數不到（hr1a 實作時決定，fail closed）。</summary>
    bool CanHostExtension => true;
}
