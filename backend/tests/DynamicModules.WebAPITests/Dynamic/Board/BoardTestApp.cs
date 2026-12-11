using System.Reflection;
using System.Runtime.ExceptionServices;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Persistence.Repositories.Dynamic;
using Microsoft.Extensions.DependencyInjection;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;

namespace DynamicModules.WebAPITests.Dynamic.Board;

/// <summary>
/// 看板測試的主機：記錄 repository 外面包一層，可以排「下一次某個讀取回傳之後」要做的事（例如別人移動一張卡），
/// 用來重現讀欄版本、總數、卡片之間的並行寫入（審查 r2、r3 必修）。沒排就原樣轉呼叫，其他測試不受影響。
/// SQLite 用檔案資料庫（WAL，和正式站相同）：讀取快照開著時另一個請求仍能寫入；共享快取的記憶體資料庫會因表鎖而寫不進去。
/// </summary>
public sealed class BoardTestApp : TestApp
{
    public RepositoryHooks Hooks { get; } = new();

    public BoardTestApp() : base(fileDatabase: true) => ExtraServices = s =>
    {
        s.AddScoped<RecordRepository>();
        s.AddScoped(sp => RepositoryHookProxy.Wrap(sp.GetRequiredService<RecordRepository>(), Hooks));
    };
}

/// <summary>
/// 排動作：下一次呼叫 <see cref="IRecordRepository.VersionAsync"/> 或 <see cref="IRecordRepository.QueryAsync"/>、
/// 資料庫回傳之後、呼叫端繼續之前執行，每個排程只觸發一次。測試在 finally 呼叫 <see cref="Clear"/>，沒觸發的不留給下一個測試。
/// </summary>
public sealed class RepositoryHooks
{
    private Func<Task>? _afterVersion, _afterQuery;
    public void AfterVersion(Func<Task> action) => Interlocked.Exchange(ref _afterVersion, action);
    public void AfterQuery(Func<Task> action) => Interlocked.Exchange(ref _afterQuery, action);
    public void Clear()
    {
        Interlocked.Exchange(ref _afterVersion, null);
        Interlocked.Exchange(ref _afterQuery, null);
    }
    internal Func<Task>? TakeVersion() => Interlocked.Exchange(ref _afterVersion, null);
    internal Func<Task>? TakeQuery() => Interlocked.Exchange(ref _afterQuery, null);
}

public class RepositoryHookProxy : DispatchProxy
{
    private IRecordRepository _inner = null!;
    private RepositoryHooks _hooks = null!;

    public static IRecordRepository Wrap(IRecordRepository inner, RepositoryHooks hooks)
    {
        var proxy = Create<IRecordRepository, RepositoryHookProxy>();
        var self = (RepositoryHookProxy)(object)proxy;
        (self._inner, self._hooks) = (inner, hooks);
        return proxy;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        object? result;
        try { result = method!.Invoke(_inner, args); }
        catch (TargetInvocationException e) when (e.InnerException is not null) { ExceptionDispatchInfo.Throw(e.InnerException); throw; }
        return method.Name switch
        {
            nameof(IRecordRepository.VersionAsync) => (object)AfterAsync((Task<RecordSetVersion>)result!, _hooks.TakeVersion),
            nameof(IRecordRepository.QueryAsync) => AfterAsync((Task<(List<Record> items, int total)>)result!, _hooks.TakeQuery),
            _ => result
        };
    }

    private static async Task<T> AfterAsync<T>(Task<T> call, Func<Func<Task>?> take)
    {
        var value = await call;
        if (take() is { } action)
        {
            // 另起一個不帶目前請求環境的工作，像另一位使用者的請求
            Task run;
            using (ExecutionContext.SuppressFlow()) run = Task.Run(action);
            await run;
        }
        return value;
    }
}
