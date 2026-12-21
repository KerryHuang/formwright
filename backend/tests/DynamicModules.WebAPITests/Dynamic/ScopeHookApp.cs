using DynamicModules.Domain.Repositories.Dynamic;
using Microsoft.Extensions.DependencyInjection;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 記錄 repository 包一層的測試主機（#525 修正第一、二輪）：<see cref="AfterScopeCheck"/> 設定時，<see cref="HookMethods"/> 裡的查詢
/// 一碰到那筆記錄、查詢完成後就執行一次動作，模擬「這次查詢之後、下一次查詢之前」另一筆交易改了記錄（改主體、改值）。
/// 讀者路徑若把範圍判斷與取值拆成兩次查詢，就會讀到改動後或改動前不該看到的值。沒設定時原樣轉呼叫。
/// </summary>
public sealed class ScopeHookApp : TestApp
{
    public (long Id, Action Act)? AfterScopeCheck { get; set; }

    /// <summary>會觸發掛鉤的 repository 方法名稱；預設是兩種帶範圍的查詢。</summary>
    public HashSet<string> HookMethods { get; set; } = [nameof(IRecordRepository.ListVisibleIdsAsync), nameof(IRecordRepository.ListInScopeAsync)];

    public ScopeHookApp()
    {
        ExtraServices = s =>
        {
            var original = s.Last(d => d.ServiceType == typeof(IRecordRepository));
            s.Remove(original);
            s.Add(new ServiceDescriptor(typeof(IRecordRepository), sp =>
            {
                var inner = (IRecordRepository)(original.ImplementationFactory?.Invoke(sp) ?? ActivatorUtilities.CreateInstance(sp, original.ImplementationType!));
                var proxy = System.Reflection.DispatchProxy.Create<IRecordRepository, ScopeHookRecords>();
                var hook = (ScopeHookRecords)(object)proxy;
                (hook.Inner, hook.App) = (inner, this);
                return proxy;
            }, original.Lifetime));
        };
    }

    public class ScopeHookRecords : System.Reflection.DispatchProxy
    {
        public IRecordRepository Inner { get; set; } = null!;
        public ScopeHookApp App { get; set; } = null!;

        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
        {
            object? result;
            try { result = method!.Invoke(Inner, args); }
            catch (System.Reflection.TargetInvocationException e) { throw e.InnerException!; }
            if (App.HookMethods.Contains(method.Name) && App.AfterScopeCheck is { } hook
                && args!.Length > 1 && args[1] is IReadOnlyCollection<long> ids && ids.Contains(hook.Id))
            {
                ((Task)result!).GetAwaiter().GetResult();
                App.AfterScopeCheck = null;
                hook.Act();
            }
            return result;
        }
    }
}
