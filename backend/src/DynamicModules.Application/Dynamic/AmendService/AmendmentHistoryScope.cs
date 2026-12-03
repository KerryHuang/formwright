namespace DynamicModules.Application.Dynamic.AmendService;

/// <summary>
/// 請求範圍的「目前變更紀錄」（s2f 設計 §4.6）：變更中存檔的歷程列記下 AmendmentId，歷程畫面才能標「第 N 次變更」。
/// 設定只包住那一次寫入，離開即還原成外層的值（巢狀時還原原值，同 <see cref="RecordService.HistoryCause"/>）。
/// </summary>
public sealed class AmendmentHistoryScope
{
    private readonly Stack<long> _stack = new();

    public long? Current => _stack.Count > 0 ? _stack.Peek() : null;

    public IDisposable Enter(long amendmentId)
    {
        _stack.Push(amendmentId);
        return new Scope(_stack);
    }

    private sealed class Scope(Stack<long> stack) : IDisposable
    {
        private bool _done;

        public void Dispose()
        {
            if (_done) return;
            _done = true;
            stack.Pop();
        }
    }
}
