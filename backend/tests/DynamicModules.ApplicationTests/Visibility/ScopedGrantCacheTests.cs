using System.Reflection;
using DynamicModules.Application;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.ConversionService;
using DynamicModules.Application.Dynamic.PeriodLockService;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Application.Dynamic.ReportService;
using DynamicModules.Application.Dynamic.TaskService;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Module = DynamicModules.Domain.Entities.Dynamic.Module;

namespace DynamicModules.ApplicationTests.Visibility;

/// <summary>
/// #638：scoped 服務把權限結果記在欄位裡就會活到 scope 結束，同 scope 的下一個請求會沿用撤權前的答案。
/// 這類服務一律接 <see cref="GrantEpoch"/>（換請求就重算）；不接的要列在 <see cref="Exempt"/> 並寫理由。
/// </summary>
public class ScopedGrantCacheTests
{
    private static readonly Type[] GrantTypes =
    [
        typeof(EffectivePermissions), typeof(PermissionInputs), typeof(RecordScope), typeof(TaskVisibility), typeof(FieldLock), typeof(IModuleView),
        typeof(ProgramPrivilege), typeof(ModuleDataScope), typeof(ModuleActionScope), typeof(FieldPermission), typeof(FieldOptionScope), typeof(FieldGrant),
        typeof(UserGroupMapping), typeof(PeriodLockGrant)
    ];

    private static readonly Dictionary<string, string> Exempt = new()
    {
        ["ApprovalNotifyAudience"] = "只在一則通知內有效：PrepareAsync 載入、組完就 Reset",
        ["DueMarks"] = "U5 範圍，#638 不含",
        ["AvailabilityAccess"] = "U5 範圍，#638 不含",
    };

    /// <summary>欄位型別看不出存的是權限（群組、模組清單、名單、政策值），由人列出。</summary>
    private static readonly Type[] Listed =
    [
        typeof(RollupSourceMasks), typeof(TaskVisibilityService), typeof(TaskReportSource), typeof(DynamicAccessGuard), typeof(FieldLocks),
        typeof(PeriodLockAccess), typeof(PeriodLockIndex), typeof(ConversionLineFilter), typeof(PolicyReader),
        typeof(DynamicModules.Application.Dynamic.McpService.Design.McpAiVisibility)
    ];

    /// <summary>模組定義：換請求時追蹤中的會放掉重讀（<see cref="IUnitOfWork.ForgetDefinitions"/>），服務自己記住的那份也要一起換，否則又是一半新一半舊。</summary>
    private static readonly Type[] DefinitionTypes =
    [
        typeof(Module), typeof(Block), typeof(Field), typeof(FieldOption), typeof(Workflow), typeof(DynamicProgram),
        typeof(App), typeof(AppIntegration), typeof(ModuleEvent), typeof(Conversion), typeof(ApprovalFlow)
    ];

    private static readonly Dictionary<string, string> DefinitionExempt = new()
    {
        ["DueMarks"] = "U5 範圍，#638 不含",
    };

    private static ServiceCollection Services()
    {
        var services = new ServiceCollection();
        services.AddApplication();
        return services;
    }

    private static List<Type> ScopedServices() =>
        Services().Where(s => s.Lifetime == ServiceLifetime.Scoped).SelectMany(s => new[] { s.ImplementationType, s.ServiceType })
            .OfType<Type>().Where(t => t is { IsClass: true, IsAbstract: false, ContainsGenericParameters: false }).Distinct().ToList();

    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    /// <summary>注入的服務不算自己存的東西（它自己會被掃到）；我們的資料型別往裡面找，授權包在快照裡也算（<see cref="PeriodLockSnapshot"/>）。</summary>
    private static bool HoldsGrant(Type t, IReadOnlySet<Type> services, HashSet<Type> seen, Type[] kinds)
    {
        if (kinds.Any(g => g.IsAssignableFrom(t))) return true;
        if (services.Contains(t) || !seen.Add(t)) return false;
        if (t.IsArray) return HoldsGrant(t.GetElementType()!, services, seen, kinds);
        if (t.IsGenericType && !typeof(Delegate).IsAssignableFrom(t) && t.GetGenericArguments().Any(a => HoldsGrant(a, services, seen, kinds))) return true;
        return t.Assembly.GetName().Name!.StartsWith("DynamicModules.", StringComparison.Ordinal) && !t.IsEnum && !t.IsInterface
            && t.GetFields(Members).Any(f => HoldsGrant(f.FieldType, services, seen, kinds));
    }

    private static bool KeepsGrant(Type service, IReadOnlySet<Type> services, Type[] kinds) =>
        service.GetFields(Members).Any(f => HoldsGrant(f.FieldType, services, [], kinds));

    private static bool UsesEpoch(Type t) => t.GetConstructors().SelectMany(c => c.GetParameters()).Any(p => p.ParameterType == typeof(GrantEpoch));

    [Fact]
    public void V638_ScopedServicesKeepingGrants_FollowTheEpoch()
    {
        var services = Services().Select(s => s.ServiceType).ToHashSet();
        var keeping = ScopedServices().Where(t => KeepsGrant(t, services, GrantTypes)).ToList();
        keeping.Should().Contain([typeof(RollupSourceMasks), typeof(PeriodLockIndex)], "掃描要掃得到已知的快取，含授權包在快照型別裡的");
        keeping.Where(t => !UsesEpoch(t) && !Exempt.ContainsKey(t.Name)).Select(t => t.Name).Should().BeEmpty();
    }

    [Fact]
    public void V638_ScopedServicesKeepingDefinitions_FollowTheEpoch()
    {
        var services = Services().Select(s => s.ServiceType).ToHashSet();
        var keeping = ScopedServices().Where(t => KeepsGrant(t, services, DefinitionTypes)).ToList();
        keeping.Should().Contain([typeof(DynamicModules.Application.Dynamic.References.LookupReader), typeof(DynamicModules.Application.Dynamic.TraceService.TraceGraph)]);
        string.Join("、", keeping.Where(t => !UsesEpoch(t) && !DefinitionExempt.ContainsKey(t.Name)).Select(t => t.Name)).Should().BeEmpty();
    }

    [Fact]
    public void V638_ListedCaches_FollowTheEpoch() => Listed.Where(t => !UsesEpoch(t)).Select(t => t.Name).Should().BeEmpty();
}
