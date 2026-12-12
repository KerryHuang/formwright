using DynamicModules.Application.Common.Security;
using DynamicModules.Domain.Authorization;

namespace DynamicModules.ApplicationTests.Common;

/// <summary>測試用：把只含建立者條件的範圍物件讀回擁有者集合（不限回 null；不是單一建立者條件就拋錯，不讓測試默默通過）。</summary>
public static class ScopeTestKit
{
    public static IReadOnlySet<string>? Owners(this EffectivePermissions p) => p.Records.Owners();

    public static IReadOnlySet<string>? Owners(this RecordScope scope)
    {
        if (scope.IsAll) return null;
        if (scope.Clauses is [var clause] && clause.All(t => t is OwnerIn))
            return clause.Cast<OwnerIn>().SelectMany(o => o.UserIds).ToHashSet(StringComparer.Ordinal);
        throw new InvalidOperationException($"範圍不是單純的建立者集合：{scope.Canonical()}");
    }
}
