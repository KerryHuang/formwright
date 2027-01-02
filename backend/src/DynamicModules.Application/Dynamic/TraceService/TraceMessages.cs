using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.TraceService;

/// <summary>
/// 追溯守衛的訊息（s2e 設計 §4.7「判斷與訊息分開」）：判斷看全部，訊息只列操作者看得到的記錄（<see cref="IRecordGate"/>）：
/// 模組名稱、單據標題、目前狀態，最多 <see cref="MaxListed"/> 筆；標題、狀態各自依欄位可見性，看不到的不輸出。
/// 下游看不到的合計成一句「另有 N 筆你無權檢視的……」。上游不同（vg1 設計 §7.4）：被擋的原因就是上游的狀態，
/// 所以只列看得到狀態的上游、不寫看不到的筆數，一筆都不能列時回 null，呼叫端改回通用的 409。
/// 片段一律是訊息鍵，不在程式裡拼中文。
/// </summary>
public sealed class TraceMessages(IRecordGate gate)
{
    /// <summary>訊息最多列出的筆數（可寫死清單：訊息長度的技術限制，s2e 設計 §6）。</summary>
    public const int MaxListed = 20;

    public Task<MessageRef> DownstreamExistsAsync(IReadOnlyList<TraceDoc> docs, CancellationToken ct) =>
        DownstreamAsync(MessageText.TraceDownstreamExists, docs, ct);

    public Task<MessageRef> DownstreamExistsDeleteAsync(IReadOnlyList<TraceDoc> docs, CancellationToken ct) =>
        DownstreamAsync(MessageText.TraceDownstreamExistsDelete, docs, ct);

    /// <summary>鎖定的上游擋下這次寫入；看不到任何一筆上游的狀態時 null。</summary>
    public async Task<MessageRef?> UpstreamLockedAsync(IReadOnlyList<TraceDoc> docs, CancellationToken ct) =>
        await ListUpstreamAsync(docs, ct) is { } list ? MessageRef.Of(MessageText.TraceUpstreamLocked, list) : null;

    /// <summary>來源已取消，不能還原：帶第一筆看得到狀態與標題的來源，標題都看不到就不帶（階段 5 設計 §8.3 第 8 點）；看不到任何一筆來源的狀態時 null（#637）。</summary>
    public async Task<MessageRef?> UpstreamCancelledAsync(IReadOnlyList<TraceDoc> docs, CancellationToken ct)
    {
        var seen = (await SeenAsync(docs, ct)).Where(d => d.Record.StatusVisible).ToList();
        if (seen.Count == 0) return null;
        return seen.Select(d => d.Record.Title).FirstOrDefault(t => t is not null) is { } title
            ? MessageRef.Of(MessageText.RestoreUpstreamCancelled, title) : MessageRef.Of(MessageText.RestoreUpstreamCancelledHidden);
    }

    /// <summary>會減少鎖定上游履約量的寫入（s2g2，上游唯讀守衛第 5 種）：{0} 上游清單、{1} 履約欄位名稱；看不到任何一筆上游的狀態時 null。</summary>
    public async Task<MessageRef?> UpstreamReducedAsync(IReadOnlyList<TraceDoc> docs, I18nText fieldLabel, CancellationToken ct) =>
        await ListUpstreamAsync(docs, ct) is { } list ? MessageRef.Of(MessageText.TraceUpstreamLockedReduce, list, fieldLabel) : null;

    /// <summary>被下游追溯的明細列改了推得或複製的參照欄位（s2f 設計 §5 第 3 條）：{0} 列的項次、{1} 下游清單、{2} 欄位名稱。</summary>
    public async Task<MessageRef> LineFieldLockedAsync(int seq, IReadOnlyList<TraceDoc> downstream, I18nText fieldLabel, CancellationToken ct) =>
        MessageRef.Of(MessageText.TracedLineFieldLocked, seq, await ListDownstreamAsync(downstream, ct), fieldLabel);

    private async Task<MessageRef> DownstreamAsync(string key, IReadOnlyList<TraceDoc> docs, CancellationToken ct) =>
        MessageRef.Of(key, await ListDownstreamAsync(docs, ct));

    internal async Task<MessageJoin> ListDownstreamAsync(IReadOnlyList<TraceDoc> docs, CancellationToken ct)
    {
        var seen = await SeenAsync(docs, ct);
        var parts = Items(seen);
        if (docs.Count > seen.Count) parts.Add(MessageRef.Of(MessageText.TraceDownstreamHidden, docs.Count - seen.Count));
        return new MessageJoin(MessageText.ListSeparator, parts);
    }

    private async Task<MessageJoin?> ListUpstreamAsync(IReadOnlyList<TraceDoc> docs, CancellationToken ct)
    {
        var seen = (await SeenAsync(docs, ct)).Where(d => d.Record.StatusVisible).ToList();
        return seen.Count == 0 ? null : new MessageJoin(MessageText.ListSeparator, Items(seen));
    }

    private async Task<List<(Module Module, VisibleRecord Record)>> SeenAsync(IReadOnlyList<TraceDoc> docs, CancellationToken ct)
    {
        var found = new Dictionary<long, VisibleRecord>();
        foreach (var group in docs.GroupBy(d => d.Module.Id))
        {
            if (await gate.OpenForMessageAsync(group.First().Module, ct) is not { } view) continue;
            foreach (var (id, hit) in await view.ByIdsAsync(group.Select(d => d.Record.Id).ToList(), ct))
                if (hit.Record is { } record) found[id] = record;
        }
        return docs.Where(d => found.ContainsKey(d.Record.Id)).Select(d => (d.Module, found[d.Record.Id])).ToList();
    }

    private static List<MessageRef> Items(IReadOnlyList<(Module Module, VisibleRecord Record)> seen)
    {
        var parts = seen.Take(MaxListed).Select(d => Item(d.Module, d.Record)).ToList();
        if (seen.Count > MaxListed) parts.Add(MessageRef.Of(MessageText.TraceListMore, seen.Count));
        return parts;
    }

    private static MessageRef Item(Module module, VisibleRecord record)
    {
        object? state = null;
        if (record.StatusVisible && module.Workflow is { } wf
            && module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == wf.StatusFieldId) is { } statusField
            && wf.StateOf(record.VisibleValues) is { } optionId
            && statusField.Options.FirstOrDefault(o => o.Id == optionId) is { } option)
            state = option.LabelI18n;
        object name = module.NameI18n;
        return (record.Title, state) switch
        {
            ({ } t, { } s) => MessageRef.Of(MessageText.TraceListItem, name, t, s),
            ({ } t, null) => MessageRef.Of(MessageText.TraceListItemNoState, name, t),
            (null, { } s) => MessageRef.Of(MessageText.TraceListItemNoTitle, name, s),
            _ => MessageRef.Of(MessageText.TraceListItemNoState, name, "")
        };
    }
}
