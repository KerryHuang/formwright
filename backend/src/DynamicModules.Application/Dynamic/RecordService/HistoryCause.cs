namespace DynamicModules.Application.Dynamic.RecordService;

/// <summary>歷程來由（<see cref="Domain.Entities.Dynamic.HistoryCauses"/>）、操作識別、觸發記錄。</summary>
public sealed record HistoryCauseInfo(string Cause, string? OperationId, long? TriggerRecordId);

/// <summary>
/// 請求範圍的歷程來由（s2e 設計 §4.9「寫入管道」）：自動轉移執行器、補連動在寫入前設定，<see cref="RecordHistoryWriter"/> 寫歷程列時讀它；
/// 設定只包住那一次寫入，離開即還原成外層的值（巢狀時還原成原值，不一律清空）。沒設定時三欄為空。
/// </summary>
public sealed class HistoryCause
{
    private readonly Stack<HistoryCauseInfo> _stack = new();

    public HistoryCauseInfo? Current => _stack.Count > 0 ? _stack.Peek() : null;

    public IDisposable Enter(HistoryCauseInfo info)
    {
        _stack.Push(info);
        return new Scope(_stack);
    }

    private sealed class Scope(Stack<HistoryCauseInfo> stack) : IDisposable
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
