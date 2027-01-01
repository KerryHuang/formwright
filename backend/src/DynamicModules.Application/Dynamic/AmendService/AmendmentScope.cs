using DynamicModules.Domain.Amendments;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.AmendService;

/// <summary>結束的變更：紀錄本身、進入時的快照與算出的差異（調和讀它）。</summary>
public sealed record ClosedAmendment(RecordAmendment Row, AmendmentSnapshot Before, AmendmentDiffData Diff);

/// <summary>這次請求開啟與結束的變更紀錄，給同一請求後段（調和、回應）讀。每個請求一份。</summary>
public class AmendmentScope : Common.IPerRequestState
{
    private readonly Dictionary<long, RecordAmendment> _opened = [];
    private readonly Dictionary<long, ClosedAmendment> _closed = [];

    void Common.IPerRequestState.BeginRequest()
    {
        _opened.Clear();
        _closed.Clear();
    }

    public void Opened(long recordId, RecordAmendment amendment) => _opened[recordId] = amendment;

    public RecordAmendment? OpenedFor(long recordId) => _opened.GetValueOrDefault(recordId);

    public void Closed(long recordId, ClosedAmendment closed) => _closed[recordId] = closed;

    public ClosedAmendment? ClosedFor(long recordId) => _closed.GetValueOrDefault(recordId);

    /// <summary>調和要通知但通知群組沒有成員：改寫差異的旗標（追蹤中的實體，由呼叫端存檔）。</summary>
    public void MarkNotifyGroupsEmpty(long recordId)
    {
        if (!_closed.TryGetValue(recordId, out var c)) return;
        var diff = c.Diff with { NotifyGroupsEmpty = true };
        c.Row.DiffJson = AmendmentDiffData.Serialize(diff);
        _closed[recordId] = c with { Diff = diff };
    }
}
