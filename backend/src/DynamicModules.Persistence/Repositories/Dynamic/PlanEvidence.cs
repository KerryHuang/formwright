using System.Globalization;
using System.Text.Json;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.Persistence.Repositories.Dynamic;

/// <summary>
/// 回收判準（s4p 設計 D-115）要知道有沒有別的記錄指過這張單據；指著它的記錄、參照欄位、區塊或模組被永久刪除後就查不到了，
/// 所以在值被拿掉之前先在產出來源記下「證據沒了」，之後一律保留。讀記錄原值，不靠索引（停用的欄位索引不更新）。
/// 呼叫端在同一個交易內、真正刪除之前呼叫。單據自己的內容被改到由快照比對發現，不必在這裡記。
/// </summary>
internal static class PlanEvidence
{
    private const int BatchSize = 500;

    /// <summary>要刪掉這些欄位（刪欄位、區塊、模組）：它們的值指到的單據。</summary>
    public static Task LoseByFieldsAsync(DynamicDbContext db, IReadOnlyCollection<long> fieldIds, CancellationToken ct) =>
        LoseAsync(db, db.Set<Field>().Where(f => fieldIds.Contains(f.Id)), [db.Set<Record>()], ct);

    /// <summary>要清掉這些記錄：它們指到的單據。</summary>
    public static Task LoseByRecordsAsync(DynamicDbContext db, IReadOnlyCollection<long> recordIds, CancellationToken ct)
    {
        var modules = db.Set<Record>().Where(r => recordIds.Contains(r.Id)).Select(r => r.ModuleId);
        return LoseAsync(db, db.Set<Field>().Where(f => modules.Contains(f.ModuleId)), recordIds.Chunk(BatchSize).Select(ids => db.Set<Record>().Where(r => ids.Contains(r.Id))), ct);
    }

    private static async Task LoseAsync(DynamicDbContext db, IQueryable<Field> fields, IEnumerable<IQueryable<Record>> rows, CancellationToken ct)
    {
        // 沒有新版基準的本來就保留
        var outputs = (await db.Set<PlanOutput>().AsNoTracking().Where(o => o.MaxHistoryId != PlanOutput.EvidenceLost)
            .Select(o => new { o.Id, o.OutputRecordId, o.DetailIdsJson }).ToListAsync(ct))
            .Select(o => (o.Id, o.OutputRecordId, Baseline: PlanBaseline.Parse(o.DetailIdsJson))).Where(o => o.Baseline is not null).ToList();
        if (outputs.Count == 0) return;
        // 只看指向模組記錄的參照；指向使用者等實體的鍵和記錄 Id 無關
        var references = (await fields.AsNoTracking().Where(f => f.Type == FieldType.Reference).ToListAsync(ct))
            .Where(f => f.Config.RefTarget?.Kind == ReferenceTarget.ModuleKind).ToLookup(f => f.ModuleId, f => f.Key);
        if (references.Count == 0) return;
        var modules = references.Select(g => g.Key).ToList();
        var pointed = new HashSet<long>();
        foreach (var batch in rows)
            await foreach (var row in batch.AsNoTracking().Where(r => modules.Contains(r.ModuleId)).Select(r => new { r.ModuleId, r.ValuesJson }).AsAsyncEnumerable().WithCancellation(ct))
            {
                using var values = JsonDocument.Parse(row.ValuesJson);
                foreach (var key in references[row.ModuleId])
                    if (values.RootElement.TryGetProperty(key, out var v) && IdOf(v) is { } id) pointed.Add(id);
            }
        var lost = outputs.Where(o => pointed.Contains(o.OutputRecordId) || o.Baseline!.Details.Any(pointed.Contains)).Select(o => o.Id).ToList();
        foreach (var ids in lost.Chunk(BatchSize))
            await db.Set<PlanOutput>().Where(o => ids.Contains(o.Id)).ExecuteUpdateAsync(s => s.SetProperty(o => o.MaxHistoryId, PlanOutput.EvidenceLost), ct);
    }

    private static long? IdOf(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Number => v.TryGetInt64(out var id) ? id : null,
        JsonValueKind.String => long.TryParse(v.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null,
        _ => null,
    };
}
