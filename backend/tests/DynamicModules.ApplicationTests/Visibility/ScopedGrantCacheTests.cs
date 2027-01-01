using System.Reflection;
using DynamicModules.Application;
using DynamicModules.Application.Common.Security;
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

namespace DynamicModules.ApplicationTests.Visibility;

/// <summary>
/// #638：scoped 服務把權限結果記在欄位裡就會活到 scope 結束，同 scope 的下一個請求會沿用撤權前的答案。
/// 這類服務一律接 <see cref="GrantEpoch"/>（換請求就重算）；不接的要列在 <see cref="Exempt"/> 並寫理由。
/// </summary>
public class ScopedGrantCacheTests
{
    private static readonly Type[] GrantTypes =
        [typeof(EffectivePermissions), typeof(PermissionInputs), typeof(RecordScope), typeof(TaskVisibility), typeof(FieldLock)];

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
        typeof(PeriodLockAccess), typeof(ConversionLineFilter), typeof(PolicyReader),
        typeof(DynamicModules.Application.Dynamic.McpService.Design.McpAiVisibility)
    ];

    private static List<Type> ScopedServices()
    {
        var services = new ServiceCollection();
        services.AddApplication();
        return services.Where(s => s.Lifetime == ServiceLifetime.Scoped).SelectMany(s => new[] { s.ImplementationType, s.ServiceType })
            .OfType<Type>().Where(t => t is { IsClass: true, IsAbstract: false, ContainsGenericParameters: false }).Distinct().ToList();
    }

    private static bool HoldsGrant(Type t) =>
        GrantTypes.Contains(t) || t.IsArray && HoldsGrant(t.GetElementType()!) || t.IsGenericType && t.GetGenericArguments().Any(HoldsGrant);

    private static bool UsesEpoch(Type t) => t.GetConstructors().SelectMany(c => c.GetParameters()).Any(p => p.ParameterType == typeof(GrantEpoch));

    [Fact]
    public void V638_ScopedServicesKeepingGrants_FollowTheEpoch()
    {
        var keeping = ScopedServices().Where(t => t.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
            .Any(f => HoldsGrant(f.FieldType))).ToList();
        keeping.Should().Contain(typeof(RollupSourceMasks), "掃描要掃得到已知的快取");
        keeping.Where(t => !UsesEpoch(t) && !Exempt.ContainsKey(t.Name)).Select(t => t.Name).Should().BeEmpty();
    }

    [Fact]
    public void V638_ListedCaches_FollowTheEpoch() => Listed.Where(t => !UsesEpoch(t)).Select(t => t.Name).Should().BeEmpty();
}
