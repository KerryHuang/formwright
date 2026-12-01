using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Observability;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DynamicModules.Application.Dynamic.OpsService.Incidents;

/// <summary>
/// 請求路徑來源（伺服器 500、前端錯誤）的收件匣（維運設計 §17.2.3、O2-T5）：<see cref="Post"/> 只放進記憶體，
/// 同指紋合併成「次數＋最近一筆樣本＋最近版本」，不擋呼叫端，不在請求裡寫資料庫。
/// </summary>
public interface IIncidentInbox
{
    void Post(IncidentSignal signal);
}

public sealed class IncidentInbox : IIncidentInbox
{
    /// <summary>最多累積幾筆（同指紋同方向合併成一筆；技術限制，§17.9），滿了丟最舊的。</summary>
    public const int MaxFingerprints = 1000;

    private readonly object _sync = new();
    private readonly LinkedList<IncidentSignal> _entries = new();
    /// <summary>每個指紋最新的那一筆。</summary>
    private readonly Dictionary<string, LinkedListNode<IncidentSignal>> _latest = new(StringComparer.Ordinal);

    public int Count
    {
        get { lock (_sync) return _entries.Count; }
    }

    public void Post(IncidentSignal signal)
    {
        lock (_sync) Add(signal);
    }

    /// <summary>
    /// 把寫不進去的批次放回：在同一把鎖內排到這段期間新進來的訊號前面（先後順序不能倒），超過上限照樣丟最舊的。
    /// </summary>
    public void PutBack(IEnumerable<IncidentSignal> unwritten)
    {
        lock (_sync)
        {
            var arrived = _entries.ToList();
            _entries.Clear();
            _latest.Clear();
            foreach (var signal in unwritten.Concat(arrived)) Add(signal);
        }
    }

    private void Add(IncidentSignal signal)
    {
        // 發生與恢復（Recovered）不能互相合併，否則先後順序不見，事件會停在錯的狀態：只併進同指紋最新、而且同方向的那一筆
        if (_latest.TryGetValue(signal.Fingerprint, out var node) && node.Value.Recovered == signal.Recovered)
        {
            // 次數累加；樣本、版本、時間取較新的那一筆
            var newer = signal.OccurredUtc >= node.Value.OccurredUtc ? signal : node.Value;
            node.Value = newer with { Count = node.Value.Count + signal.Count, Sample = newer.Sample ?? node.Value.Sample };
            return;
        }
        if (_entries.Count >= MaxFingerprints)
        {
            var oldest = _entries.First!;
            _entries.RemoveFirst();
            if (_latest[oldest.Value.Fingerprint] == oldest) _latest.Remove(oldest.Value.Fingerprint);
            OpsMetrics.IncidentsDropped.Add(1);
        }
        _latest[signal.Fingerprint] = _entries.AddLast(signal);
    }

    /// <summary>取走目前累積的全部訊號（依進來的順序）。</summary>
    public List<IncidentSignal> Drain()
    {
        lock (_sync)
        {
            var all = _entries.ToList();
            _entries.Clear();
            _latest.Clear();
            return all;
        }
    }
}

/// <summary>
/// 把收件匣累積的訊號交給 <see cref="IncidentRecorder"/>：每筆訊號一個交易型請求（經寫入閘門）。寫不進去（忙碌、唯讀、斷線）
/// 或提交結果不明時放回收件匣下一輪再試（次數可能多算一次，§17.2.3）。WebAPI 的 IncidentInboxFlusher 每 5 秒呼叫一次。
/// </summary>
public sealed class IncidentInboxDrain(IncidentInbox inbox, IServiceScopeFactory scopes, ILogger<IncidentInboxDrain> logger)
{
    private readonly SemaphoreSlim _single = new(1, 1);

    public async Task<int> FlushAsync(CancellationToken ct)
    {
        await _single.WaitAsync(ct);
        try
        {
            var written = 0;
            var batch = inbox.Drain();
            for (var i = 0; i < batch.Count; i++)
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var result = await scope.ServiceProvider.GetRequiredService<ISender>().Send(new RecordIncidentSignalRequest(batch[i]), ct);
                    if (!result.IsSuccess) throw new InvalidOperationException(result.Message ?? result.Code ?? "寫入失敗");
                    written++;
                }
                catch (Exception e)
                {
                    logger.LogWarning(e, "維運事件寫不進資料庫，留在收件匣下一輪再試：{Fingerprint}", batch[i].Fingerprint);
                    // 這一筆與後面還沒送的都放回去
                    inbox.PutBack(batch.Skip(i));
                    if (e is OperationCanceledException && ct.IsCancellationRequested) throw;
                    break;
                }
            }
            return written;
        }
        finally
        {
            _single.Release();
        }
    }
}

/// <summary>寫一個事件訊號（交易內呼叫 <see cref="IncidentRecorder"/>）。</summary>
public sealed record RecordIncidentSignalRequest(IncidentSignal Signal) : IRequest<ServiceResult>, ITransactionalRequest;

public sealed record IncidentRecordResult(IncidentTransition Transition, long? IncidentId);

public sealed class RecordIncidentSignalHandler(IncidentRecorder recorder) : IRequestHandler<RecordIncidentSignalRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(RecordIncidentSignalRequest request, CancellationToken ct)
    {
        var (transition, id) = await recorder.RecordAsync(request.Signal, ct);
        return ServiceResult.Success(new IncidentRecordResult(transition, id));
    }
}
