using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Common.Security;

/// <summary>
/// 權限結果的世代（#638）：scoped 服務把權限結果記在欄位裡時，用它判斷還是不是同一個請求。同一個 scope 可能連送多個請求
/// （MCP 先讀再改、複製記錄、Demo 產生器），中途撤權或給回，下一個請求就要重算；請求裡再送的請求沿用外層的世代，前後答案一致也不多查。
/// 日誌被清掉（<see cref="IWriteJournal.Clear"/>）同樣算換了請求。
/// </summary>
public sealed class GrantEpoch(IWriteJournal journal)
{
    private int _depth;
    private int _count;

    private (int Requests, int Journal) Current => (_count, journal.Generation);

    /// <summary>不在任何請求裡（下一次 <see cref="Enter"/> 是最外層）。</summary>
    public bool Idle => _depth == 0;

    /// <summary>進入一個請求。最外層的進入與離開各換一代；離開也換，請求之間直接用服務的人才不會拿到上一個請求的結果。</summary>
    public IDisposable Enter()
    {
        if (_depth++ == 0) _count++;
        return new Exit(this);
    }

    /// <summary>和 <paramref name="seen"/> 記的世代不同時回 true 並更新它；呼叫端據此清掉自己的快取。</summary>
    public bool Moved(ref (int, int)? seen)
    {
        if (seen == Current) return false;
        seen = Current;
        return true;
    }

    /// <summary>
    /// 同 <see cref="Moved"/>，只看請求、不看日誌：給記住模組定義的服務用，和 <see cref="IUnitOfWork.ForgetDefinitions"/> 放掉定義的時機一致；
    /// 查得多的快取（彙總來源、凍結欄位、政策）也用它，Demo 產生器在同一個請求裡逐步清日誌時才不會每步重查。
    /// </summary>
    public bool RequestChanged(ref int? seen)
    {
        if (seen == _count) return false;
        seen = _count;
        return true;
    }

    private sealed class Exit(GrantEpoch owner) : IDisposable
    {
        private bool _left;

        public void Dispose()
        {
            if (_left) return;
            _left = true;
            if (--owner._depth == 0) owner._count++;
        }
    }
}
