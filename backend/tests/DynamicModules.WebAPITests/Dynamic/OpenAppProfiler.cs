using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 開啟、升版應用程式的量測工具（pf1 設計 §4.1）：只掛在量測用的測試主機上，正式路徑不變、沒有額外成本。
/// 依 MediatR 請求類型、repository 與工作單元方法累計次數、含子項耗時與自身耗時（扣掉巢狀的請求與方法），
/// 並把資料庫命令的次數與耗時歸到當時最內層的請求或方法。
/// </summary>
internal sealed class OpenAppProfiler
{
    internal sealed class Frame(string name, Frame? parent)
    {
        public string Name { get; } = name;
        public Frame? Parent { get; } = parent;
        public long ChildTicks;
    }

    internal sealed class Stat
    {
        public long Count, Inclusive, Exclusive, DbCount, DbTicks;
    }

    private readonly AsyncLocal<Frame?> _current = new();
    private readonly ConcurrentDictionary<string, Stat> _stats = new();
    private long _dbCount, _dbTicks;

    public bool Enabled { get; set; } = true;

    public void Reset()
    {
        _stats.Clear();
        Interlocked.Exchange(ref _dbCount, 0);
        Interlocked.Exchange(ref _dbTicks, 0);
    }

    public IReadOnlyDictionary<string, Stat> Stats => _stats;
    public long DbCount => Interlocked.Read(ref _dbCount);
    public TimeSpan DbTime => Stopwatch.GetElapsedTime(0, Interlocked.Read(ref _dbTicks));

    /// <summary>把量測掛上主機：管線最外層的計時 behavior、repository 與工作單元的代理、資料庫命令攔截器。</summary>
    public void Attach(TestApp app)
    {
        app.Interceptors.Add(new CommandCounter(this));
        var previous = app.ExtraServices;
        app.ExtraServices = s =>
        {
            previous?.Invoke(s);
            s.AddSingleton(this);
            // MediatR 依註冊順序由外到內：插在第一個 behavior 之前，量到的是含整條管線的時間
            var first = s.TakeWhile(d => d.ServiceType != typeof(IPipelineBehavior<,>)).Count();
            s.Insert(first, ServiceDescriptor.Transient(typeof(IPipelineBehavior<,>), typeof(TimingBehavior<,>)));
            foreach (var d in s.Where(d => d.Lifetime == ServiceLifetime.Scoped && d.ImplementationType is not null && d.ServiceType.IsInterface
                         && (d.ServiceType.Namespace == typeof(IModuleRepository).Namespace)).ToList())
            {
                var index = s.IndexOf(d);
                var implementation = d.ImplementationType!;
                var service = d.ServiceType;
                s[index] = ServiceDescriptor.Scoped(service, sp => Wrap(service, ActivatorUtilities.CreateInstance(sp, implementation)));
            }
        };
    }

    private object Wrap(Type service, object target)
    {
        var proxy = DispatchProxy.Create(service, typeof(TimingProxy));
        ((TimingProxy)proxy).Init(this, target, service.Name);
        return proxy;
    }

    internal (Frame Frame, long Start, Frame? Saved) Enter(string name)
    {
        var saved = _current.Value;
        var frame = new Frame(name, saved);
        _current.Value = frame;
        return (frame, Stopwatch.GetTimestamp(), saved);
    }

    /// <summary>回到進入前的目前項目；非同步方法在送出呼叫後立刻回復（完成時的接續在別的執行內容，改不到呼叫端）。</summary>
    internal void Restore((Frame Frame, long Start, Frame? Saved) token) => _current.Value = token.Saved;

    internal void Leave((Frame Frame, long Start, Frame? Saved) token)
    {
        var elapsed = Stopwatch.GetTimestamp() - token.Start;
        if (token.Frame.Parent is { } parent) Interlocked.Add(ref parent.ChildTicks, elapsed);
        var stat = _stats.GetOrAdd(token.Frame.Name, _ => new Stat());
        lock (stat)
        {
            stat.Count++;
            stat.Inclusive += elapsed;
            stat.Exclusive += elapsed - token.Frame.ChildTicks;
        }
    }

    private void Db(long ticks)
    {
        Interlocked.Increment(ref _dbCount);
        Interlocked.Add(ref _dbTicks, ticks);
        var stat = _stats.GetOrAdd(_current.Value?.Name ?? "(外層)", _ => new Stat());
        lock (stat)
        {
            stat.DbCount++;
            stat.DbTicks += ticks;
        }
    }

    /// <summary>依自身耗時排序的前 N 名。</summary>
    public string Report(string title, TimeSpan wall, int top = 15)
    {
        static double Ms(long ticks) => Stopwatch.GetElapsedTime(0, ticks).TotalMilliseconds;
        var sb = new StringBuilder();
        sb.AppendLine($"== {title}：總耗時 {wall.TotalMilliseconds:F0} ms；資料庫命令 {DbCount} 次、{DbTime.TotalMilliseconds:F0} ms ==");
        sb.AppendLine("名次 | 項目 | 次數 | 自身 ms | 含子項 ms | 資料庫命令次數 | 資料庫 ms");
        var rank = 0;
        foreach (var (name, s) in _stats.OrderByDescending(x => x.Value.Exclusive).Take(top))
            sb.AppendLine($"{++rank} | {name} | {s.Count} | {Ms(s.Exclusive):F0} | {Ms(s.Inclusive):F0} | {s.DbCount} | {Ms(s.DbTicks):F0}");
        return sb.ToString();
    }

    internal sealed class TimingBehavior<TReq, TRes>(OpenAppProfiler profiler) : IPipelineBehavior<TReq, TRes> where TReq : notnull
    {
        public async Task<TRes> Handle(TReq request, RequestHandlerDelegate<TRes> next, CancellationToken ct)
        {
            if (!profiler.Enabled) return await next();
            var token = profiler.Enter(typeof(TReq).Name);
            try { return await next(); }
            finally
            {
                profiler.Restore(token);
                profiler.Leave(token);
            }
        }
    }

    /// <summary>repository 與工作單元的代理：非同步方法量到 Task 完成為止。</summary>
    public class TimingProxy : DispatchProxy
    {
        private OpenAppProfiler _profiler = null!;
        private object _target = null!;
        private string _prefix = "";

        internal void Init(OpenAppProfiler profiler, object target, string prefix)
        {
            _profiler = profiler;
            _target = target;
            _prefix = prefix;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (!_profiler.Enabled) return Call(method!, args);
            var token = _profiler.Enter($"{_prefix}.{method!.Name}");
            object? result;
            try { result = Call(method, args); }
            catch
            {
                _profiler.Restore(token);
                _profiler.Leave(token);
                throw;
            }
            _profiler.Restore(token);
            if (result is Task task)
            {
                task.ContinueWith(_ => _profiler.Leave(token), TaskContinuationOptions.ExecuteSynchronously);
                return result;
            }
            _profiler.Leave(token);
            return result;
        }

        private object? Call(MethodInfo method, object?[]? args)
        {
            try { return method.Invoke(_target, args); }
            catch (TargetInvocationException e) when (e.InnerException is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw();
                throw;
            }
        }
    }

    private sealed class CommandCounter(OpenAppProfiler profiler) : DbCommandInterceptor
    {
        private readonly ConditionalWeakTable<DbCommand, StrongBox<long>> _started = new();

        private void Start(DbCommand command)
        {
            if (!profiler.Enabled) return;
            _started.AddOrUpdate(command, new StrongBox<long>(Stopwatch.GetTimestamp()));
        }

        private void End(DbCommand command)
        {
            if (_started.TryGetValue(command, out var start))
            {
                _started.Remove(command);
                profiler.Db(Stopwatch.GetTimestamp() - start.Value);
            }
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        { Start(command); return result; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        { Start(command); return ValueTask.FromResult(result); }

        public override DbDataReader ReaderExecuted(DbCommand command, CommandExecutedEventData eventData, DbDataReader result)
        { End(command); return result; }

        public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData, DbDataReader result,
            CancellationToken ct = default)
        { End(command); return ValueTask.FromResult(result); }

        public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        { Start(command); return result; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken ct = default)
        { Start(command); return ValueTask.FromResult(result); }

        public override int NonQueryExecuted(DbCommand command, CommandExecutedEventData eventData, int result)
        { End(command); return result; }

        public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData, int result,
            CancellationToken ct = default)
        { End(command); return ValueTask.FromResult(result); }

        public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
        { Start(command); return result; }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<object> result, CancellationToken ct = default)
        { Start(command); return ValueTask.FromResult(result); }

        public override object? ScalarExecuted(DbCommand command, CommandExecutedEventData eventData, object? result)
        { End(command); return result; }

        public override ValueTask<object?> ScalarExecutedAsync(DbCommand command, CommandExecutedEventData eventData, object? result,
            CancellationToken ct = default)
        { End(command); return ValueTask.FromResult(result); }
    }
}
