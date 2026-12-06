namespace DynamicModules.Application.Common.Security;

/// <summary>
/// 事件效果的系統身分（設計 §4.2）：進入期間，存取守衛對目標模組回傳完整權限（不看動作權限、資料範圍、欄位隱藏與唯讀），
/// 新增的記錄擁有者改為指定的人（來源記錄的擁有者）。稽核欄位仍記觸發的使用者。每個請求（scope）一份，可巢狀。
/// </summary>
public interface ISystemIdentity
{
    bool Active { get; }
    string? OwnerUserId { get; }
    IDisposable Enter(string? ownerUserId);

    /// <summary>
    /// 暫時離開系統身分，期間的授權回到目前使用者（原操作者）；Dispose 還原。用在系統寫入途中要替操作者查資料的地方
    /// （s2g5 D-128：自動分配的建議查詢以原操作者解析讀權、範圍與遮罩，最終審查 F權2）。
    /// </summary>
    IDisposable Suspend();
}

public sealed class SystemIdentity : ISystemIdentity
{
    private readonly Stack<string?> _owners = new();

    public bool Active => _owners.Count > 0;
    public string? OwnerUserId => _owners.Count > 0 ? _owners.Peek() : null;

    public IDisposable Enter(string? ownerUserId)
    {
        _owners.Push(ownerUserId);
        return new Scope(_owners);
    }

    public IDisposable Suspend()
    {
        var saved = _owners.ToArray();   // 由頂到底
        _owners.Clear();
        return new Restore(_owners, saved);
    }

    private sealed class Restore(Stack<string?> owners, string?[] saved) : IDisposable
    {
        private bool _done;

        public void Dispose()
        {
            if (_done) return;
            _done = true;
            owners.Clear();
            for (var i = saved.Length - 1; i >= 0; i--) owners.Push(saved[i]);
        }
    }

    private sealed class Scope(Stack<string?> owners) : IDisposable
    {
        private bool _done;

        public void Dispose()
        {
            if (_done) return;
            _done = true;
            owners.Pop();
        }
    }
}
