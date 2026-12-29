using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.ApprovalService;
using DynamicModules.Application.Dynamic.FieldService.Data;
using DynamicModules.Domain.Approvals;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.AppService.GroupMap;

/// <summary>目標群組在一個模組上的授權：動作與範圍（共用主檔另有逐動作範圍）、欄位例外、限定可見欄位的可見列。</summary>
internal sealed record TargetGrants(
    GroupProgramPrivilege? Privilege, DataScope? Scope, IReadOnlyList<ModuleActionScope> ActionScopes,
    IReadOnlyDictionary<long, FieldAccess> Fields, IReadOnlySet<long> Visible)
{
    public static readonly TargetGrants None = new(null, null, [], new Dictionary<long, FieldAccess>(), new HashSet<long>());

    public TargetGrants WithField(long fieldId, FieldAccess access) =>
        this with { Fields = new Dictionary<long, FieldAccess>(Fields) { [fieldId] = access } };
}

/// <summary>
/// 設定成唯讀（Config.ReadOnly）的欄位一般表單不能填，但有幾條路徑只看群組的欄位權限、不看這個設定，套件的唯讀會讓成員默默失去它們：
/// 單據轉換寫入的目標欄位（Converted，只在新增時）、簽核關卡的可編輯欄位（Signable，不需要新增或修改權），以及履約欄位的人工基準量（看欄位設定就知道，不在這裡）。
/// 停用中的轉換也算：重新啟用時不會重新檢查欄位權限。
/// </summary>
internal sealed record FieldWritePaths(IReadOnlySet<long> Converted, IReadOnlySet<long> Signable)
{
    public static FieldWritePaths Of(long header, IEnumerable<Conversion> conversions, IEnumerable<ApprovalDefinition> flows) => new(
        conversions.Where(c => c.TargetModuleId == header).SelectMany(c => TargetsOf(c.Definition)).ToHashSet(),
        flows.SelectMany(ApprovalDefinitionRefs.Steps).SelectMany(s => s.EditableFields ?? []).ToHashSet());

    /// <summary>轉換時要操作者寫得進去才會填的目標欄位。表頭與明細的追溯、固定值、明細數量是系統填入，不看欄位權限，不列。</summary>
    private static IEnumerable<long> TargetsOf(ConversionDefinition d)
    {
        var lines = d.Lines;
        var sub = lines?.SubLines;
        return d.Header.Copy.Concat(lines?.Copy ?? []).Concat(sub?.Copy ?? []).Concat(sub?.Quantity is { } quantity ? [quantity] : []).Select(m => m.To)
            .Concat((lines?.GroupBy ?? []).Select(g => g.To).OfType<long>())
            .Concat((lines?.HeaderFromLines ?? []).Select(a => a.To))
            .Concat(sub?.SourceFieldId is { } trace ? [trace] : []);
    }
}

/// <summary>
/// 一個表頭模組連同它的明細，目標群組換成某一組授權之後，每個人實際能做什麼（v4 修正輪主控裁決 1）。調整群組對應只有一條規則，都用這裡比：
/// <c>套用前 ⊆ 套用後 ⊆ 套用前 ∪ 套件宣告</c>——沒有人失去權限（<see cref="Loses"/>），也沒有人得到套件沒給的（<see cref="Exceeds"/>）。
/// 有效權限一律由 <see cref="PermissionResolver"/> 算，套件宣告也當成一個只有這些授權的群組丟給它算，不另寫一套判斷。
/// 比對的人是目標群組的成員（連同他們的其他群組與個人授權），加上一個「只屬於目標群組」的人（之後加入的成員）。系統管理員不受影響，不比。
/// </summary>
internal sealed class GroupMapImpact
{
    private static readonly PermissionAction[] AllActions = Enum.GetValues<PermissionAction>();
    private static readonly PermissionAction[] WriteActions = [PermissionAction.Add, PermissionAction.Edit];

    private readonly Module _root;
    private readonly long _target;
    private readonly FieldWritePaths _paths;
    private readonly List<(Module Module, RollupSourceMask Mask)> _family;
    private readonly List<IReadOnlyDictionary<long, PermissionInputs>> _people;
    private readonly List<Access> _before;
    private readonly Access _declared;

    /// <param name="family">表頭（第一個）與它的明細。</param>
    /// <param name="members">成員 → 每個模組的權限輸入。</param>
    /// <param name="current">目標群組現在的授權（依模組）。</param>
    /// <param name="declared">套件給這個群組的授權（依模組）。</param>
    /// <param name="onDetails">宣告在明細上的權限（明細 → 當成表頭權限時的授權）：只用來算那個明細的貢獻欄位可以給到哪裡，不是表頭的權限。</param>
    /// <param name="paths">設定成唯讀仍寫得進去的欄位。</param>
    public GroupMapImpact(IReadOnlyList<Module> family, long target, IEnumerable<IReadOnlyDictionary<long, PermissionInputs>> members,
        IReadOnlyDictionary<long, TargetGrants> current, IReadOnlyDictionary<long, TargetGrants> declared,
        IReadOnlyDictionary<long, IReadOnlyDictionary<long, TargetGrants>> onDetails, FieldWritePaths paths)
    {
        (_root, _target, _paths) = (family[0], target, paths);
        _family = family.Select(m => (m, AllVisible(m))).ToList();
        var nobody = new PermissionInputs(new AppUser { UserId = "" }, [target], [], null, [], [], [], new HashSet<string>());
        var alone = family.ToDictionary(m => m.Id, _ => nobody);
        // 權限來源一樣的人算一次就好
        _people = [alone, .. members.GroupBy(Signature, StringComparer.Ordinal).Select(g => g.First())];
        _before = _people.Select(p => Of(p, current)).ToList();
        _declared = Of(alone, declared);
        foreach (var (moduleId, grants) in onDetails)
        {
            var fields = family.First(m => m.Id == moduleId).Blocks.SelectMany(b => b.Fields).Where(f => f.VisibilityRestricted).Select(f => f.Id).ToHashSet();
            var own = Of(alone, grants);
            foreach (var (to, from) in new[] { (_declared.Seen, own.Seen), (_declared.Written, own.Written) })
                foreach (var (key, scopes) in from.Where(x => fields.Contains(x.Key.Item2)))
                    to[key] = DataScopeOrder.Maximal([.. Get(to, key), .. scopes]);
        }
    }

    /// <summary>
    /// 換成這組授權後，有人失去現在做得到的事（含修改、列印等路徑看得到的欄位與金額）。
    /// 簽核時能改的欄位不看動作權限，所以只和現在的成員比（第一個人是之後才加入的，沒有東西可失去）；否則沒有權限的空群組也套不上任何唯讀。
    /// </summary>
    public bool Loses(IReadOnlyDictionary<long, TargetGrants> after) =>
        _people.Where((person, i) => Of(person, after) is var now && _before[i] is var before
            && (!Covers(now.Actions, before.Actions) || !Covers(now.Seen, before.Seen) || !Covers(now.Written, before.Written)
                || (i > 0 && !before.Signable.IsSubsetOf(now.Signable)))).Any();

    /// <summary>
    /// 換成這組授權後，有人得到原本沒有、套件也沒給的權限。
    /// 動作的資料範圍與可寫的欄位都是每個動作各自和原本比：原本新增時能填的欄位，不代表新得到的修改也能改（那會改到既有的資料）。
    /// 和套件宣告比時，修改只能由宣告的修改涵蓋，新增可以由宣告的新增或修改涵蓋（<see cref="WrittenWithin"/>）。
    /// 看不看得到不分動作：從讀取看得到的，修改時也看到不算多。
    /// </summary>
    public bool Exceeds(IReadOnlyDictionary<long, TargetGrants> after) =>
        _people.Zip(_before).Any(p => Of(p.First, after) is var now
            && (!Within(now.Actions, p.Second.Actions, _declared.Actions)
                || !WrittenWithin(now.Written, p.Second.Written, _declared.Written)
                || !Within(ByField(now.Seen), ByField(p.Second.Seen), ByField(_declared.Seen))));

    /// <summary>一個人的有效權限：每個動作的範圍、每個動作看得到的欄位、新增與修改時寫得進去的欄位（<see cref="Writable"/>）、
    /// 輪到他簽核時欄位權限上可以改的關卡欄位（不論有沒有新增、修改權）。</summary>
    private sealed record Access(
        Dictionary<(PermissionAction, long), IReadOnlyList<DataScope>> Actions,
        Dictionary<(PermissionAction, long), IReadOnlyList<DataScope>> Seen,
        Dictionary<(PermissionAction, long), IReadOnlyList<DataScope>> Written,
        HashSet<long> Signable);

    private Access Of(IReadOnlyDictionary<long, PermissionInputs> person, IReadOnlyDictionary<long, TargetGrants> grants)
    {
        var header = Overlay(person[_root.Id], _root, grants);
        // 和同意時的把關一致（ApprovalReadGrant.UnwritableFieldIdsAsync）：有讀取就用自己的（沒有金額權就改不了金額），沒有才用臨時讀取（金額放行）
        var signer = PermissionResolver.Resolve(_root, header, null, _family[0].Mask, PermissionAction.Read);
        if (!signer.Can(PermissionAction.Read))
            signer = PermissionResolver.Resolve(_root, ApprovalReadGrant.Elevate(header, _root), null, _family[0].Mask, PermissionAction.Read);
        var access = new Access([], [], [], _root.Blocks.SelectMany(b => b.Fields)
            .Where(f => _paths.Signable.Contains(f.Id) && !FieldRules.IsComputed(f.Type) && signer.CanWrite(f)).Select(f => f.Id).ToHashSet());
        foreach (var action in AllActions)
        {
            IReadOnlyList<DataScope> scopes = [];
            foreach (var (module, mask) in _family)
            {
                var effective = module == _root
                    ? PermissionResolver.Resolve(module, header, null, mask, action)
                    : PermissionResolver.ResolveDetail(_root, module, header, Overlay(person[module.Id], module, grants), action, mask);
                if (!effective.Can(action)) break;
                if (module == _root) access.Actions[(action, 0)] = scopes = DataScopeOrder.Maximal(PermissionResolver.ScopesFor(_root, header, action));
                foreach (var f in module.Blocks.SelectMany(b => b.Fields).Where(f => !effective.HiddenFieldIds.Contains(f.Id)))
                {
                    access.Seen[(action, f.Id)] = scopes;
                    if (WriteActions.Contains(action) && !effective.ReadOnlyFieldIds.Contains(f.Id) && Writable(f, action))
                        access.Written[(action, f.Id)] = scopes;
                }
            }
        }
        return access;
    }

    /// <summary>撇開群組的欄位權限，這個動作有沒有路徑寫得進這個欄位：系統算的沒有；設定成唯讀的只有履約手記與轉換（轉換是新增）。</summary>
    private bool Writable(Field f, PermissionAction action) => !FieldRules.IsComputed(f.Type)
        && (!f.Config.ReadOnly || f.Config.TraceTotal is { AllowsBaseline: true } || (action == PermissionAction.Add && _paths.Converted.Contains(f.Id)));

    /// <summary>把這個人的輸入裡目標群組的列換成給的授權。</summary>
    private PermissionInputs Overlay(PermissionInputs p, Module module, IReadOnlyDictionary<long, TargetGrants> grants)
    {
        var mine = grants.GetValueOrDefault(module.Id) ?? TargetGrants.None;
        return p with
        {
            GroupPrivileges = [.. p.GroupPrivileges.Where(x => x.GroupId != _target), .. mine.Privilege is { } row ? new[] { row } : []],
            Scopes = [.. p.Scopes.Where(x => x.GroupId != _target),
                .. mine.Scope is { } scope ? new[] { new ModuleDataScope { ModuleId = module.Id, GroupId = _target, Scope = scope } } : []],
            ActionScopes = [.. (p.ActionScopes ?? []).Where(x => x.GroupId != _target), .. mine.ActionScopes],
            FieldPermissions = [.. p.FieldPermissions.Where(x => x.GroupId != _target),
                .. mine.Fields.Select(f => new FieldPermission { FieldId = f.Key, GroupId = _target, Access = f.Value })],
            FieldGrants = [.. (p.FieldGrants ?? []).Where(x => x.GroupId != _target),
                .. mine.Visible.Select(f => new FieldGrant { SourceKind = GrantSource.Manual, FieldId = f, GroupId = _target })]
        };
    }

    private string Signature(IReadOnlyDictionary<long, PermissionInputs> person) =>
        string.Join("|", person.OrderBy(x => x.Key).Select(x => $"{x.Key}:{string.Join(",", x.Value.GroupIds.Order())}:"
            + (x.Value.UserPrivilege is { } u ? $"{u.CanRead}{u.CanAdd}{u.CanEdit}{u.CanDelete}{u.CanPrint}{u.CanAmt}{u.CanApprove}" : "")));

    private static IReadOnlyList<DataScope> Get<TKey>(Dictionary<TKey, IReadOnlyList<DataScope>> map, TKey key) where TKey : notnull =>
        map.GetValueOrDefault(key) ?? [];

    private static bool Covers<TKey>(Dictionary<TKey, IReadOnlyList<DataScope>> outer, Dictionary<TKey, IReadOnlyList<DataScope>> inner) where TKey : notnull =>
        inner.All(x => DataScopeOrder.AllCovered(x.Value, Get(outer, x.Key)));

    private static bool Within<TKey>(Dictionary<TKey, IReadOnlyList<DataScope>> now, Dictionary<TKey, IReadOnlyList<DataScope>> before,
        Dictionary<TKey, IReadOnlyList<DataScope>> declared) where TKey : notnull =>
        now.All(x => DataScopeOrder.AllCovered(x.Value, [.. Get(before, x.Key), .. Get(declared, x.Key)]));

    /// <summary>
    /// 可寫的欄位：和原本比要同一個動作。和套件宣告比，修改會改到既有的記錄，只能由宣告的修改涵蓋；
    /// 新增時填的值，套件讓他修改的話事後也改得進去，所以宣告的新增或修改都可以涵蓋。範圍也照各自動作的宣告。
    /// </summary>
    private static bool WrittenWithin(Dictionary<(PermissionAction Action, long Field), IReadOnlyList<DataScope>> now,
        Dictionary<(PermissionAction, long), IReadOnlyList<DataScope>> before, Dictionary<(PermissionAction, long), IReadOnlyList<DataScope>> declared) =>
        now.All(x => DataScopeOrder.AllCovered(x.Value, [.. Get(before, x.Key), .. Get(declared, x.Key), .. Get(declared, (PermissionAction.Edit, x.Key.Field))]));

    private static Dictionary<long, IReadOnlyList<DataScope>> ByField(Dictionary<(PermissionAction, long Field), IReadOnlyList<DataScope>> seen) =>
        seen.GroupBy(x => x.Key.Field).ToDictionary(g => g.Key, g => DataScopeOrder.Maximal(g.SelectMany(x => x.Value)));

    /// <summary>
    /// 彙總的來源遮罩當成全部看得到：這裡只比目標群組在這個模組的授權前後差異，彙總來源那一側的權限由來源模組自己那一輪比；
    /// 給 null 的話彙總一律隱藏，金額彙總因價格而消失就比不出來。
    /// </summary>
    private static RollupSourceMask AllVisible(Module module)
    {
        var rollups = module.Blocks.SelectMany(b => b.Fields).Where(f => f.Type == FieldType.Rollup).Select(f => f.Id).ToList();
        var path = (0L, false);
        return new RollupSourceMask(new Dictionary<(long, bool), IReadOnlySet<long>> { [path] = new HashSet<long>() },
            rollups.ToDictionary(id => id, _ => path), rollups.ToDictionary(id => id, _ => (IReadOnlySet<long>?)new HashSet<long>()),
            new HashSet<(long, bool)>());
    }
}
