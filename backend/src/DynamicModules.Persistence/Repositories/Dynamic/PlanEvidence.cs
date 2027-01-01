using System.Globalization;
using System.Text.Json;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.Persistence.Repositories.Dynamic;

/// <summary>
/// 回收判準（s4p 設計 D-115）靠歷程與指著單據的記錄分辨有沒有人碰過；永久清除會把這兩樣一起刪掉，所以先在產出來源記下「證據沒了」，
/// 之後一律保留。呼叫端在同一個交易內、真正刪除之前呼叫。
/// </summary>
internal static class PlanEvidence
{
    /// <summary>要清掉這些欄位的歷程：基準之後在這些欄位上留過歷程的單據（含明細）。</summary>
    public static async Task LoseFieldHistoryAsync(DynamicDbContext db, IReadOnlyCollection<long> fieldIds, CancellationToken ct)
    {
        if (fieldIds.Count == 0 || !await AnyAsync(db, ct)) return;
        var touched = await db.Set<RecordHistory>().Where(h => h.FieldId != null && fieldIds.Contains(h.FieldId.Value))
            .GroupBy(h => h.RecordId).Select(g => new { g.Key, Max = g.Max(h => h.Id) }).ToDictionaryAsync(x => x.Key, x => x.Max, ct);
        await LoseAsync(db, (id, baseline) => touched.TryGetValue(id, out var max) && max > baseline, touched.Count, ct);
    }

    /// <summary>要清掉這些記錄：它們的參照指到的單據（含明細）。<paramref name="rows"/> 是那些記錄的索引列。</summary>
    public static async Task LoseReferrersAsync(DynamicDbContext db, IQueryable<RecordIndex> rows, CancellationToken ct)
    {
        if (!await AnyAsync(db, ct)) return;
        var found = await rows.Where(i => i.RefKey != null && db.Set<Field>().Any(f => f.Id == i.FieldId && f.Type == FieldType.Reference))
            .Select(i => new { i.FieldId, i.RefKey }).Distinct().ToListAsync(ct);
        var used = found.Select(x => x.FieldId).Distinct().ToList();
        // 只看指向模組記錄的參照；指向使用者等實體的鍵和記錄 Id 無關
        var fields = (await db.Set<Field>().AsNoTracking().Where(f => used.Contains(f.Id)).ToListAsync(ct))
            .Where(f => f.Config.RefTarget?.Kind == ReferenceTarget.ModuleKind).Select(f => f.Id).ToHashSet();
        var ids = found.Where(x => fields.Contains(x.FieldId)).Select(x => long.TryParse(x.RefKey, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0).ToHashSet();
        await LoseAsync(db, (id, _) => ids.Contains(id), ids.Count, ct);
    }

    private static Task<bool> AnyAsync(DynamicDbContext db, CancellationToken ct) => db.Set<PlanOutput>().AnyAsync(o => o.MaxHistoryId != PlanOutput.EvidenceLost, ct);

    private static async Task LoseAsync(DynamicDbContext db, Func<long, long, bool> hit, int count, CancellationToken ct)
    {
        if (count == 0) return;
        var outputs = await db.Set<PlanOutput>().AsNoTracking().Where(o => o.MaxHistoryId != PlanOutput.EvidenceLost)
            .Select(o => new { o.Id, o.OutputRecordId, o.DetailIdsJson, o.MaxHistoryId }).ToListAsync(ct);
        var lost = outputs.Where(o => hit(o.OutputRecordId, o.MaxHistoryId)
            || (JsonSerializer.Deserialize<List<long>>(o.DetailIdsJson) ?? []).Any(id => hit(id, o.MaxHistoryId))).Select(o => o.Id).ToList();
        foreach (var ids in lost.Chunk(500))
            await db.Set<PlanOutput>().Where(o => ids.Contains(o.Id)).ExecuteUpdateAsync(s => s.SetProperty(o => o.MaxHistoryId, PlanOutput.EvidenceLost), ct);
    }
}
