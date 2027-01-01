using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.ApprovalService;
using DynamicModules.Application.Dynamic.AppService.SharedMasters;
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
/// 停用中的轉換也算：重新啟用時不會重新檢查欄位權限。Signed 是這個模組有沒有簽核：有的話，簽核人沒有任何模組權限也看得到單據（臨時讀取）。
/// </summary>
internal sealed record FieldWritePaths(IReadOnlySet<long> Converted, IReadOnlySet<long> Signable, bool Signed)
{
    public static FieldWritePaths Of(long header, IEnumerable<Conversion> conversions, IReadOnlyCollection<ApprovalDefinition> flows) => new(
        conversions.Where(c => c.TargetModuleId == header).SelectMany(c => TargetsOf(c.Definition)).ToHashSet(),
        flows.SelectMany(ApprovalDefinitionRefs.Steps).SelectMany(s => s.EditableFields ?? []).ToHashSet(), flows.Count > 0);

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
/// 開啟與更新一次決定好幾個群組：失去什麼一律和整個動作之前比，套用後的樣子則疊上前面已經決定要給的群組（建構子的 accepted）；
/// 幾個群組的欄位收緊合起來會不會收走人家的，見 <see cref="GroupMapTogether"/>。
/// </summary>
internal sealed class GroupMapImpact
{
    private static readonly PermissionAction[] AllActions = Enum.GetValues<PermissionAction>();
    private static readonly PermissionAction[] WriteActions = [PermissionAction.Add, PermissionAction.Edit];

    private readonly Module _root;
    private readonly long _target;
    private readonly FieldWritePaths _paths;
    private readonly HashSet<long> _restricted;
    /// <summary>不比「多得」的貢獻欄位：<c>Written</c> 是全部（扣掉 <see cref="_unmet"/> 的），<c>Seen</c> 不含金額（沒有價格權就看不到的）。沒有要放行時是空的。</summary>
    private readonly (IReadOnlySet<long> Written, IReadOnlySet<long> Seen) _follow;
    private readonly List<(long FieldId, long GroupId, FieldAccess Want)> _unmet;
    private readonly List<(Module Module, RollupSourceMask Mask)> _family;
    private readonly List<IReadOnlyDictionary<long, PermissionInputs>> _people;
    /// <summary>同一批人，疊上這次已經決定要給其他群組的授權；只調整一個群組時就是 <see cref="_people"/>。</summary>
    private readonly List<IReadOnlyDictionary<long, PermissionInputs>> _now;
    private readonly Lazy<List<Access>> _before;
    /// <summary>這個群組還沒給之前就有的：動作之前的，加上這次已經給其他群組的。</summary>
    private readonly Lazy<List<Access>> _held;
    /// <summary>套件宣告給一個人的，依他所屬群組裡套不上的限制（<see cref="_unmet"/> 的索引）各算一次。</summary>
    private readonly Dictionary<string, Access> _declared = new(StringComparer.Ordinal);
    private readonly Func<IReadOnlyList<(long FieldId, long GroupId, FieldAccess Want)>, Access> _declare;
    /// <summary>只有這些限制、其他都看得到的人，簽核時看得到與改得了的；鍵同 <see cref="_declared"/>。</summary>
    private readonly Dictionary<string, Access> _signing = new(StringComparer.Ordinal);
    private readonly Func<IReadOnlyList<(long FieldId, long GroupId, FieldAccess Want)>, Access> _sign;

    /// <param name="family">表頭（第一個）與它的明細。</param>
    /// <param name="members">成員 → 每個模組的權限輸入。</param>
    /// <param name="current">目標群組現在的授權（依模組）。</param>
    /// <param name="declared">套件給這個群組的授權（依模組）。</param>
    /// <param name="onDetails">宣告在明細上的權限（明細 → 當成表頭權限時的授權）：只用來算那個明細的貢獻欄位可以給到哪裡，不是表頭的權限。</param>
    /// <param name="paths">設定成唯讀仍寫得進去的欄位。</param>
    /// <param name="follow">開啟與更新：貢獻欄位跟著群組在主檔上的讀取與修改範圍走（共用主檔設計 §6 的聯集），不算多得，金額看得到的範圍照樣比（#570）；
    /// 否則兩個積木包對應到同一個群組時，後開的那個永遠給不了。金額不放行，所以有貢獻金額欄位時，給不給得了仍受開啟順序影響（主控裁決待確認）。</param>
    /// <param name="unmet">套不上的限制：開啟與更新是同一次決定的群組裡的（<see cref="GroupMapPlanner"/> 的 Unmet），調整對應是其他已對應群組現在沒生效的（#599）。
    /// 這些欄位照比「多得」，不照上面那樣放行；而且對屬於那個群組的人，套件宣告不算有給他那個欄位（要隱藏的不能看也不能改，引用它的公式也一樣；要唯讀的不能改）。</param>
    /// <param name="accepted">把這次已經決定要給其他群組的授權疊到一個人的輸入上；null 是只決定這一個群組。</param>
    public GroupMapImpact(IReadOnlyList<Module> family, long target, IEnumerable<IReadOnlyDictionary<long, PermissionInputs>> members,
        IReadOnlyDictionary<long, TargetGrants> current, IReadOnlyDictionary<long, TargetGrants> declared,
        IReadOnlyDictionary<long, IReadOnlyDictionary<long, TargetGrants>> onDetails, FieldWritePaths paths,
        Func<IReadOnlyDictionary<long, PermissionInputs>, IReadOnlyDictionary<long, PermissionInputs>>? accepted = null, bool follow = false,
        IReadOnlyList<(long FieldId, long GroupId, FieldAccess Want)>? unmet = null)
    {
        (_root, _target, _paths, _unmet) = (family[0], target, paths, [.. unmet ?? []]);
        _family = family.Select(m => (m, AllVisible(m))).ToList();
        _restricted = family.SelectMany(m => m.Blocks).SelectMany(b => b.Fields).Where(f => f.VisibilityRestricted).Select(f => f.Id).ToHashSet();
        var alone = OnlyIn(target, family);
        var none = new HashSet<long>();
        var written = _restricted.Except(_unmet.Select(u => u.FieldId)).ToHashSet();
        _follow = follow ? (written, written.Intersect(SeenWithoutPricing(alone)).ToHashSet()) : (none, none);
        // 權限來源一樣的人算一次就好
        _people = [alone, .. members.GroupBy(Signature, StringComparer.Ordinal).Select(g => g.First())];
        _before = new(() => _people.Select(p => Of(p, current)).ToList());
        _now = accepted is null ? _people : _people.Select(accepted).ToList();
        _held = accepted is null ? _before : new(() => _now.Zip(_before.Value, (p, before) => Merge(before, Of(p, current))).ToList());
        _sign = limits => Of(alone, Limited(family.ToDictionary(m => m.Id, _ => TargetGrants.None with { Visible = _restricted }), family, limits));
        _declare = limits =>
        {
            var given = Of(alone, Limited(declared, family, limits));
            foreach (var (moduleId, grants) in onDetails)
            {
                var fields = family.First(m => m.Id == moduleId).Blocks.SelectMany(b => b.Fields).Where(f => f.VisibilityRestricted).Select(f => f.Id).ToHashSet();
                var own = Of(alone, Limited(grants, family, limits));
                foreach (var (to, from) in new[] { (given.Seen, own.Seen), (given.Written, own.Written) })
                    foreach (var (key, scopes) in from.Where(x => fields.Contains(x.Key.Item2)))
                        to[key] = DataScopeOrder.Maximal([.. Get(to, key), .. scopes]);
            }
            return given;
        };
    }

    /// <summary>把限制疊到套件宣告上（同一個欄位取最嚴），再由 <see cref="PermissionResolver"/> 算：引用隱藏欄位的公式才會跟著算看不到。</summary>
    private static IReadOnlyDictionary<long, TargetGrants> Limited(IReadOnlyDictionary<long, TargetGrants> declared, IReadOnlyList<Module> family,
        IReadOnlyList<(long FieldId, long GroupId, FieldAccess Want)> limits)
    {
        if (limits.Count == 0) return declared;
        var result = new Dictionary<long, TargetGrants>(declared);
        foreach (var (field, _, want) in limits)
        {
            if (family.FirstOrDefault(m => m.Blocks.SelectMany(b => b.Fields).Any(f => f.Id == field)) is not { } module) continue;
            var grants = result.GetValueOrDefault(module.Id) ?? TargetGrants.None;
            result[module.Id] = grants.WithField(field, grants.Fields.TryGetValue(field, out var had) ? MasterFieldRestrictions.Strictest([had, want]) : want);
        }
        return result;
    }

    /// <summary>
    /// 換成這組授權後，有人失去現在做得到的事（含修改、列印等路徑看得到的欄位與金額）。
    /// 簽核時能改的欄位不看動作權限，所以只和現在的成員比（第一個人是之後才加入的，沒有東西可失去）；否則沒有權限的空群組也套不上任何唯讀。
    /// </summary>
    public bool Loses(IReadOnlyDictionary<long, TargetGrants> after) =>
        _now.Where((person, i) => Of(person, after) is var now && _before.Value[i] is var before
            && (!Covers(now.Actions, before.Actions) || !Covers(now.Seen, before.Seen) || !Covers(now.Written, before.Written)
                || (i > 0 && !before.Signable.IsSubsetOf(now.Signable)))).Any();

    /// <summary>
    /// 換成這組授權後，有人得到原本沒有、套件也沒給的權限。
    /// 動作的資料範圍與可寫的欄位都是每個動作各自和原本比：原本新增時能填的欄位，不代表新得到的修改也能改（那會改到既有的資料）。
    /// 和套件宣告比時，修改只能由宣告的修改涵蓋，新增可以由宣告的新增或修改涵蓋（<see cref="WrittenWithin"/>）。
    /// 看不看得到不分動作：從讀取看得到的，修改時也看到不算多。但價格只負責解開遮罩、新增只看得到自己正在填的，都不是看到既有記錄的途徑：
    /// 價格原本是全部、讀取只有本人，讀取放寬後才真的看得到別人記錄的金額（#570），所以既有記錄看得到的欄位另外比一次；
    /// 限定可見的欄位例外：套件替能新增的群組寫了可見列，就是要讓他看見。
    /// 簽核時的可見與可改不看動作權限，上面都比不到，另外比（<see cref="SignsMore"/>）。
    /// </summary>
    public bool Exceeds(IReadOnlyDictionary<long, TargetGrants> after) =>
        _now.Zip(_held.Value).Select((p, i) => (p.First, p.Second, Member: i > 0)).Any(p => Of(p.First, after) is var now && DeclaredFor(p.First) is var declared
            && (!Within(now.Actions, p.Second.Actions, declared.Actions)
                || !WrittenWithin(Except(now.Written, _follow.Written), p.Second.Written, declared.Written)
                || !Within(ByField(Except(now.Seen, _follow.Seen)), ByField(p.Second.Seen), ByField(declared.Seen))
                || !Within(ByField(Except(now.Seen, _follow.Seen), OnRecords), ByField(p.Second.Seen, OnRecords), ByField(declared.Seen, DeclaredOnRecords))
                || (p.Member && SignsMore(p.First, now, p.Second))));

    /// <summary>
    /// 其他群組要對他限制、現在沒生效的欄位（<see cref="_unmet"/>），輪到他簽核時多看得到或多改得了：套件沒有要給他，擋下（#599）。
    /// 看得到的照臨時讀取算，沒有任何模組權限的簽核人也有；引用隱藏欄位的公式跟著算。只比現在的成員，和 <see cref="Loses"/> 同一個判準：
    /// 之後才加入的人還不知道會不會簽核，否則沒有人的群組也套不上。沒有這種限制的人照舊不比。
    /// </summary>
    private bool SignsMore(IReadOnlyDictionary<long, PermissionInputs> person, Access now, Access before)
    {
        if (!_paths.Signed || UnmetOf(person) is not { Count: > 0 } mine) return false;
        var key = KeyOf(mine);
        if (!_signing.TryGetValue(key, out var allowed)) _signing[key] = allowed = _sign(mine);
        return now.SignSeen.Except(before.SignSeen).Any(f => !allowed.SignSeen.Contains(f)) || now.Signable.Except(before.Signable).Any(f => !allowed.Signable.Contains(f));
    }

    private List<(long FieldId, long GroupId, FieldAccess Want)> UnmetOf(IReadOnlyDictionary<long, PermissionInputs> person) =>
        _unmet.Where(u => person[_root.Id].GroupIds.Contains(u.GroupId)).ToList();

    private string KeyOf(IEnumerable<(long FieldId, long GroupId, FieldAccess Want)> limits) => string.Join(",", limits.Select(u => _unmet.IndexOf(u)).Order());

    /// <summary>套件宣告給這個人的：他所屬的群組有限制套不上時，扣掉套件本來要對他限制的。只看這個人的群組，不相干的人照原本的宣告比。</summary>
    private Access DeclaredFor(IReadOnlyDictionary<long, PermissionInputs> person)
    {
        var mine = UnmetOf(person);
        var key = KeyOf(mine);
        return _declared.TryGetValue(key, out var had) ? had : _declared[key] = _declare(mine);
    }

    /// <summary>一個人的有效權限：每個動作的範圍、每個動作看得到的欄位、新增與修改時寫得進去的欄位（<see cref="Writable"/>）、
    /// 輪到他簽核時欄位權限上可以改的關卡欄位（不論有沒有新增、修改權），與靠臨時讀取看得到的欄位（SignSeen，連同明細；沒有簽核的模組是空的）。</summary>
    internal sealed record Access(
        Dictionary<(PermissionAction, long), IReadOnlyList<DataScope>> Actions,
        Dictionary<(PermissionAction, long), IReadOnlyList<DataScope>> Seen,
        Dictionary<(PermissionAction, long), IReadOnlyList<DataScope>> Written,
        HashSet<long> Signable, HashSet<long> SignSeen);

    private Access Of(IReadOnlyDictionary<long, PermissionInputs> person, IReadOnlyDictionary<long, TargetGrants> grants) =>
        Of(_family.ToDictionary(f => f.Module.Id, f => Overlay(person[f.Module.Id], f.Module, grants)), _family, _paths);

    /// <param name="person">這個人在每個模組的權限輸入，已經是要算的樣子。</param>
    internal static Access Of(IReadOnlyDictionary<long, PermissionInputs> person, IReadOnlyList<(Module Module, RollupSourceMask Mask)> family, FieldWritePaths paths)
    {
        var root = family[0].Module;
        var header = person[root.Id];
        // 和同意時的把關一致（ApprovalReadGrant.UnwritableFieldIdsAsync）：有讀取就用自己的（沒有金額權就改不了金額），沒有才用臨時讀取（金額放行）
        var signer = PermissionResolver.Resolve(root, header, null, family[0].Mask, PermissionAction.Read);
        var elevated = ApprovalReadGrant.Elevate(header, root);
        var temporary = PermissionResolver.Resolve(root, elevated, null, family[0].Mask, PermissionAction.Read);
        if (!signer.Can(PermissionAction.Read)) signer = temporary;
        var access = new Access([], [], [], root.Blocks.SelectMany(b => b.Fields)
            .Where(f => paths.Signable.Contains(f.Id) && !FieldRules.IsComputed(f.Type) && signer.CanWrite(f)).Select(f => f.Id).ToHashSet(), []);
        if (paths.Signed)
            foreach (var (module, mask) in family)
            {
                var seen = module == root ? temporary : PermissionResolver.ResolveDetail(root, module, elevated, person[module.Id], PermissionAction.Read, mask);
                access.SignSeen.UnionWith(module.Blocks.SelectMany(b => b.Fields).Where(f => !seen.HiddenFieldIds.Contains(f.Id)).Select(f => f.Id));
            }
        foreach (var action in AllActions)
        {
            IReadOnlyList<DataScope> scopes = [];
            foreach (var (module, mask) in family)
            {
                var effective = module == root
                    ? PermissionResolver.Resolve(module, header, null, mask, action)
                    : PermissionResolver.ResolveDetail(root, module, header, person[module.Id], action, mask);
                if (!effective.Can(action)) break;
                if (module == root) access.Actions[(action, 0)] = scopes = DataScopeOrder.Maximal(PermissionResolver.ScopesFor(root, header, action));
                foreach (var f in module.Blocks.SelectMany(b => b.Fields).Where(f => !effective.HiddenFieldIds.Contains(f.Id)))
                {
                    access.Seen[(action, f.Id)] = scopes;
                    if (WriteActions.Contains(action) && !effective.ReadOnlyFieldIds.Contains(f.Id) && Writable(f, action, paths))
                        access.Written[(action, f.Id)] = scopes;
                }
            }
        }
        return access;
    }

    /// <summary>撇開群組的欄位權限，這個動作有沒有路徑寫得進這個欄位：系統算的沒有；設定成唯讀的只有履約手記與轉換（轉換是新增）。</summary>
    private static bool Writable(Field f, PermissionAction action, FieldWritePaths paths) => !FieldRules.IsComputed(f.Type)
        && (!f.Config.ReadOnly || f.Config.TraceTotal is { AllowsBaseline: true } || (action == PermissionAction.Add && paths.Converted.Contains(f.Id)));

    private PermissionInputs Overlay(PermissionInputs p, Module module, IReadOnlyDictionary<long, TargetGrants> grants) =>
        Overlay(p, module, _target, grants.GetValueOrDefault(module.Id) ?? TargetGrants.None);

    /// <summary>把這個人的輸入裡一個群組的列換成給的授權。</summary>
    internal static PermissionInputs Overlay(PermissionInputs p, Module module, long group, TargetGrants mine)
    {
        return p with
        {
            GroupPrivileges = [.. p.GroupPrivileges.Where(x => x.GroupId != group), .. mine.Privilege is { } row ? new[] { row } : []],
            Scopes = [.. p.Scopes.Where(x => x.GroupId != group),
                .. mine.Scope is { } scope ? new[] { new ModuleDataScope { ModuleId = module.Id, GroupId = group, Scope = scope } } : []],
            ActionScopes = [.. (p.ActionScopes ?? []).Where(x => x.GroupId != group), .. mine.ActionScopes],
            FieldPermissions = [.. p.FieldPermissions.Where(x => x.GroupId != group),
                .. mine.Fields.Select(f => new FieldPermission { FieldId = f.Key, GroupId = group, Access = f.Value })],
            FieldGrants = [.. (p.FieldGrants ?? []).Where(x => x.GroupId != group),
                .. mine.Visible.Select(f => new FieldGrant { SourceKind = GrantSource.Manual, FieldId = f, GroupId = group })]
        };
    }

    internal static string Signature(IReadOnlyDictionary<long, PermissionInputs> person) =>
        string.Join("|", person.OrderBy(x => x.Key).Select(x => $"{x.Key}:{string.Join(",", x.Value.GroupIds.Order())}:"
            + (x.Value.UserPrivilege is { } u ? $"{u.CanRead}{u.CanAdd}{u.CanEdit}{u.CanDelete}{u.CanPrint}{u.CanAmt}{u.CanApprove}" : "")));

    /// <summary>只屬於這個群組、還沒有任何授權的人。</summary>
    internal static Dictionary<long, PermissionInputs> OnlyIn(long group, IEnumerable<Module> family) =>
        family.ToDictionary(m => m.Id, _ => new PermissionInputs(new AppUser { UserId = "" }, [group], [], null, [], [], [], new HashSet<string>()));

    private static IReadOnlyList<DataScope> Get<TKey>(Dictionary<TKey, IReadOnlyList<DataScope>> map, TKey key) where TKey : notnull =>
        map.GetValueOrDefault(key) ?? [];

    private static bool Covers<TKey>(Dictionary<TKey, IReadOnlyList<DataScope>> outer, Dictionary<TKey, IReadOnlyList<DataScope>> inner) where TKey : notnull =>
        inner.All(x => DataScopeOrder.AllCovered(x.Value, Get(outer, x.Key)));

    private static Access Merge(Access a, Access b)
    {
        static Dictionary<(PermissionAction, long), IReadOnlyList<DataScope>> Both(
            Dictionary<(PermissionAction, long), IReadOnlyList<DataScope>> x, Dictionary<(PermissionAction, long), IReadOnlyList<DataScope>> y) =>
            x.Keys.Union(y.Keys).ToDictionary(k => k, k => DataScopeOrder.Maximal([.. Get(x, k), .. Get(y, k)]));
        return new Access(Both(a.Actions, b.Actions), Both(a.Seen, b.Seen), Both(a.Written, b.Written), [.. a.Signable, .. b.Signable], [.. a.SignSeen, .. b.SignSeen]);
    }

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

    private static Dictionary<(PermissionAction, long), IReadOnlyList<DataScope>> Except(
        Dictionary<(PermissionAction, long), IReadOnlyList<DataScope>> map, IReadOnlySet<long> fields) =>
        fields.Count == 0 ? map : map.Where(x => !fields.Contains(x.Key.Item2)).ToDictionary();

    /// <summary>有讀取、沒有價格時看得到的欄位（貢獻欄位都當成可見）：看不到的就是金額，或由金額算出來的。</summary>
    private HashSet<long> SeenWithoutPricing(IReadOnlyDictionary<long, PermissionInputs> alone) =>
        Of(alone, _family.ToDictionary(f => f.Module.Id, f => TargetGrants.None with
        {
            Privilege = new GroupProgramPrivilege { GroupId = _target, ProgramCode = f.Module.ProgramCode, CanRead = true }, Scope = DataScope.All, Visible = _restricted
        })).Seen.Keys.Select(k => k.Item2).ToHashSet();

    private static bool OnRecords((PermissionAction Action, long Field) seen) => seen.Action is not (PermissionAction.Pricing or PermissionAction.Add);

    private bool DeclaredOnRecords((PermissionAction Action, long Field) seen) =>
        OnRecords(seen) || (seen.Action == PermissionAction.Add && _restricted.Contains(seen.Field));

    private static Dictionary<long, IReadOnlyList<DataScope>> ByField(
        Dictionary<(PermissionAction Action, long Field), IReadOnlyList<DataScope>> seen, Func<(PermissionAction Action, long Field), bool>? only = null) =>
        seen.Where(x => only is null || only(x.Key)).GroupBy(x => x.Key.Field).ToDictionary(g => g.Key, g => DataScopeOrder.Maximal(g.SelectMany(x => x.Value)));

    /// <summary>
    /// 彙總的來源遮罩當成全部看得到：這裡只比目標群組在這個模組的授權前後差異，彙總來源那一側的權限由來源模組自己那一輪比；
    /// 給 null 的話彙總一律隱藏，金額彙總因價格而消失就比不出來。
    /// </summary>
    internal static RollupSourceMask AllVisible(Module module)
    {
        var rollups = module.Blocks.SelectMany(b => b.Fields).Where(f => f.Type == FieldType.Rollup).Select(f => f.Id).ToList();
        var path = (0L, false);
        return new RollupSourceMask(new Dictionary<(long, bool), IReadOnlySet<long>> { [path] = new HashSet<long>() },
            rollups.ToDictionary(id => id, _ => path), rollups.ToDictionary(id => id, _ => (IReadOnlySet<long>?)new HashSet<long>()),
            new HashSet<(long, bool)>());
    }
}
