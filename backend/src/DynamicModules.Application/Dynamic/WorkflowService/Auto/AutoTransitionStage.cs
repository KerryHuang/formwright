using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Behaviors;
using DynamicModules.Application.Dynamic.ConversionService;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.TraceService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.WorkflowService.Auto;

/// <summary>
/// 依履約量自動轉移狀態（s2e 設計 §4.9「觸發點與執行」，Order 10：履約寫回之後、檢查之前）。
/// 評估的表頭：履約快照本次受影響的列所屬的表頭，加上本次寫入日誌中宣告了自動轉移的模組的記錄、與它們明細模組的記錄所屬的表頭。
/// 條件的履約值一律用交易後快照（同一張表頭沒受影響的列也重算），經共用的 <see cref="AutoTransitionExecutor"/> 寫入。
/// 只評估一次、不連鎖（狀態不是條件的輸入，本模組也不能是履約來源的狀態判斷模組）。
/// </summary>
public sealed class AutoTransitionStage(
    TraceTotalSnapshot snapshot, IWriteJournal journal, IModuleRepository modules, ITraceTotalRepository traceTotals,
    AutoTransitionExecutor executor, IOperationContext operation, IRecordRepository records)
    : IWriteStage
{
    public int Order => 10;

    public async Task<ServiceResult?> RunAsync(CancellationToken ct)
    {
        var merged = JournalView.Merge(journal.Entries);
        if (merged.Count == 0) return null;
        var view = await snapshot.GetAsync(ct);
        if (view.Failure is not null) return null;   // 履約階段已回錯

        var cache = new Dictionary<long, Module?>();
        async Task<Module?> ModuleAsync(long id) =>
            cache.TryGetValue(id, out var m) ? m : cache[id] = await modules.GetByIdAsync(id, includeChildren: true, ct);

        // 表頭 Id → 表頭模組
        var headers = new Dictionary<long, Module>();
        async Task AddLineAsync(Module lineModule, IReadOnlyDictionary<string, System.Text.Json.JsonElement?>? values)
        {
            if (values is null || ModuleRelations.DetailFieldOf(lineModule) is not { } parent
                || ConversionLedger.NumberOf(values, parent.Key) is not { } headerId) return;
            if (await HeaderOfAsync(lineModule, parent) is { } header) headers.TryAdd((long)headerId, header);
        }
        async Task<Module?> HeaderOfAsync(Module lineModule, Field parent)
        {
            if (parent.Config.RefTarget?.Key is not { } key) return null;
            var header = cache.Values.FirstOrDefault(m => m?.Key == key) ?? await modules.GetByKeyAsync(key, includeChildren: true, ct);
            if (header is null) return null;
            cache[header.Id] = header;
            // 表頭條件（s3c K-05）：明細寫入會改表頭的彙總，表頭也要重新評估
            return header.Workflow?.AutoTransitions.Any(t => t.Auto!.LinesModuleId == lineModule.Id || t.Auto.OnHeader) == true ? header : null;
        }

        foreach (var row in view.Rows)
            if (row.Module.Workflow?.AutoTransitions.Any(t => t.Auto!.OnHeader) == true) headers.TryAdd(row.RowId, row.Module);   // 表頭的履約欄位（K-04、K-05）
            else if (await ModuleAsync(row.Module.Id) is { } lineModule && merged.FirstOrDefault(e => e.RecordId == row.RowId) is var e)
            {
                // 受影響列的表頭：本次寫入碰到它就用日誌的值，否則讀目前的值
                if (e is not null) await AddLineAsync(lineModule, RecordValueProcessor.Parse(e.AfterValues));
                else await AddLineAsync(lineModule, await LineValuesAsync(row.RowId));
            }
        foreach (var entry in merged)
        {
            if (await ModuleAsync(entry.ModuleId) is not { } m) continue;
            if (m.Workflow?.AutoTransitions.Any() == true)
            {
                if (!entry.AfterDeleted) headers.TryAdd(entry.RecordId, m);
                continue;
            }
            await AddLineAsync(m, RecordValueProcessor.Parse(entry.AfterValues));
            if (entry.BeforeValues is not null) await AddLineAsync(m, RecordValueProcessor.Parse(entry.BeforeValues));
        }
        if (headers.Count == 0) return null;

        var sources = await traceTotals.ListSourcesAsync(ct);
        try
        {
            foreach (var (headerId, module) in headers.OrderBy(h => h.Key))
            {
                var trigger = await TriggerAsync(module, headerId, sources, ModuleAsync, ct);
                await executor.ApplyAsync(module, headerId, (field, lines, token) => snapshot.AfterForRowsAsync(field, lines.Select(l => l.Id).ToList(), token),
                    new HistoryCauseInfo(HistoryCauses.AutoTransition, operation.OperationId, trigger), ct);
            }
        }
        catch (AutoTransitionFailedException failed)
        {
            return failed.Result;
        }
        return null;
    }

    private async Task<IReadOnlyDictionary<string, System.Text.Json.JsonElement?>?> LineValuesAsync(long id) =>
        await records.GetAsync(id, CancellationToken.None) is { DeleteFlag: false } r ? RecordValueProcessor.Parse(r.ValuesJson) : null;

    /// <summary>
    /// 觸發記錄（§4.9「歷程」，審查 7）：本次寫入日誌中，真正讓這張表頭受影響的第一筆履約來源——
    /// 來源列（寫入前或後）追溯到本表頭的明細列，或狀態判斷模組的記錄底下有這種來源列；明細來源記它的表頭。
    /// 沒有（記基準量、確認、重開、增刪列）時是表頭自己。
    /// </summary>
    private async Task<long> TriggerAsync(Module header, long headerId, IReadOnlyList<TraceTotalSource> sources, Func<long, Task<Module?>> moduleOf,
        CancellationToken ct)
    {
        var lineModules = header.Workflow!.AutoTransitions.Select(t => t.Auto!.LinesModuleId).OfType<long>().ToHashSet();
        // 表頭條件（s3c K-05）：表頭自己的履約欄位的來源也算
        var onHeader = header.Workflow.AutoTransitions.Any(t => t.Auto!.OnHeader);
        var mine = sources.Where(s => lineModules.Contains(s.TargetModuleId) || onHeader && s.TargetModuleId == header.Id).ToList();
        if (mine.Count == 0) return headerId;
        var lineIds = new HashSet<long>();
        if (onHeader) lineIds.Add(headerId);
        foreach (var id in lineModules)
            if (await moduleOf(id) is { } lineModule && ModuleRelations.DetailFieldOf(lineModule) is { } parent)
                foreach (var r in await records.ListByRefAsync(parent.Id, headerId.ToString(), ct))
                    if (r.ModuleId == lineModule.Id) lineIds.Add(r.Id);
        bool Traces(Module source, TraceTotalSource s, string? json) =>
            json is not null && source.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == s.TraceFieldId) is { } trace
            && ConversionLedger.NumberOf(RecordValueProcessor.Parse(json), trace.Key) is { } line && lineIds.Contains((long)line);

        foreach (var e in journal.Entries.OrderBy(x => x.Seq))
            foreach (var s in mine)
            {
                if (await moduleOf(s.SourceModuleId) is not { } source) continue;
                if (e.ModuleId == s.SourceModuleId && (Traces(source, s, e.AfterValues) || Traces(source, s, e.BeforeValues)))
                    return ModuleRelations.DetailFieldOf(source) is { } p
                        && ConversionLedger.NumberOf(RecordValueProcessor.Parse(e.AfterValues), p.Key) is { } owner ? (long)owner : e.RecordId;
                // 狀態判斷模組（來源的表頭）：只改了它的狀態時，看它底下的來源列有沒有追溯到本表頭
                if (e.ModuleId == s.StateModuleId && s.StateModuleId != s.SourceModuleId && ModuleRelations.DetailFieldOf(source) is { } sp
                    && (await records.ListByRefAsync(sp.Id, e.RecordId.ToString(), ct)).Any(r => r.ModuleId == source.Id && Traces(source, s, r.ValuesJson)))
                    return e.RecordId;
            }
        return headerId;
    }
}
