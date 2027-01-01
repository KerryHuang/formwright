using DynamicModules.Application.Common;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.PlanService;

/// <summary>
/// 寫入許可（s4p 設計 §8.3）：計畫的執行紀錄只有拿到它的那一次新增寫得進去。只由 <see cref="PlanRunner"/> 在程式內發給、
/// 綁定那個計畫的兩個紀錄模組，Dispose 就失效；不在任何請求內容裡，外部帶不進來。系統身分不豁免。
/// </summary>
public sealed class PlanWritePermit : IPerRequestState
{
    private long? _header, _lines;
    private readonly HashSet<long> _written = [];

    internal IDisposable Grant(PlanRunLog log)
    {
        if (_header is not null) throw new InvalidOperationException("計畫的寫入許可不能巢狀");
        (_header, _lines) = (log.Header.Id, log.Lines.Id);
        return new Release(this);
    }

    public bool Allows(long moduleId) => _header == moduleId || _lines == moduleId;

    /// <summary>持有許可時寫下的紀錄（表頭與明細）；寫入後盾據此分辨是不是計畫自己寫的。</summary>
    internal void Written(IEnumerable<long> recordIds) => _written.UnionWith(recordIds);
    public bool IsWritten(long recordId) => _written.Contains(recordId);

    /// <summary>只忘掉寫過的紀錄；許可本身由 <see cref="Grant"/> 的 Dispose 收回。</summary>
    void IPerRequestState.BeginRequest() => _written.Clear();

    private sealed class Release(PlanWritePermit owner) : IDisposable
    {
        public void Dispose() => (owner._header, owner._lines) = (null, null);
    }
}

/// <summary>一張產出的單據，等寫入後階段跑完再補基準。</summary>
public sealed record PendingPlanOutput(string PlanKey, long RunRecordId, Module Target, long RecordId, IReadOnlyList<long> RunLineIds);

/// <summary>這次請求裡的計畫執行（一個請求一份）：外層據此把自動動作超額換成計畫的訊息，並在最後補產出的基準。</summary>
public sealed class PlanRunState : IPerRequestState
{
    /// <summary>已開始產出；null 表示這個請求不是計畫執行。</summary>
    public int? OutputCount { get; internal set; }
    internal List<PendingPlanOutput> Pending { get; } = [];
    /// <summary>執行身分與觸發方式：排程執行時由排程的請求設定，手動時是 null。</summary>
    internal DateOnly? ScheduledDate { get; set; }

    void IPerRequestState.BeginRequest()
    {
        (OutputCount, ScheduledDate) = (null, null);
        Pending.Clear();
    }
}
