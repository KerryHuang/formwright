using DynamicModules.Application.Common.Security;

namespace DynamicModules.Application.Common.Visibility;

/// <summary>
/// 排程的內部執行（vg1 設計 §5.1、T-03）：訊息只進執行紀錄、不回給任何人，所以可以帶完整原因。每個 scope 一份，預設不成立。
/// <see cref="Enter"/> 是 internal，只有事件排程在自己建立的 scope 裡呼叫（架構測試 VG-A4 把關）；HTTP、MCP、DTO 都指定不了。
/// 沒有使用者身分本身不代表排程——遺失身分的呼叫一律當成看不到。
/// </summary>
public sealed class ScheduledRun
{
    private int _depth;

    public bool Active => _depth > 0;

    internal IDisposable Enter()
    {
        _depth++;
        return new Scope(this);
    }

    private sealed class Scope(ScheduledRun run) : IDisposable
    {
        private bool _done;

        public void Dispose()
        {
            if (_done) return;
            _done = true;
            run._depth--;
        }
    }
}

/// <summary>
/// 誰在看（vg1 設計 §5.1）：讀者一律是原操作者。系統身分的寫入（事件效果、簽核、自動轉移）途中要替讀者判斷時，暫時離開系統身分，結束（含例外）還原。
/// 沒有使用者代號時一律讀不到，唯一例外是排程的內部執行組訊息；身分不是使用者（資料饋送「feed:…」）時由守衛查不到權限而讀不到。
/// 關卡與狀態的可修改群組（訊息判斷）共用這一份。
/// </summary>
public sealed class ReaderContext(ICurrentUser user, ISystemIdentity system, ScheduledRun run)
{
    /// <summary>替指定的使用者判斷（<see cref="RecipientGates"/>）：不在系統身分、也不是排程的內部執行。</summary>
    internal static ReaderContext Of(ICurrentUser user) => new(user, new SystemIdentity(), new ScheduledRun());

    /// <summary>以讀者的身分執行；讀不到時不執行、回預設值（null、false）。</summary>
    /// <param name="forMessage">組訊息用：排程的內部執行以完整權限判斷。讀資料用時排程同樣讀不到。</param>
    public async Task<T?> ReadAsync<T>(bool forMessage, Func<Task<T?>> read)
    {
        if (string.IsNullOrEmpty(user.UserId))
        {
            if (!forMessage || !run.Active) return default;
            using var full = system.Enter(null);
            return await read();
        }
        using var asOperator = system.Active ? system.Suspend() : null;
        return await read();
    }
}
