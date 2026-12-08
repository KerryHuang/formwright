using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Domain.Repositories.Dynamic;

/// <summary>送給廠商維運中心的原文紀錄（O3 設計 §12.3）。</summary>
public interface IOpsCenterSentLogRepository
{
    /// <summary>加進追蹤，由呼叫端存檔。</summary>
    void Add(OpsCenterSentLog row);

    /// <summary>追蹤中的一筆（寫回結果用）；沒有回 null。</summary>
    Task<OpsCenterSentLog?> GetTrackedAsync(long id, CancellationToken ct);

    /// <summary>一筆（不追蹤，含原文）。</summary>
    Task<OpsCenterSentLog?> GetAsync(long id, CancellationToken ct);

    /// <summary>清單：Id 遞減 keyset（<paramref name="beforeId"/> 之前），不含原文（<c>PayloadJson</c> 一律 null）。</summary>
    Task<List<OpsCenterSentLog>> ListAsync(long? beforeId, int take, CancellationToken ct);

    /// <summary>這個種類最近一筆（不追蹤、不含原文）；沒有回 null。</summary>
    Task<OpsCenterSentLog?> LatestAsync(string kind, CancellationToken ct);

    /// <summary>刪一批 <c>SentUtc</c> 早於 <paramref name="cutoffUtc"/> 的列，回刪除筆數。</summary>
    Task<int> PurgeBatchAsync(DateTime cutoffUtc, int batchSize, CancellationToken ct);
}
