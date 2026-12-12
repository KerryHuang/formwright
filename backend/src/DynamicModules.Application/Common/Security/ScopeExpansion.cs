using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Organization;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Common.Security;

/// <summary>
/// 把群組範圍展開成範圍物件的條件項（HRM 設計 §8.2 範圍展開表）。純函式。
/// 每個群組的範圍各自展開、再聯集成一個子句（取代舊的 Max()）。
/// <list type="bullet">
/// <item>主體人員：沒宣告是建立者（OwnerUserId）；使用者欄位比本筆索引鍵；參照欄位比目標記錄的主體人員欄位（只一層）。</item>
/// <item>主體部門：宣告了部門欄位比本筆部門欄位；經參照且目標有主體部門欄位比目標的；其餘是「人員現在的部門」＝主體人員 ∈ 那些部門的成員。</item>
/// <item>本部門系列一律含「本人」（偏序本人 ≤ 本部門），D(我)＝所屬部門 ∪ 擔任主管的啟用部門；D(我) 空的就只剩本人（HRM-4）。</item>
/// </list>
/// 讀不到需要的輸入（組織快照、經參照的目標主體）時不放寬：本部門系列只剩本人、經參照的條件項不產生（fail closed）。
/// </summary>
public static class ScopeExpansion
{
    public static RecordScope Expand(IReadOnlyCollection<DataScope> scopes, Module subjectModule, PermissionInputs inputs)
    {
        if (scopes.Contains(DataScope.All)) return RecordScope.All;
        var me = inputs.User.UserId;
        var terms = new List<ScopeTerm>();
        foreach (var scope in scopes.Distinct())
        {
            switch (scope)
            {
                case DataScope.Own:
                    terms.AddRange(Persons(subjectModule, inputs, [me]));
                    break;
                case DataScope.Group:
                    terms.AddRange(Persons(subjectModule, inputs, inputs.GroupMateUserIds));
                    break;
                case DataScope.Department:
                case DataScope.DepartmentTree:
                    terms.AddRange(Persons(subjectModule, inputs, [me]));
                    var mine = MyDepartments(inputs.Org, me, scope == DataScope.DepartmentTree);
                    if (mine.Count > 0) terms.AddRange(Departments(subjectModule, inputs, mine));
                    break;
                default:
                    break;   // 不認得的範圍不放行任何記錄
            }
        }
        return RecordScope.AnyOf(terms);
    }

    /// <summary>D(我)：所屬部門 ∪ 擔任主管的啟用部門（HRM-3 選 A）；tree 時再展開所有下級（經過停用的照走，同 <see cref="DepartmentScope.Expand"/>）。</summary>
    public static IReadOnlySet<long> MyDepartments(OrgSnapshot? org, string me, bool tree)
    {
        if (org is null) return new HashSet<long>();
        var direct = org.Departments.Values.Where(d => d.Active && d.ManagerUserId == me).Select(d => d.Id).ToHashSet();
        if (org.UserDepartment.TryGetValue(me, out var own)) direct.Add(own);
        return tree ? DepartmentScope.Expand(org.Departments, direct, includeSub: true) : direct;
    }

    private static IEnumerable<ScopeTerm> Persons(Module module, PermissionInputs inputs, IEnumerable<string> userIds)
    {
        var set = userIds.ToHashSet(StringComparer.Ordinal);
        if (module.SubjectPersonFieldId is not { } person) return [new OwnerIn(set)];
        var field = FieldOf(module, person);
        if (field?.Type == FieldType.User) return [new FieldIn(person, set)];
        if (field?.Type == FieldType.Reference && inputs.SubjectVia is { } via)
            return [new RefFieldIn(person, via.TargetModuleId, via.TargetPersonFieldId, set)];
        return [];
    }

    private static IEnumerable<ScopeTerm> Departments(Module module, PermissionInputs inputs, IReadOnlySet<long> departments)
    {
        var keys = departments.Select(d => d.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToHashSet(StringComparer.Ordinal);
        if (module.SubjectDepartmentFieldId is { } dept) return [new FieldIn(dept, keys)];
        if (module.SubjectPersonFieldId is { } person && FieldOf(module, person)?.Type == FieldType.Reference
            && inputs.SubjectVia is { TargetDepartmentFieldId: { } targetDept } via)
            return [new RefFieldIn(person, via.TargetModuleId, targetDept, keys)];
        var members = inputs.Org is null ? []
            : inputs.Org.UserDepartment.Where(kv => departments.Contains(kv.Value)).Select(kv => kv.Key);
        return Persons(module, inputs, members);
    }

    private static Field? FieldOf(Module module, long id) =>
        module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == id);
}
