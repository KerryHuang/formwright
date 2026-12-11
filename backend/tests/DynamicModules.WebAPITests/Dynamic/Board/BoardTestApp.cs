using System.Reflection;
using System.Runtime.ExceptionServices;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Persistence.Repositories.Dynamic;
using Microsoft.Extensions.DependencyInjection;

namespace DynamicModules.WebAPITests.Dynamic.Board;

/// <summary>
/// 看板測試的主機：記錄 repository 外面包一層，可以排「下一次算完欄版本之後」要做的事（例如別人移走一張卡），
/// 用來重現版本檢查與分頁讀取之間的並行寫入（審查 r2 必修）。沒排就原樣轉呼叫，其他測試不受影響。
/// </summary>
public sealed class BoardTestApp : TestApp
{
    public AfterNextVersion AfterVersion { get; } = new();

    public BoardTestApp() => ExtraServices = s =>
    {
        s.AddScoped<RecordRepository>();
        s.AddScoped(sp => VersionHookProxy.Wrap(sp.GetRequiredService<RecordRepository>(), AfterVersion));
    };
}

/// <summary>排一次動作：下一次 <see cref="IRecordRepository.VersionAsync"/> 回傳之後、呼叫端繼續之前執行，只觸發一次。</summary>
public sealed class AfterNextVersion
{
    private Func<Task>? _pending;
    public void Arm(Func<Task> action) => Interlocked.Exchange(ref _pending, action);
    internal Func<Task>? Take() => Interlocked.Exchange(ref _pending, null);
}

public class VersionHookProxy : DispatchProxy
{
    private IRecordRepository _inner = null!;
    private AfterNextVersion _hook = null!;

    public static IRecordRepository Wrap(IRecordRepository inner, AfterNextVersion hook)
    {
        var proxy = Create<IRecordRepository, VersionHookProxy>();
        var self = (VersionHookProxy)(object)proxy;
        (self._inner, self._hook) = (inner, hook);
        return proxy;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        object? result;
        try { result = method!.Invoke(_inner, args); }
        catch (TargetInvocationException e) when (e.InnerException is not null) { ExceptionDispatchInfo.Throw(e.InnerException); throw; }
        return method.Name == nameof(IRecordRepository.VersionAsync) ? AfterAsync((Task<RecordSetVersion>)result!) : result;
    }

    private async Task<RecordSetVersion> AfterAsync(Task<RecordSetVersion> version)
    {
        var v = await version;
        if (_hook.Take() is { } action)
        {
            // 另起一個不帶目前請求環境的工作，像另一位使用者的請求
            Task run;
            using (ExecutionContext.SuppressFlow()) run = Task.Run(action);
            await run;
        }
        return v;
    }
}
