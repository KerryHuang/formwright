using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Domain.Repositories.Dynamic;
using Microsoft.Extensions.DependencyInjection;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 記錄 repository（#539 起含任務 repository 的記錄 stub）包一層的測試主機（#525 修正第一、二輪）：<see cref="AfterScopeCheck"/> 設定時，<see cref="HookMethods"/> 裡的查詢
/// 一碰到那筆記錄、查詢完成後就執行一次動作，模擬「這次查詢之後、下一次查詢之前」另一筆交易改了記錄（改主體、改值）。
/// 讀者路徑若把範圍判斷與取值拆成兩次查詢，就會讀到改動後或改動前不該看到的值。沒設定時原樣轉呼叫。
/// </summary>
public sealed class ScopeHookApp : TestApp
{
    public (long Id, Action Act)? AfterScopeCheck { get; set; }

    /// <summary>會觸發掛鉤的 repository 方法名稱；預設是兩種帶範圍的查詢。</summary>
    public HashSet<string> HookMethods { get; set; } = [nameof(IRecordRepository.ListVisibleIdsAsync), nameof(IRecordRepository.ListInScopeAsync)];

    /// <summary>true 時不看查詢有沒有碰到那筆記錄：<see cref="HookMethods"/> 的方法一做完就觸發（筆數、總數這類只回數字的查詢，vg1 VG-42）。</summary>
    public bool AnyCall { get; set; }

    /// <summary>這些方法執行「之前」觸發，不看碰到哪一筆：前面的授權、守門都過了，取值的查詢還沒開始（vg1 VG-42）。</summary>
    public HashSet<string> HookBefore { get; set; } = [];

    /// <summary>前幾次碰到那筆記錄時先不觸發（同一個請求裡較早的查詢也會碰到它，要掛在後面那一次，#538）。</summary>
    public int SkipTouches { get; set; }

    /// <summary>
    /// 掛鉤執行時是觸發它的請求的 service provider：寫入請求在交易裡（SQLite 一開交易就持有寫入鎖），動作要在同一個連線、同一個交易裡改資料，
    /// 模擬 PostgreSQL 讀已提交下另一筆交易在兩次查詢之間提交（#538）。只在掛鉤執行期間有值。
    /// </summary>
    public IServiceProvider? RequestServices { get; private set; }

    /// <summary>給了清單就記下對讀者關卡的每次呼叫（方法名稱、參數）：驗「成功時不為訊息多查」「一批標題只問一次」。</summary>
    public List<(string Method, object?[] Args)>? GateCalls { get; set; }

    public ScopeHookApp()
    {
        ExtraServices = s =>
        {
            Wrap<IRecordRepository, ScopeHookRecords>(s);
            Wrap<ITaskRepository, ScopeHookTasks>(s);   // 任務列的記錄 stub（#539）
            Wrap<IRecordGate, ScopeHookGate>(s);   // 只用來記呼叫（GateCalls）
            Wrap<IDynamicAccessGuard, ScopeHookGuard>(s);   // 授權之後、下一次授權之前（vg1 U4）：掛鉤的 Id 是模組 Id
        };
    }

    private void Wrap<TService, TProxy>(IServiceCollection s) where TService : class where TProxy : ScopeHookProxy
    {
        var original = s.Last(d => d.ServiceType == typeof(TService));
        s.Remove(original);
        s.Add(new ServiceDescriptor(typeof(TService), sp =>
        {
            var inner = original.ImplementationFactory?.Invoke(sp) ?? ActivatorUtilities.CreateInstance(sp, original.ImplementationType!);
            var proxy = System.Reflection.DispatchProxy.Create<TService, TProxy>();
            var hook = (ScopeHookProxy)(object)proxy;
            (hook.Inner, hook.App, hook.Services) = (inner, this, sp);
            return proxy;
        }, original.Lifetime));
    }

    public class ScopeHookRecords : ScopeHookProxy;

    public class ScopeHookTasks : ScopeHookProxy;

    public class ScopeHookGuard : ScopeHookProxy;

    public class ScopeHookGate : ScopeHookProxy
    {
        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
        {
            App.GateCalls?.Add((method!.Name, args!));
            return base.Invoke(method, args);
        }
    }

    public class ScopeHookProxy : System.Reflection.DispatchProxy
    {
        public object Inner { get; set; } = null!;
        public ScopeHookApp App { get; set; } = null!;
        public IServiceProvider Services { get; set; } = null!;

        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
        {
            if (App.HookBefore.Contains(method!.Name) && App.AfterScopeCheck is { } early) Fire(early.Act);
            object? result;
            try { result = method!.Invoke(Inner, args); }
            catch (System.Reflection.TargetInvocationException e) { throw e.InnerException!; }
            if (App.HookMethods.Contains(method.Name) && App.AfterScopeCheck is { } hook)
            {
                ((Task)result!).GetAwaiter().GetResult();
                if (App.AnyCall || Touches(method.Name, args!, result, hook.Id))
                {
                    if (App.SkipTouches > 0) App.SkipTouches--;
                    else Fire(hook.Act);
                }
            }
            return result;
        }

        private void Fire(Action act)
        {
            App.AfterScopeCheck = null;
            App.RequestServices = Services;
            try { act(); }
            finally { App.RequestServices = null; }
        }

        /// <summary>
        /// 查詢碰到那筆記錄：第二個參數的 Id 清單含它，或查詢結果含它（單筆讀取、依參照查的清單、全量取值，#538、#539）；
        /// 帶範圍讀明細列時查的是指向它的列（第二個參數是它的 Id，#539 修正第三輪：列可能全被範圍排除，結果裡看不到它）。
        /// </summary>
        private static bool Touches(string method, object?[] args, object? task, long id)
        {
            if (method.StartsWith("Authorize", StringComparison.Ordinal) && args.OfType<Domain.Entities.Dynamic.Module>().LastOrDefault() is { } module) return module.Id == id;   // 守衛：被授權的那個模組
            if (args.Length > 1 && args[1] is IReadOnlyCollection<long> ids && ids.Contains(id)) return true;
            if (method == nameof(IRecordRepository.ListByRefInScopeAsync) && args.Length > 1 && args[1] is string refKey
                && refKey == id.ToString(System.Globalization.CultureInfo.InvariantCulture)) return true;
            if (method == nameof(IRecordRepository.ListByRefKeysInScopeAsync) && args.Length > 1 && args[1] is IReadOnlyCollection<string> refKeys
                && refKeys.Contains(id.ToString(System.Globalization.CultureInfo.InvariantCulture))) return true;
            return task?.GetType().GetProperty("Result")?.GetValue(task) switch
            {
                Domain.Entities.Dynamic.Record r => r.Id == id,
                IEnumerable<Domain.Entities.Dynamic.Record> rows => rows.Any(r => r.Id == id),
                IEnumerable<RecordLocation> places => places.Any(l => l.Id == id),   // 一批 id 的定位（vg1 U4）
                IEnumerable<RecordStub> stubs => stubs.Any(s => s.Id == id),
                IEnumerable<RecordValues> values => values.Any(v => v.Id == id),   // 全量取值（期間鎖定筆數，#539 修正第一輪）
                IEnumerable<RecordWithPending> pending => pending.Any(v => v.Id == id),   // 帶出進行中簽核的帶範圍查詢（#539 修正第二輪）
                IReadOnlyDictionary<long, TaskRecordStub> taskStubs => taskStubs.ContainsKey(id),
                _ => false
            };
        }
    }
}
