using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.TraceService;

/// <summary>
/// 追溯守衛的訊息（s2e 設計 §4.7「判斷與訊息分開」）：判斷看全部，訊息只列操作者可讀的記錄（模組 Read＋資料範圍）：
/// 模組名稱、單據標題、目前狀態，最多 <see cref="MaxListed"/> 筆；標題、狀態各自依欄位可見性，看不到的不輸出。
/// 不可讀的合計成一句「另有 N 筆你無權檢視的……」。片段一律是訊息鍵，不在程式裡拼中文。
/// </summary>
public sealed class TraceMessages(IRecordRepository records, IModuleRepository modules, IDynamicAccessGuard guard)
{
    /// <summary>訊息最多列出的筆數（可寫死清單：訊息長度的技術限制，s2e 設計 §6）。</summary>
    public const int MaxListed = 20;

    public Task<MessageRef> DownstreamExistsAsync(IReadOnlyList<TraceDoc> docs, CancellationToken ct) =>
        BuildAsync(MessageText.TraceDownstreamExists, MessageText.TraceDownstreamHidden, docs, ct);

    public Task<MessageRef> DownstreamExistsDeleteAsync(IReadOnlyList<TraceDoc> docs, CancellationToken ct) =>
        BuildAsync(MessageText.TraceDownstreamExistsDelete, MessageText.TraceDownstreamHidden, docs, ct);

    public Task<MessageRef> UpstreamLockedAsync(IReadOnlyList<TraceDoc> docs, CancellationToken ct) =>
        BuildAsync(MessageText.TraceUpstreamLocked, MessageText.TraceUpstreamHidden, docs, ct);

    /// <summary>會減少鎖定上游履約量的寫入（s2g2，上游唯讀守衛第 5 種）：{0} 上游清單、{1} 履約欄位名稱。</summary>
    public async Task<MessageRef> UpstreamReducedAsync(IReadOnlyList<TraceDoc> docs, I18nText fieldLabel, CancellationToken ct) =>
        MessageRef.Of(MessageText.TraceUpstreamLockedReduce, await ListAsync(MessageText.TraceUpstreamHidden, docs, ct), fieldLabel);

    /// <summary>被下游追溯的明細列改了推得或複製的參照欄位（s2f 設計 §5 第 3 條）：{0} 列的項次、{1} 下游清單、{2} 欄位名稱。</summary>
    public async Task<MessageRef> LineFieldLockedAsync(int seq, IReadOnlyList<TraceDoc> downstream, I18nText fieldLabel, CancellationToken ct) =>
        MessageRef.Of(MessageText.TracedLineFieldLocked, seq, await ListAsync(MessageText.TraceDownstreamHidden, downstream, ct), fieldLabel);

    private async Task<MessageRef> BuildAsync(string key, string hiddenKey, IReadOnlyList<TraceDoc> docs, CancellationToken ct) =>
        MessageRef.Of(key, await ListAsync(hiddenKey, docs, ct));

    internal async Task<MessageJoin> ListAsync(string hiddenKey, IReadOnlyList<TraceDoc> docs, CancellationToken ct)
    {
        var items = new List<MessageRef>();
        var readable = 0;
        var hidden = 0;
        foreach (var doc in docs)
        {
            if (await RecordReadGate.ReadAsync(doc.Record.Id, records, modules, guard, ct) is not { } read)
            {
                hidden++;
                continue;
            }
            readable++;
            if (items.Count < MaxListed) items.Add(Item(read));
        }
        var parts = new List<MessageRef>(items);
        if (readable > MaxListed) parts.Add(MessageRef.Of(MessageText.TraceListMore, readable));
        if (hidden > 0) parts.Add(MessageRef.Of(hiddenKey, hidden));
        return new MessageJoin(MessageText.ListSeparator, parts);
    }

    private static MessageRef Item(RecordRead read)
    {
        var module = read.Module;
        var title = module.TitleVisibleTo(read.Read) ? read.Record.Title : null;
        object? state = null;
        if (module.Workflow is { } wf
            && module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == wf.StatusFieldId) is { } statusField
            && read.Read.CanSee(statusField)
            && wf.StateOf(RecordValueProcessor.Parse(read.Record.ValuesJson)) is { } optionId
            && statusField.Options.FirstOrDefault(o => o.Id == optionId) is { } option)
            state = option.LabelI18n;
        object name = module.NameI18n;
        return (title, state) switch
        {
            ({ } t, { } s) => MessageRef.Of(MessageText.TraceListItem, name, t, s),
            ({ } t, null) => MessageRef.Of(MessageText.TraceListItemNoState, name, t),
            (null, { } s) => MessageRef.Of(MessageText.TraceListItemNoTitle, name, s),
            _ => MessageRef.Of(MessageText.TraceListItemNoState, name, "")
        };
    }
}
