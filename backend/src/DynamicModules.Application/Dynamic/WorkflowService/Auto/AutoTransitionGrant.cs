namespace DynamicModules.Application.Dynamic.WorkflowService.Auto;

/// <summary>
/// 自動轉移執行器的單筆授權（s2e 設計 §4.9「寫入」「權限與操作者」，複審 R2）：只包住執行器那一筆狀態寫入，離開（成功或例外）即還原。
/// <see cref="WorkflowEnforcer.CheckAsync"/> 只對授權裡的那筆記錄、那個方向放行自動轉移；手動、系統身分、事件、外掛都沒有授權。
/// 不看 <c>ISystemIdentity.Active</c>。每個請求（scope）一份，可巢狀。
/// </summary>
public sealed class AutoTransitionGrant
{
    private readonly Stack<(long RecordId, long From, long To)> _grants = new();

    public bool Allows(long recordId, long from, long to) =>
        _grants.Count > 0 && _grants.Peek() is var g && g.RecordId == recordId && g.From == from && g.To == to;

    public IDisposable Enter(long recordId, long from, long to)
    {
        _grants.Push((recordId, from, to));
        return new Scope(_grants);
    }

    private sealed class Scope(Stack<(long, long, long)> grants) : IDisposable
    {
        private bool _done;

        public void Dispose()
        {
            if (_done) return;
            _done = true;
            grants.Pop();
        }
    }
}
