using System.Collections.Concurrent;
using System.Text.Json;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.AppService.GroupMap;
using DynamicModules.Application.Dynamic.AppService.SharedMasters;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Application.Dynamic.PermissionService.Data;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Approvals;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using Xunit.Abstractions;
using Module = DynamicModules.Domain.Entities.Dynamic.Module;

namespace DynamicModules.ApplicationTests.Dynamic.Apps;

/// <summary>
/// 調整群組對應（#599）：積木包把甲調整到目標群組時，已經對應好的乙可能有「宣告了、現在卻沒生效」的欄位限制。
/// 把小範圍的組合全部跑過，用 <see cref="PermissionResolver"/> 算每個人套用前後真正讀得到、改得了什麼，直接驗不變式，不問規劃器自己的判斷。
/// </summary>
public class GroupMapAdjustInvariantTests(ITestOutputHelper output)
{
    private const long Header = 1, Detail = 2, Name = 10, Target = 11, Calc = 12, Parent = 20;
    /// <summary>甲要調整到的群組、乙現在對應的群組。</summary>
    private const long X = 11, Y = 12;
    private const long AppId = 5, MasterId = 6;
    private const PermissionAction Read = PermissionAction.Read, Edit = PermissionAction.Edit;

    /// <summary>限制的欄位在哪裡：自己模組的表頭、自己模組的明細、共用主檔的基本欄位、貢獻到共用主檔的欄位。</summary>
    public enum Kind { OwnHeader, OwnDetail, MasterBase, Contributed }

    /// <param name="Declared">套件給甲的讀取、修改範圍。</param>
    /// <param name="Want">套件對甲的欄位限制。</param>
    /// <param name="XRead">目標群組原有的讀取範圍。</param>
    /// <param name="XLevel">目標群組在這個欄位上現在的限制。</param>
    /// <param name="Other">套件對乙的欄位限制（宣告）。</param>
    /// <param name="Same">乙也對應到目標群組；否則對應到 Y。</param>
    /// <param name="YRead">Y 現在的讀取範圍。</param>
    /// <param name="YLevel">Y 在這個欄位上現在的限制：比宣告寬就是沒生效。</param>
    /// <param name="Both">成員同時屬於 Y；否則只屬於目標群組。</param>
    private sealed record Case(Kind Kind, (DataScope? Read, DataScope? Edit) Declared, FieldAccess? Want, DataScope? XRead, FieldAccess? XLevel,
        FieldAccess? Other, bool Same, DataScope? YRead, FieldAccess? YLevel, bool Both)
    {
        public List<long> Groups => Both ? [X, Y] : [X];
        public bool InOther => Same || Both;
        public int Weight => new object?[] { Declared.Read, Declared.Edit, Want, XRead, XLevel, Other, YRead, YLevel }.Count(x => x is not null);
    }

    private static IEnumerable<Case> Everything()
    {
        DataScope?[] scopes = [null, DataScope.Own, DataScope.All];
        FieldAccess?[] levels = [null, FieldAccess.ReadOnly, FieldAccess.Hidden];
        var places = new[] { (Same: true, Read: (DataScope?)null, Level: (FieldAccess?)null, Both: false), (false, null, null, false) }
            .Concat(from r in scopes from l in levels select (Same: false, Read: r, Level: l, Both: true)).ToList();
        return from kind in Enum.GetValues<Kind>()
            from r in scopes from e in scopes from want in levels
            from xr in new DataScope?[] { null, DataScope.Own } from xl in levels
            from other in levels from p in places
            select new Case(kind, (r, e), want, xr, xl, other, p.Same, p.Read, p.Level, p.Both);
    }

    /// <summary>
    /// 一、沒有人失去；二、沒有人多得（套件給甲的，扣掉這個人所屬的套件群組宣告的限制，不管那個限制現在有沒有生效）；
    /// 三、不過度拒絕：乙的限制不影響這次要新給的，結果就和乙沒有宣告限制時一樣；四、沒有照套的列得出來，原因是既有的代碼。
    /// </summary>
    [Fact]
    public void EveryCombination_NobodyLosesOrGains_AndOnlyWhatIsNewIsWithheld_599()
    {
        var (count, withheld, broken) = (0, 0, new ConcurrentBag<(Case Case, string Problem)>());
        // 「乙沒有宣告限制」的對照組本身也在組合裡，算一次就好
        var results = new ConcurrentDictionary<Case, (State, State, GroupMapPlan)>();
        (State Before, State After, GroupMapPlan Plan) Once(Case x) => results.GetOrAdd(x, Apply);
        Parallel.ForEach(Everything(), c =>
        {
            Interlocked.Increment(ref count);
            var (before, after, plan) = Once(c);
            foreach (var problem in Broken(c, before, after, plan)) broken.Add((c, problem));
            if (c.Other is null) return;
            var (_, free, freePlan) = Once(c with { Other = null });
            var harmless = !Gains(c, c.Groups, before, free).Any() && !(c.Same && Gains(c, [X], before, free).Any());
            if (harmless && !free.Same(after)) broken.Add((c, "過度拒絕：乙的限制不影響，結果卻不同"));
            if (harmless) return;
            Interlocked.Increment(ref withheld);
            if (Reasons(plan).Except(Reasons(freePlan)).ToList() is var added && (added.Count == 0 || added.Any(r => r.Reason is not ("fieldExposed" or "wouldExceed"))))
                broken.Add((c, $"沒列出：少給了，多列的是 {string.Join("、", added)}"));
        });
        output.WriteLine($"{count} 組，因為乙的限制沒生效而少給的 {withheld} 組，違例 {broken.Count}");
        count.Should().Be(4 * 9 * 3 * 2 * 3 * 3 * 11);
        withheld.Should().BeGreaterThan(500, "窮舉要真的走到這條規則");
        string.Join("\n", broken.GroupBy(b => $"{b.Problem.Split('：')[0]}／{b.Case.Kind}").OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => $"{g.Key}（{g.Count()}）\n{string.Join("\n", g.OrderBy(b => b.Case.Weight).Take(3).Select(b => $"  {b.Case}\n    → {b.Problem}"))}")).Should().BeEmpty();
    }

    /// <summary>連同是哪一種項目：動作整組與欄位可能同時是同一個原因。</summary>
    private static List<(string Kind, string Reason)> Reasons(GroupMapPlan plan) => plan.Preview.NotApplied.Select(n => (n.Kind, n.Reason)).ToList();

    private static IEnumerable<string> Broken(Case c, State before, State after, GroupMapPlan plan)
    {
        var (had, has) = (Effective(c, c.Groups, before), Effective(c, c.Groups, after));
        foreach (var (action, field) in Everywhere)
            if (!DataScopeOrder.AllCovered(had(action, field), has(action, field))) yield return $"失去：{action} {field}";
        foreach (var gain in Gains(c, c.Groups, before, after)) yield return $"多得：{gain}";
        var listed = plan.Preview.NotApplied.Select(n => n.Kind).ToHashSet();
        var declared = new[] { (Read, c.Declared.Read), (Edit, c.Declared.Edit) }.Where(d => d.Item2 is not null).ToList();
        if (declared.Any(d => !after.Rows.Any(r => r.Group == X && r.Action == d.Item1 && DataScopeOrder.Covers(r.Scope, d.Item2!.Value))) && !listed.Contains("access"))
            yield return "沒列出：整組不給";
        if (c.Want is { } want && !listed.Contains("field") && !listed.Contains("access") && !AtLeast(after.Limits.TryGetValue(X, out var level) ? level : null, want))
            yield return $"沒列出：欄位要 {want}";
    }

    private static bool AtLeast(FieldAccess? level, FieldAccess want) => level == FieldAccess.Hidden || level == want;

    /// <summary>公式是系統算的，沒有人改得了，只比看不看得到。</summary>
    private static readonly (PermissionAction, long)[] Everywhere = [.. from a in new[] { Read, Edit } from f in new[] { 0, Name, Target, Calc } where (a, f) != (Edit, Calc) select (a, f)];

    /// <summary>這些群組的人多得到什麼：原本沒有，套件也沒給（扣掉他所屬的套件群組宣告的限制；公式引用隱藏欄位的一起扣）。</summary>
    private static IEnumerable<string> Gains(Case c, List<long> groups, State before, State after)
    {
        var (had, has) = (Effective(c, groups, before), Effective(c, groups, after));
        var limits = new[] { c.Want, c.Same || groups.Contains(Y) ? c.Other : null };
        foreach (var (action, field) in Everywhere)
        {
            var restricted = field == Target && limits.Any(l => l == FieldAccess.Hidden || (l == FieldAccess.ReadOnly && action == Edit))
                || field == Calc && limits.Contains(FieldAccess.Hidden);
            // 看不看得到不分動作：改得到的記錄本來就看得到
            DataScope[] allowed = restricted ? [] : [.. new[] { action == Read ? c.Declared.Read : null, action == Edit || field != 0 ? c.Declared.Edit : null }.OfType<DataScope>()];
            if (!DataScopeOrder.AllCovered(has(action, field), [.. had(action, field), .. allowed]))
                yield return $"{string.Join("+", groups)} 的 {action} {field} 從 {string.Join("+", had(action, field))} 變 {string.Join("+", has(action, field))}";
        }
    }

    // ---- 授權狀態與真正的有效權限 ----

    private sealed record State(List<(long Group, PermissionAction Action, DataScope Scope)> Rows, Dictionary<long, FieldAccess> Limits, HashSet<(long Field, long Group)> Sees)
    {
        public bool Same(State o) => Rows.ToHashSet().SetEquals(o.Rows) && Limits.OrderBy(l => l.Key).SequenceEqual(o.Limits.OrderBy(l => l.Key)) && Sees.SetEquals(o.Sees);
    }

    private static bool OnMaster(Case c) => c.Kind is Kind.MasterBase or Kind.Contributed;

    private static PermissionInputs InputsOf(Case c, long module, List<long> groups, State state)
    {
        var rows = module == Header ? state.Rows.Where(r => groups.Contains(r.Group)).ToList() : [];
        var restricted = module == (c.Kind == Kind.OwnDetail ? Detail : Header);
        return new PermissionInputs(new AppUser { UserId = "u" }, groups,
            rows.GroupBy(r => r.Group).Select(g => new GroupProgramPrivilege
                { GroupId = g.Key, ProgramCode = "p1", CanRead = g.Any(r => r.Action == Read), CanEdit = g.Any(r => r.Action == Edit) }).ToList(), null,
            rows.GroupBy(r => r.Group).Select(g => (g.Key, Scope: g.Where(r => r.Action == Read).Select(r => (DataScope?)r.Scope).FirstOrDefault() ?? g.First().Scope))
                .Select(x => new ModuleDataScope { ModuleId = Header, GroupId = x.Key, Scope = x.Scope }).ToList(),
            !restricted ? [] : state.Limits.Where(l => groups.Contains(l.Key)).Select(l => new FieldPermission { FieldId = Target, GroupId = l.Key, Access = l.Value }).ToList(),
            [], new HashSet<string>(),
            OnMaster(c) ? rows.Select(r => new ModuleActionScope { ModuleId = Header, GroupId = r.Group, Action = r.Action, Scope = r.Scope }).ToList() : null,
            !restricted ? [] : state.Sees.Where(s => groups.Contains(s.Group)).Select(s => new FieldGrant { FieldId = s.Field, GroupId = s.Group }).ToList());
    }

    /// <summary>（動作, 欄位）→ 範圍；欄位 0 是動作本身。讀取是看得到（讀取與修改哪個看得到都算），修改是改得了。</summary>
    private static Func<PermissionAction, long, IReadOnlyList<DataScope>> Effective(Case c, List<long> groups, State state)
    {
        var modules = ModulesOf(c.Kind);
        var header = InputsOf(c, Header, groups, state);
        var on = new Dictionary<PermissionAction, IReadOnlyList<DataScope>>();
        var fields = new Dictionary<(PermissionAction, long), (bool Seen, bool Written)>();
        foreach (var action in new[] { Read, Edit })
        {
            var root = PermissionResolver.Resolve(modules[0], header, forAction: action);
            on[action] = root.Can(action) ? DataScopeOrder.Maximal(PermissionResolver.ScopesFor(modules[0], header, action)) : [];
            foreach (var m in modules)
            {
                var p = m.Id == Header ? root : PermissionResolver.ResolveDetail(modules[0], m, header, InputsOf(c, m.Id, groups, state), action);
                foreach (var f in m.Blocks.SelectMany(b => b.Fields))
                    fields[(action, f.Id)] = (!p.HiddenFieldIds.Contains(f.Id), !p.HiddenFieldIds.Contains(f.Id) && !p.ReadOnlyFieldIds.Contains(f.Id));
            }
        }
        return (action, field) => field == 0 ? on[action]
            : action == Edit ? fields[(Edit, field)].Written ? on[Edit] : []
            : DataScopeOrder.Maximal([.. fields[(Read, field)].Seen ? on[Read] : [], .. fields[(Edit, field)].Seen ? on[Edit] : []]);
    }

    // ---- 模組、套件與規劃器 ----

    /// <summary>表頭（自己的或共用主檔的）與需要時的明細；公式引用被限制的欄位，欄位隱藏時公式跟著看不到。</summary>
    private static List<Module> ModulesOf(Kind kind)
    {
        Field Text(long id, long module) => new()
            { Id = id, ModuleId = module, Key = $"f{id}", LabelI18n = Zh($"f{id}"), Type = FieldType.Text, VisibilityRestricted = kind == Kind.Contributed && id == Target, Config = new FieldConfig() };
        Field Formula(long module) => new()
            { Id = Calc, ModuleId = module, Key = "calc", LabelI18n = Zh("calc"), Type = FieldType.Formula, VisibilityRestricted = kind == Kind.Contributed, Config = new FieldConfig { Formula = $"{{{Target}}}", ResultType = "text" } };
        Module Of(long id, string key, params Field[] fields) => new()
            { Id = id, Key = key, ProgramCode = $"p{id}", NameI18n = Zh(key), Blocks = [new Block { ModuleId = id, Fields = [.. fields] }] };
        if (kind != Kind.OwnDetail) return [Of(Header, "doc", Text(Name, Header), Text(Target, Header), Formula(Header))];
        var parent = new Field { Id = Parent, ModuleId = Detail, Key = "parent", LabelI18n = Zh("parent"), Type = FieldType.Reference,
            Config = new FieldConfig { RefTarget = new ReferenceTarget(ReferenceTarget.ModuleKind, "doc"), Relation = ReferenceRelation.Detail } };
        return [Of(Header, "doc", Text(Name, Header)), Of(Detail, "line", parent, Text(Target, Detail), Formula(Detail))];
    }

    private static I18nText Zh(string text) => new([KeyValuePair.Create("zh-TW", text)]);

    private static readonly Dictionary<long, AppStatus> Open = new() { [AppId] = AppStatus.Open };

    private static (State Before, State After, GroupMapPlan Plan) Apply(Case c)
    {
        var modules = ModulesOf(c.Kind);
        var before = new State([], [], []);
        if (c.XRead is { } xr) before.Rows.Add((X, Read, xr));
        if (c.YRead is { } yr) before.Rows.Add((Y, Read, yr));
        if (c.XLevel is { } xl) before.Limits[X] = xl;
        if (c.YLevel is { } yl) before.Limits[Y] = yl;
        // 原本就讀得到主檔的，也看得到貢獻欄位（先前對應時給的）
        if (c.Kind == Kind.Contributed) foreach (var r in before.Rows.ToList()) before.Sees.UnionWith([(Target, r.Group), (Calc, r.Group)]);

        var package = PackageOf(c);
        var app = new App { Id = AppId, Key = "pack", Status = AppStatus.Open, RowVersion = "r", NameI18n = Zh("pack") };
        if (!OnMaster(c)) app.Modules = modules.Select(m => new AppModule { Code = m.Key, ModuleId = m.Id }).ToList();
        var source = new GroupMapSource(app, new AppBaseline { AppId = AppId }, package, new() { ["a"] = null, ["b"] = c.Same ? X : Y });
        var plan = PlannerOver(c, app, modules, before).PlanAsync(source, package.Groups![0], X, Zh("目標"), [], CancellationToken.None).GetAwaiter().GetResult();

        // 和套用的寫入相同
        var after = new State([.. before.Rows], new(before.Limits), [.. before.Sees]);
        foreach (var w in plan.Writes)
        {
            if (w.Access is { } access)
            {
                after.Rows.RemoveAll(r => r.Group == X);
                if (access.Privileges.Read) after.Rows.Add((X, Read, access.Scope));
                if (access.Privileges.Edit) after.Rows.Add((X, Edit, access.Scope));
            }
            if (w.Sources.Count > 0)
            {
                var grants = after.Rows.Where(r => r.Group == X).Select(r => GrantOf(r, GrantSource.Manual)).ToList();
                foreach (var (kind, p, scope) in w.Sources)
                    grants.AddRange(new[] { (Read, p.Read), (Edit, p.Edit) }.Where(a => a.Item2).Select(a => GrantOf((X, a.Item1, scope), kind)));
                after.Rows.RemoveAll(r => r.Group == X);
                after.Rows.AddRange(MasterGrants.Effective(grants, Open).SelectMany(e => e.Value.Select(s => (X, e.Key.Action, s))));
            }
            foreach (var (_, level) in w.Fields) after.Limits[X] = level;
            foreach (var (_, level) in w.BaseFields) after.Limits[X] = after.Limits.TryGetValue(X, out var had) ? MasterFieldRestrictions.Strictest([had, level]) : level;
            after.Sees.UnionWith(w.VisibleFields.Select(f => (f, X)));
        }
        return (before, after, plan);
    }

    private static AppGrant GrantOf((long Group, PermissionAction Action, DataScope Scope) r, GrantSource kind) => new()
        { SourceKind = kind, AppId = kind == GrantSource.App ? AppId : null, ModuleId = Header, GroupId = r.Group, Action = r.Action, Scope = r.Scope };

    private static AppPackageData PackageOf(Case c)
    {
        var permissions = new[] { (c.Declared.Read, Edit: false), (c.Declared.Edit, Edit: true) }.Where(d => d.Item1 is not null)
            .Select(d => new TemplatePermission("a", new PrivilegesDto(!d.Edit, false, d.Edit, false, false, false, false), d.Item1)).ToList();
        var field = c.Kind switch { Kind.OwnHeader => "doc.target", Kind.OwnDetail => "line.target", _ => "mst/bp.target" };
        var access = new[] { ("a", c.Want), ("b", c.Other) }.Where(x => x.Item2 is not null).Select(x => new AppFieldAccess(field, x.Item1, x.Item2!.Value)).ToList();
        TemplateField F(string code, FieldType type) => new(code, type, Zh(code), JsonDocument.Parse("{}").RootElement, []);
        TemplateModule M(string code, List<TemplatePermission> given) => new(code, code, Zh(code), null, null, ModuleKind.Standalone, null, null, [], [], [], given);
        var manifest = new AppManifest("pack", "1.0.0", Zh("pack"), null, null, null, new AppManifestRequires([], [], OnMaster(c) ? [new AppRequirementData("mst", ["bp"])] : []));
        return new AppPackageData(AppPackageData.FormatName, AppPackageData.CurrentFormatVersion, manifest, [new AppGroup("a", Zh("甲")), new AppGroup("b", Zh("乙"))],
            OnMaster(c) ? [] : c.Kind == Kind.OwnHeader ? [M("doc", permissions)] : [M("doc", permissions), M("line", [])],
            OnMaster(c) ? [] : access, null, null, null, null, null, null, null,
            Contributions: !OnMaster(c) ? null :
                [new AppContribution("mst", "bp", new AppContributionBlock("extra", Zh("貢獻")), c.Kind == Kind.Contributed ? [F("target", FieldType.Text), F("calc", FieldType.Formula)] : [], permissions, access)]);
    }

    private static GroupMapPlanner PlannerOver(Case c, App app, List<Module> all, State before)
    {
        var master = new App { Id = MasterId, Key = "mst", Kind = AppKind.Master, Modules = [new AppModule { Code = "bp", ModuleId = Header }] };
        var none = new Dictionary<string, long>();
        var mine = c.Kind switch
        {
            Kind.OwnHeader => new Dictionary<string, long> { ["doc.name"] = Name, ["doc.target"] = Target },
            Kind.OwnDetail => new() { ["doc.name"] = Name, ["line.target"] = Target },
            Kind.Contributed => new() { ["mst/bp.target"] = Target, ["mst/bp.calc"] = Calc },
            _ => none
        };
        var onMaster = new Dictionary<string, long> { ["bp.name"] = Name };
        if (c.Kind == Kind.MasterBase) onMaster["bp.target"] = Target;
        var shared = MasterGrantInvariantTests.Fake<ISharedMasterRepository>.Of((method, args) => method switch
        {
            nameof(ISharedMasterRepository.ListGrantsAsync) => Task.FromResult(before.Rows.Select(r => GrantOf(r, GrantSource.Manual)).ToList()),
            nameof(ISharedMasterRepository.ListFieldGrantsAsync) => Task.FromResult(before.Sees.Select(s => new FieldGrant { FieldId = s.Field, GroupId = s.Group }).ToList()),
            nameof(ISharedMasterRepository.ListActionScopesAsync) => Task.FromResult(InputsOf(c, Header, [X, Y], before).ActionScopes!.ToList()),
            nameof(ISharedMasterRepository.ListFieldRestrictionsAsync) => Task.FromResult(new List<MasterFieldRestriction>()),
            _ => null
        });
        var permissions = MasterGrantInvariantTests.Fake<IPermissionRepository>.Of((method, args) => method switch
        {
            nameof(IPermissionRepository.ListMembershipsAsync) => Task.FromResult(c.Groups.Select(g => new UserGroupMapping { UserId = "u", GroupId = g }).ToList()),
            nameof(IPermissionRepository.ListUsersAsync) => Task.FromResult(new List<AppUser> { new() { UserId = "u" } }),
            nameof(IPermissionRepository.LoadModuleRowsAsync) => Task.FromResult(RowsOf(InputsOf(c, ((Module)args[0]!).Id, [X, Y], before))),
            nameof(IPermissionRepository.LoadInputsBatchAsync) => Task.FromResult<IReadOnlyDictionary<string, PermissionInputs?>>(
                new Dictionary<string, PermissionInputs?> { ["u"] = InputsOf(c, ((Module)args[1]!).Id, c.Groups, before) }),
            _ => null
        });
        var modules = MasterGrantInvariantTests.Fake<IModuleRepository>.Of((method, args) => method switch
        {
            nameof(IModuleRepository.GetByIdAsync) => Task.FromResult(all.FirstOrDefault(m => m.Id == (long)args[0]!)),
            nameof(IModuleRepository.GetByKeyAsync) => Task.FromResult(all.FirstOrDefault(m => m.Key == (string)args[0]!)),
            nameof(IModuleRepository.ListDetailModulesAsync) => Task.FromResult<IReadOnlyList<(Module, Field)>>(
                (string)args[0]! == "doc" ? all.Where(m => m.Id == Detail).Select(m => (m, m.Blocks[0].Fields[0])).ToList() : []),
            _ => null
        });
        var apps = MasterGrantInvariantTests.Fake<IAppRepository>.Of((method, args) => method switch
        {
            nameof(IAppRepository.ListAsync) => Task.FromResult(new List<App> { app, master }),
            nameof(IAppRepository.GetByKeyAsync) => Task.FromResult((string)args[0]! == "mst" ? master : null),
            nameof(IAppRepository.GetBindingsAsync) => Task.FromResult(new AppBindings((long)args[0]! == MasterId ? onMaster : mine, none, none)),
            _ => null
        });
        var flows = MasterGrantInvariantTests.Fake<IApprovalFlowRepository>.Of((method, _) => method == nameof(IApprovalFlowRepository.ListDefinitionsInUseAsync)
            ? Task.FromResult(new List<(long, string, ApprovalDefinition)>()) : null);
        var conversions = MasterGrantInvariantTests.Fake<IConversionRepository>.Of((method, _) =>
            method == nameof(IConversionRepository.ListTouchingAsync) ? Task.FromResult(new List<Conversion>()) : null);
        var events = MasterGrantInvariantTests.Fake<IEventRepository>.Of((method, _) => method == nameof(IEventRepository.ListAsync) ? Task.FromResult(new List<ModuleEvent>()) : null);
        return new GroupMapPlanner(apps, modules, permissions, shared, flows, conversions, null!, new MasterSymbols(apps, modules),
            new MasterGrants(shared, permissions, modules, apps), new MasterFieldRestrictions(shared, permissions, modules, new EventHiddenGuard(events, modules, null!)));
    }

    private static ModulePermissionRows RowsOf(PermissionInputs p) => new(p.GroupPrivileges.ToList(), [], p.Scopes.ToList(), p.FieldPermissions.ToList(), []);
}
