using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Behaviors;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.ConversionService;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.TraceService;

/// <summary>
/// 追溯守衛（s2e 設計 §4.7，Order 7，同整合入口守衛、事件之前）。只看使用者這次的寫入（日誌中 <see cref="IWriteJournal.InputSeqEnd"/> 以內的項目），
/// 事件效果造成的取消與刪除不經過這裡：
/// - 下游擋上游：表頭轉到取消類而它或明細列有未取消的下游 → 409；刪除記錄或明細列而有任何下游（含已取消的）→ 409。
/// - 上游擋下游：直接上游處於鎖定下游（locksDownstream）的狀態時，下游轉到取消類、刪除、追溯欄位改掛、建立分錄沖銷 → 409。
///   下游原本就在取消類狀態時，取消與刪除不再改變任何量，放行。
/// - 還原已刪除的記錄（階段 5 設計 §8.3 第 8 點）：直接上游已取消或鎖定下游 → 409；自己在取消類時不占數量，放行。
/// 判斷不看操作者權限；訊息依權限過濾（<see cref="TraceMessages"/>）。沒有相關寫入時不載入追溯拓撲。
/// </summary>
public sealed class TraceGuardStage(
    IWriteJournal journal, TraceGraph graph, TraceMessages messages, IRecordRepository records, ILedgerRepository ledgers,
    References.ErrorAudience audience)
    : IWriteStage
{
    public int Order => 7;

    public Task<ServiceResult?> RunAsync(CancellationToken ct) =>
        CheckAsync(JournalView.Merge(journal.Entries.Where(e => e.Seq <= journal.InputSeqEnd)), ct);

    /// <summary>逐項目檢查（已合併的日誌）。變更調和寫入目標後也呼叫它補跑目標的追溯守衛（s2f §6.3）。</summary>
    public async Task<ServiceResult?> CheckAsync(IReadOnlyList<JournalEntry> merged, CancellationToken ct)
    {
        ServiceResult? hidden = null;
        foreach (var e in merged)
        {
            if (await EntryAsync(e, ct) is not { } rejected) continue;
            // 看不到原因的先記著、往下找：同一批裡有一筆看得到的就說那一筆（#637）
            if (rejected.MessageKey != MessageText.RecordReadOnly) return rejected;
            hidden ??= rejected;
        }
        return hidden;
    }

    private async Task<ServiceResult?> EntryAsync(JournalEntry e, CancellationToken ct)
    {
        if (await graph.ModuleAsync(e.ModuleId, ct) is not { } module) return null;
        if (e.Kind == JournalKind.Added || e.BeforeValues is null) return await ReversalAsync(e, module, ct);
        var before = RecordValueProcessor.Parse(e.BeforeValues);
        var after = RecordValueProcessor.Parse(e.AfterValues);
        if (e.BeforeDeleted && !e.AfterDeleted) return await RestoredAsync(module, after, ct);
        if (!e.BeforeDeleted && e.AfterDeleted) return await DeletedAsync(e, module, before, ct);
        if (e.AfterDeleted) return null;
        if (module.Workflow is { } wf && !wf.IsCancelled(before) && wf.IsCancelled(after)) return await CancelledAsync(e, module, after, ct);
        return await LineFieldLockedAsync(e, module, before, after, ct) ?? await RelinkedAsync(module, before, after, ct);
    }

    /// <summary>
    /// 被下游追溯的明細列不能改推得或複製的參照欄位（s2f 設計 §5 第 3 條，錯誤碼 TracedLineFieldLocked）：
    /// 欄位前後值不同、這一列有未取消的下游 → 409。不分表頭狀態（變更中、沒鎖的已確認都生效）。
    /// </summary>
    private async Task<ServiceResult?> LineFieldLockedAsync(
        JournalEntry e, Module module, IReadOnlyDictionary<string, System.Text.Json.JsonElement?> before,
        IReadOnlyDictionary<string, System.Text.Json.JsonElement?> after, CancellationToken ct)
    {
        if (ModuleRelations.DetailFieldOf(module) is not { } parent) return null;
        var changed = module.Blocks.SelectMany(b => b.Fields)
            .Where(f => f.Type == FieldType.Reference && ConversionLedger.NumberOf(before, f.Key) != ConversionLedger.NumberOf(after, f.Key)).ToList();
        if (changed.Count == 0) return null;
        var locked = await graph.LockedLineFieldIdsAsync(module, ct);
        if (changed.FirstOrDefault(f => locked.Contains(f.Id)) is not { } field) return null;
        var row = new Record { Id = e.RecordId, ModuleId = e.ModuleId, ValuesJson = e.BeforeValues! };
        var live = (await graph.DownstreamAsync(row, module, ct)).Where(d => !d.Cancelled).ToList();
        if (live.Count == 0) return null;
        if (!await audience.OfOperator(module, e).SeesAsync(field, ct)) return HiddenReason.Conflict();
        var seq = 0;
        if (ConversionLedger.NumberOf(before, parent.Key) is { } headerId)
        {
            var ids = (await records.ListByRefAsync(parent.Id, ((long)headerId).ToString(System.Globalization.CultureInfo.InvariantCulture), ct))
                .Select(r => r.Id).Append(e.RecordId).Distinct().Order().ToList();
            seq = ids.IndexOf(e.RecordId) + 1;
        }
        return ServiceResult.Conflict(await messages.LineFieldLockedAsync(seq, live, field.LabelI18n, ct), MessageText.TracedLineFieldLocked);
    }

    private async Task<ServiceResult?> CancelledAsync(JournalEntry e, Module module, IReadOnlyDictionary<string, System.Text.Json.JsonElement?> after, CancellationToken ct)
    {
        if (await records.GetAsync(e.RecordId, ct) is not { } record) return null;
        var live = (await graph.DownstreamAsync(record, module, ct)).Where(d => !d.Cancelled).ToList();
        if (live.Count > 0) return ServiceResult.Conflict(await messages.DownstreamExistsAsync(live, ct));
        var locked = (await graph.UpstreamAsync(module, after, record.Id, withRows: true, ct)).Where(Locked).ToList();
        return locked.Count > 0 ? await UpstreamConflictAsync(locked, ct) : null;
    }

    private async Task<ServiceResult?> DeletedAsync(JournalEntry e, Module module, IReadOnlyDictionary<string, System.Text.Json.JsonElement?> before, CancellationToken ct)
    {
        // 已提交軟刪，資料庫讀不到這筆；用日誌的寫入前值代替
        var record = new Record { Id = e.RecordId, ModuleId = e.ModuleId, ValuesJson = e.BeforeValues! };
        var down = await graph.DownstreamAsync(record, module, ct);
        if (down.Count > 0) return ServiceResult.Conflict(await messages.DownstreamExistsDeleteAsync(down, ct));

        var locked = (await UpstreamOfRowAsync(module, before, ct)).Where(Locked).ToList();
        return locked.Count > 0 ? await UpstreamConflictAsync(locked, ct) : null;
    }

    private async Task<ServiceResult?> RestoredAsync(Module module, IReadOnlyDictionary<string, System.Text.Json.JsonElement?> values, CancellationToken ct)
    {
        var upstream = await UpstreamOfRowAsync(module, values, ct);
        var cancelled = upstream.Where(d => d.Cancelled).ToList();
        if (cancelled.Count > 0 && await messages.UpstreamCancelledAsync(cancelled, ct) is { } message)
            return ServiceResult.Conflict(message, MessageText.RestoreUpstreamCancelled);
        // 取消的來源看不到時，還要看有沒有看得到的鎖定來源（#637）
        var locked = upstream.Where(Locked).ToList();
        if (locked.Count > 0) return await UpstreamConflictAsync(locked, ct);
        return cancelled.Count > 0 ? HiddenReason.Conflict() : null;
    }

    /// <summary>
    /// 刪除或還原的這一筆（明細列連同它的表頭）的直接上游；下游原本就在取消類（明細列看表頭寫入前的狀態）時刪除、還原不改變任何量，回空集合。
    /// </summary>
    private async Task<IReadOnlyList<TraceDoc>> UpstreamOfRowAsync(
        Module module, IReadOnlyDictionary<string, System.Text.Json.JsonElement?> values, CancellationToken ct)
    {
        var holders = new List<(Module Module, IReadOnlyDictionary<string, System.Text.Json.JsonElement?> Values)> { (module, values) };
        if (ModuleRelations.DetailFieldOf(module) is { } parent)
        {
            if (ConversionLedger.NumberOf(values, parent.Key) is { } headerId && await HeaderBeforeAsync((long)headerId, ct) is { } header)
            {
                if (header.Module.Workflow?.IsCancelled(header.Values) == true) return [];
                holders.Add(header);
            }
        }
        else if (module.Workflow?.IsCancelled(values) == true) return [];

        var found = new List<TraceDoc>();
        foreach (var (m, v) in holders) found.AddRange(await graph.UpstreamAsync(m, v, null, withRows: false, ct));
        return found.DistinctBy(d => d.Record.Id).ToList();
    }

    /// <summary>改掛：追溯欄位從指向鎖定上游的列改成別的值或清空。改成指向鎖定上游不擋。</summary>
    private async Task<ServiceResult?> RelinkedAsync(
        Module module, IReadOnlyDictionary<string, System.Text.Json.JsonElement?> before, IReadOnlyDictionary<string, System.Text.Json.JsonElement?> after,
        CancellationToken ct)
    {
        var candidates = module.Blocks.SelectMany(b => b.Fields)
            .Where(f => f is { Type: FieldType.Reference or FieldType.Integer })
            .Select(f => f.Id)
            .Where(id => ConversionLedger.NumberOf(before, $"f_{id}") is not null
                         && ConversionLedger.NumberOf(before, $"f_{id}") != ConversionLedger.NumberOf(after, $"f_{id}"))
            .ToList();
        if (candidates.Count == 0) return null;
        var held = await graph.HeldTraceFieldsAsync(module, ct);
        var locked = new List<TraceDoc>();
        foreach (var id in candidates.Where(held.Contains))
            locked.AddRange((await graph.UpstreamOfValueAsync(module, id, ConversionLedger.NumberOf(before, $"f_{id}")!.Value, ct)).Where(Locked));
        locked = locked.DistinctBy(d => d.Record.Id).ToList();
        return locked.Count > 0 ? await UpstreamConflictAsync(locked, ct) : null;
    }

    /// <summary>分錄沖銷：新增的沖銷記錄指向的原分錄 R1 追溯到鎖定上游 → 擋。</summary>
    private async Task<ServiceResult?> ReversalAsync(JournalEntry e, Module module, CancellationToken ct)
    {
        if (!await ledgers.IsLedgerModuleAsync(module.Id, ct) || await ledgers.GetByModuleAsync(module.Id, ct) is not { } ledger) return null;
        var values = RecordValueProcessor.Parse(e.AfterValues);
        if (ConversionLedger.NumberOf(values, $"f_{ledger.Definition.ReversalFieldId}") is not { } originalId
            || await records.GetAsync((long)originalId, ct) is not { } original) return null;
        var locked = (await graph.UpstreamAsync(module, RecordValueProcessor.Parse(original.ValuesJson), original.Id, withRows: true, ct))
            .Where(Locked).ToList();
        return locked.Count > 0 ? await UpstreamConflictAsync(locked, ct) : null;
    }

    /// <summary>上游鎖定的 409；操作者看不到任何一筆上游的狀態時是通用句（vg1 設計 §7.4）。</summary>
    private async Task<ServiceResult> UpstreamConflictAsync(IReadOnlyList<TraceDoc> locked, CancellationToken ct) =>
        await messages.UpstreamLockedAsync(locked, ct) is { } message ? ServiceResult.Conflict(message) : HiddenReason.Conflict();

    private static bool Locked(TraceDoc d) => d.Module.Workflow?.LocksDownstream(RecordValueProcessor.Parse(d.Record.ValuesJson)) == true;

    /// <summary>表頭寫入前的值：日誌裡有就取第一筆寫入前的值，否則資料庫現值。</summary>
    private async Task<(Module Module, IReadOnlyDictionary<string, System.Text.Json.JsonElement?> Values)?> HeaderBeforeAsync(long headerId, CancellationToken ct)
    {
        if (await records.GetAsync(headerId, ct) is not { } header || await graph.ModuleAsync(header.ModuleId, ct) is not { } hm) return null;
        var first = journal.Entries.FirstOrDefault(x => x.RecordId == headerId);
        var json = first is null ? header.ValuesJson : first.BeforeValues ?? first.AfterValues;
        return (hm, RecordValueProcessor.Parse(json));
    }
}
