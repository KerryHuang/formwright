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
    private const long Header = 1, Detail = 2, Name = 10, Target = 11, Calc = 12, Second = 13, Parent = 20;
    /// <summary>甲要調整到的群組、乙現在對應的群組。</summary>
    private const long X = 11, Y = 12;
    private const long AppId = 5, MasterId = 6;
    private const PermissionAction Read = PermissionAction.Read, Edit = PermissionAction.Edit, Pricing = PermissionAction.Pricing;

    /// <summary>限制的欄位在哪裡：自己模組的表頭、自己模組的明細、共用主檔的基本欄位、貢獻到共用主檔的欄位。</summary>
    public enum Kind { OwnHeader, OwnDetail, MasterBase, Contributed }

    /// <summary>
    /// 多出來的一個維度：乙限制的是另一個欄位（甲、乙的限制同時套不上，必修 3）；成員會簽這個模組的單據，被限制的欄位是金額、關卡可以改它（必修 1）。
    /// 這兩種的組合只取一部分範圍，窮舉才不會太久。
    /// </summary>
    public enum Extra { None, SecondField, Signing }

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
        FieldAccess? Other, bool Same, DataScope? YRead, FieldAccess? YLevel, bool Both, Extra Extra = Extra.None, bool Pricing = false)
    {
        /// <summary>乙限制的欄位。</summary>
        public long OtherField => Extra == Extra.SecondField ? Second : Target;
        public long FieldModule => Kind == Kind.OwnDetail ? Detail : Header;
        public List<long> Groups => Both ? [X, Y] : [X];
        public bool InOther => Same || Both;
        /// <summary>只給金額、不給讀取與修改。</summary>
        public bool PricingOnly => Pricing && Declared is (null, null);
        public int Weight => new object?[] { Declared.Read, Declared.Edit, Want, XRead, XLevel, Other, YRead, YLevel }.Count(x => x is not null);
    }

    private static IEnumerable<Case> Everything()
    {
        DataScope?[] scopes = [null, DataScope.Own, DataScope.All];
        FieldAccess?[] levels = [null, FieldAccess.ReadOnly, FieldAccess.Hidden];
        var places = new[] { (Same: true, Read: (DataScope?)null, Level: (FieldAccess?)null, Both: false), (false, null, null, false) }
            .Concat(from r in scopes from l in levels select (Same: false, Read: r, Level: l, Both: true)).ToList();
        DataScope?[] few = [null, DataScope.All];
        var plain = from r in scopes from e in scopes select (Declared: (r, e), Extra: Extra.None, Pricing: false);
        var second = from r in few from e in few select (Declared: (r, e), Extra: Extra.SecondField, Pricing: false);
        (DataScope? Read, bool Pricing)[] gives = [(null, false), (null, true), (DataScope.All, false), (DataScope.All, true)];
        var signing = from g in gives select (Declared: (g.Read, (DataScope?)null), Extra: Extra.Signing, g.Pricing);
        return from kind in Enum.GetValues<Kind>()
            from d in plain.Concat(second).Concat(signing) from want in levels
            from xr in new DataScope?[] { null, DataScope.Own } from xl in levels
            from other in levels from p in places
            select new Case(kind, d.Declared, want, xr, xl, other, p.Same, p.Read, p.Level, p.Both, d.Extra, d.Pricing);
    }

    /// <summary>
    /// 一、沒有人失去；二、沒有人多得（套件給甲的，扣掉這個人所屬的套件群組宣告的限制，不管那個限制現在有沒有生效）；
    /// 三、不過度拒絕：乙的限制不影響這次要新給的，結果就和乙沒有宣告限制時一樣；
    /// 只有「只給金額」放寬這一條：沒有讀取時金額權本身看不到任何東西，這裡算不影響，規劃器卻把金額權解開遮罩的欄位當成看得到（之後從別處得到讀取就會露出），
    /// 所以可以整組不給，但要列得出原因；前兩條照驗。四、沒有照套的列得出來：連同欄位與筆數比，因為乙的限制才多出來的一律是 fieldExposed（扣掉乙的限制就給得了，不是動作或範圍的問題）。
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
            var harmless = !Gains(c, c.Groups, before, free).Any() && !(c.Same && Gains(c, [X], before, free).Any()) && !SigningGains(c, before, free).Any();
            var (added, missing) = (Refused(plan), new List<(string Kind, string Module, string? Field, string? Wanted, string Reason)>());
            foreach (var had in Refused(freePlan)) if (!added.Remove(had)) missing.Add(had);
            if (missing.Count > 0) broken.Add((c, $"漏列：沒有乙的限制時會列的 {string.Join("、", missing)}，現在列 {string.Join("、", Refused(plan))}"));
            if (harmless && free.Same(after))
            {
                if (added.Count > 0) broken.Add((c, $"多列：結果一樣，卻多列 {string.Join("、", added)}"));
                return;
            }
            if (harmless && !c.PricingOnly) { broken.Add((c, "過度拒絕：乙的限制不影響，結果卻不同")); return; }
            Interlocked.Increment(ref withheld);
            if (added.Count == 0 || added.Any(r => r.Reason != "fieldExposed"))
                broken.Add((c, $"沒列出：少給了，多列的是 {string.Join("、", added)}"));
        });
        output.WriteLine($"{count} 組，因為乙的限制沒生效而少給的 {withheld} 組，違例 {broken.Count}");
        count.Should().Be(4 * (9 + 4 + 4) * 3 * 2 * 3 * 3 * 11);
        withheld.Should().BeGreaterThan(500, "窮舉要真的走到這條規則");
        string.Join("\n", broken.GroupBy(b => $"{b.Problem.Split('：')[0]}／{b.Case.Kind}／{b.Case.Extra}").OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => $"{g.Key}（{g.Count()}）\n{string.Join("\n", g.OrderBy(b => b.Case.Weight).Take(3).Select(b => $"  {b.Case}\n    → {b.Problem}"))}")).Should().BeEmpty();
    }

    /// <summary>沒有照套的每一筆：種類、模組、欄位、要的內容與原因；重複的筆數也留著。</summary>
    private static List<(string Kind, string Module, string? Field, string? Wanted, string Reason)> Refused(GroupMapPlan plan) =>
        plan.Preview.NotApplied.Select(n => (n.Kind, n.ModuleKey, n.Name?.Resolve("zh-TW"), n.Wanted, n.Reason)).ToList();

    /// <summary>
    /// 原因要說對（必修 3）：甲要隱藏的欄位、乙要隱藏的另一個欄位同時套不上，兩邊都補齊就給得了，是 fieldExposed，並列出甲被降級的那一欄；
    /// 就算兩個限制都套上、動作本身仍然超出，才是 wouldExceed。
    /// </summary>
    [Fact]
    public void KnownCases_ListTheExactReasons_599()
    {
        List<string> Of(Case c) => Refused(Apply(c).Plan).Select(r => $"{r.Kind}:{r.Module}:{r.Field}:{r.Reason}").ToList();
        // 成員同屬兩組，經 Y 看得到兩個欄位的本人範圍；甲給讀取全部、要隱藏 f11，乙要隱藏的 f13 沒生效
        var both = new Case(Kind.OwnHeader, (DataScope.All, null), FieldAccess.Hidden, null, null, FieldAccess.Hidden, false, DataScope.Own, null, true, Extra.SecondField);

        Of(both).Should().BeEquivalentTo("access:doc::fieldExposed", "field:doc:f11:wouldTighten");
        Of(both with { Other = null }).Should().BeEquivalentTo("access:doc::fieldExposed", "field:doc:f11:wouldTighten");
        Of(both with { Want = null }).Should().Equal("access:doc::fieldExposed");
        Of(both with { Want = null, Other = null }).Should().BeEmpty();
        Of(both with { YLevel = FieldAccess.Hidden, Want = null }).Should().BeEmpty("乙的限制有生效");
        // 目標群組已有讀取本人、套件只給修改全部：讀取會跟著變成全部，和欄位限制無關
        Of(new Case(Kind.OwnHeader, (null, DataScope.All), null, DataScope.Own, null, FieldAccess.Hidden, false, null, null, true, Extra.SecondField))
            .Should().Equal("access:doc::wouldExceed");
    }

    private static IEnumerable<string> Broken(Case c, State before, State after, GroupMapPlan plan)
    {
        var (had, has) = (Effective(c, c.Groups, before), Effective(c, c.Groups, after));
        foreach (var (action, field) in Everywhere)
            if (!DataScopeOrder.AllCovered(had(action, field), has(action, field))) yield return $"失去：{action} {field}";
        foreach (var gain in Gains(c, c.Groups, before, after)) yield return $"多得：{gain}";
        foreach (var gain in SigningGains(c, before, after)) yield return $"簽核多得：{gain}";
        if (c.Extra == Extra.Signing && !Signing(c, after).IsSupersetOf(Signing(c, before).Where(s => s.Written))) yield return "失去：簽核時改得了的欄位";
        var listed = plan.Preview.NotApplied.Select(n => n.Kind).ToHashSet();
        var declared = new[] { (Read, c.Declared.Read), (Edit, c.Declared.Edit) }.Where(d => d.Item2 is not null).ToList();
        if (declared.Any(d => !after.Rows.Any(r => r.Group == X && r.Action == d.Item1 && DataScopeOrder.Covers(r.Scope, d.Item2!.Value))) && !listed.Contains("access"))
            yield return "沒列出：整組不給";
        if (c.Want is { } want && !listed.Contains("field") && !listed.Contains("access") && !AtLeast(after.Limits.TryGetValue((c.FieldModule, Target, X), out var level) ? level : null, want))
            yield return $"沒列出：欄位要 {want}";
    }

    private static bool AtLeast(FieldAccess? level, FieldAccess want) => level == FieldAccess.Hidden || level == want;

    /// <summary>公式是系統算的，沒有人改得了，只比看不看得到。</summary>
    private static readonly (PermissionAction, long)[] Everywhere = [.. from a in new[] { Read, Edit } from f in new[] { 0, Name, Target, Calc, Second } where (a, f) != (Edit, Calc) select (a, f)];

    /// <summary>這些群組的人多得到什麼：原本沒有，套件也沒給（扣掉他所屬的套件群組宣告的限制；公式引用隱藏欄位的一起扣）。</summary>
    private static IEnumerable<string> Gains(Case c, List<long> groups, State before, State after)
    {
        var (had, has) = (Effective(c, groups, before), Effective(c, groups, after));
        var others = c.Same || groups.Contains(Y) ? c.Other : null;
        List<FieldAccess?> On(long field) => [field == Target ? c.Want : null, field == c.OtherField ? others : null];
        foreach (var (action, field) in Everywhere)
        {
            var limits = On(field);
            var restricted = limits.Any(l => l == FieldAccess.Hidden || (l == FieldAccess.ReadOnly && action == Edit)) || field == Calc && On(Target).Contains(FieldAccess.Hidden);
            // 簽核那一組的欄位是金額，套件給了什麼由其他組合驗；這裡只看被限制的欄位
            if (c.Extra == Extra.Signing && !restricted) continue;
            // 看不看得到不分動作：改得到的記錄本來就看得到
            DataScope[] allowed = restricted ? [] : [.. new[] { action == Read ? c.Declared.Read : null, action == Edit || field != 0 ? c.Declared.Edit : null }.OfType<DataScope>()];
            if (!DataScopeOrder.AllCovered(has(action, field), [.. had(action, field), .. allowed]))
                yield return $"{string.Join("+", groups)} 的 {action} {field} 從 {string.Join("+", had(action, field))} 變 {string.Join("+", has(action, field))}";
        }
    }

    /// <summary>
    /// 成員簽核時多看到、多改到乙要對他限制的欄位（隱藏的連同引用它的公式）。只看現在的成員，之後才加入的人不比，和「失去」同一個判準。
    /// </summary>
    private static IEnumerable<string> SigningGains(Case c, State before, State after) => c.Extra != Extra.Signing || !c.InOther || c.Other is not { } want ? []
        : Signing(c, after).Except(Signing(c, before)).Where(g => want == FieldAccess.Hidden ? g.Field is Target or Calc : g.Field == Target && g.Written)
            .Select(g => $"{(g.Written ? "改" : "看")} {g.Field}");

    /// <summary>
    /// 輪到這個成員簽核時看得到、改得了的欄位。看得到：這張單據在不在自己的讀取範圍都可能，所以自己的讀取與臨時讀取（讀取加金額）都算；
    /// 改得了：自己有讀取就用自己的，沒有才用臨時讀取。
    /// </summary>
    private static HashSet<(long Field, bool Written)> Signing(Case c, State state)
    {
        var modules = ModulesOf(c);
        var own = InputsOf(c, Header, c.Groups, state);
        var reads = PermissionResolver.Resolve(modules[0], own, forAction: Read).Can(Read);
        var temporary = own with { UserPrivilege = new UserProgramPrivilege { UserId = "u", ProgramCode = modules[0].ProgramCode, CanRead = true, CanAmt = true } };
        var result = new HashSet<(long, bool)>();
        foreach (var (header, signs) in reads ? new[] { (own, true), (temporary, false) } : [(temporary, true)])
            foreach (var m in modules)
            {
                var p = m.Id == Header ? PermissionResolver.Resolve(m, header, forAction: Read) : PermissionResolver.ResolveDetail(modules[0], m, header, InputsOf(c, m.Id, c.Groups, state), Read);
                foreach (var f in m.Blocks.SelectMany(b => b.Fields).Where(f => !p.HiddenFieldIds.Contains(f.Id)))
                {
                    result.Add((f.Id, false));
                    // 關卡只能改表頭的欄位
                    if (signs && m.Id == Header && f.Id == Target && !p.ReadOnlyFieldIds.Contains(f.Id)) result.Add((f.Id, true));
                }
            }
        return result;
    }

    // ---- 授權狀態與真正的有效權限 ----

    private sealed record State(List<(long Group, PermissionAction Action, DataScope Scope)> Rows, Dictionary<(long Module, long Field, long Group), FieldAccess> Limits, HashSet<(long Field, long Group)> Sees)
    {
        public bool Same(State o) => Rows.ToHashSet().SetEquals(o.Rows) && Limits.OrderBy(l => l.Key).SequenceEqual(o.Limits.OrderBy(l => l.Key)) && Sees.SetEquals(o.Sees);
    }

    private static bool OnMaster(Case c) => c.Kind is Kind.MasterBase or Kind.Contributed;

    private static PermissionInputs InputsOf(Case c, long module, List<long> groups, State state)
    {
        var rows = module == Header ? state.Rows.Where(r => groups.Contains(r.Group)).ToList() : [];
        return new PermissionInputs(new AppUser { UserId = "u" }, groups,
            rows.GroupBy(r => r.Group).Select(g => new GroupProgramPrivilege
                { GroupId = g.Key, ProgramCode = "p1", CanRead = g.Any(r => r.Action == Read), CanEdit = g.Any(r => r.Action == Edit), CanAmt = g.Any(r => r.Action == Pricing) }).ToList(), null,
            rows.GroupBy(r => r.Group).Select(g => (g.Key, Scope: g.Where(r => r.Action == Read).Select(r => (DataScope?)r.Scope).FirstOrDefault() ?? g.First().Scope))
                .Select(x => new ModuleDataScope { ModuleId = Header, GroupId = x.Key, Scope = x.Scope }).ToList(),
            state.Limits.Where(l => l.Key.Module == module && groups.Contains(l.Key.Group)).Select(l => new FieldPermission { FieldId = l.Key.Field, GroupId = l.Key.Group, Access = l.Value }).ToList(),
            [], new HashSet<string>(),
            OnMaster(c) ? rows.Select(r => new ModuleActionScope { ModuleId = Header, GroupId = r.Group, Action = r.Action, Scope = r.Scope }).ToList() : null,
            module != c.FieldModule ? [] : state.Sees.Where(s => groups.Contains(s.Group)).Select(s => new FieldGrant { FieldId = s.Field, GroupId = s.Group }).ToList());
    }

    /// <summary>（動作, 欄位）→ 範圍；欄位 0 是動作本身。讀取是看得到（讀取與修改哪個看得到都算），修改是改得了。</summary>
    private static Func<PermissionAction, long, IReadOnlyList<DataScope>> Effective(Case c, List<long> groups, State state)
    {
        var modules = ModulesOf(c);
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
        return (action, field) => field == 0 ? on[action] : !fields.ContainsKey((action, field)) ? []
            : action == Edit ? fields[(Edit, field)].Written ? on[Edit] : []
            : DataScopeOrder.Maximal([.. fields[(Read, field)].Seen ? on[Read] : [], .. fields[(Edit, field)].Seen ? on[Edit] : []]);
    }

    // ---- 模組、套件與規劃器 ----

    /// <summary>表頭（自己的或共用主檔的）與需要時的明細；公式引用被限制的欄位，欄位隱藏時公式跟著看不到。</summary>
    private static List<Module> ModulesOf(Case c)
    {
        var kind = c.Kind;
        Field Text(long id, long module) => new()
            { Id = id, ModuleId = module, Key = $"f{id}", LabelI18n = Zh($"f{id}"), Type = id == Target && c.Extra == Extra.Signing ? FieldType.Currency : FieldType.Text,
                VisibilityRestricted = kind == Kind.Contributed && id != Name, Config = new FieldConfig() };
        Field[] Rest(long module) => c.Extra == Extra.SecondField ? [Text(Target, module), Text(Second, module), Formula(module)] : [Text(Target, module), Formula(module)];
        Field Formula(long module) => new()
            { Id = Calc, ModuleId = module, Key = "calc", LabelI18n = Zh("calc"), Type = FieldType.Formula, VisibilityRestricted = kind == Kind.Contributed, Config = new FieldConfig { Formula = $"{{{Target}}}", ResultType = "text" } };
        Module Of(long id, string key, params Field[] fields) => new()
            { Id = id, Key = key, ProgramCode = $"p{id}", NameI18n = Zh(key), Blocks = [new Block { ModuleId = id, Fields = [.. fields] }] };
        if (kind != Kind.OwnDetail) return [Of(Header, "doc", [Text(Name, Header), .. Rest(Header)])];
        var parent = new Field { Id = Parent, ModuleId = Detail, Key = "parent", LabelI18n = Zh("parent"), Type = FieldType.Reference,
            Config = new FieldConfig { RefTarget = new ReferenceTarget(ReferenceTarget.ModuleKind, "doc"), Relation = ReferenceRelation.Detail } };
        return [Of(Header, "doc", Text(Name, Header)), Of(Detail, "line", [parent, .. Rest(Detail)])];
    }

    private static I18nText Zh(string text) => new([KeyValuePair.Create("zh-TW", text)]);

    private static readonly Dictionary<long, AppStatus> Open = new() { [AppId] = AppStatus.Open };

    private static (State Before, State After, GroupMapPlan Plan) Apply(Case c)
    {
        var modules = ModulesOf(c);
        var before = new State([], [], []);
        if (c.XRead is { } xr) before.Rows.Add((X, Read, xr));
        if (c.YRead is { } yr) before.Rows.Add((Y, Read, yr));
        if (c.XLevel is { } xl) before.Limits[(c.FieldModule, Target, X)] = xl;
        if (c.YLevel is { } yl) before.Limits[(c.FieldModule, c.OtherField, Y)] = yl;
        // 原本就讀得到主檔的，也看得到貢獻欄位（先前對應時給的）
        if (c.Kind == Kind.Contributed) foreach (var r in before.Rows.ToList()) before.Sees.UnionWith([(Target, r.Group), (Calc, r.Group), .. c.Extra == Extra.SecondField ? [(Second, r.Group)] : Array.Empty<(long, long)>()]);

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
                if (access.Privileges.Pricing) after.Rows.Add((X, Pricing, access.Scope));
            }
            if (w.Sources.Count > 0)
            {
                var grants = after.Rows.Where(r => r.Group == X).Select(r => GrantOf(r, GrantSource.Manual)).ToList();
                foreach (var (kind, p, scope) in w.Sources)
                    grants.AddRange(new[] { (Read, p.Read), (Edit, p.Edit), (Pricing, p.Pricing) }.Where(a => a.Item2).Select(a => GrantOf((X, a.Item1, scope), kind)));
                after.Rows.RemoveAll(r => r.Group == X);
                after.Rows.AddRange(MasterGrants.Effective(grants, Open).SelectMany(e => e.Value.Select(s => (X, e.Key.Action, s))));
            }
            foreach (var (field, level) in w.Fields) after.Limits[(w.Module.Id, field, X)] = level;
            foreach (var (field, level) in w.BaseFields)
                after.Limits[(w.Module.Id, field, X)] = after.Limits.TryGetValue((w.Module.Id, field, X), out var had) ? MasterFieldRestrictions.Strictest([had, level]) : level;
            after.Sees.UnionWith(w.VisibleFields.Select(f => (f, X)));
        }
        return (before, after, plan);
    }

    private static AppGrant GrantOf((long Group, PermissionAction Action, DataScope Scope) r, GrantSource kind) => new()
        { SourceKind = kind, AppId = kind == GrantSource.App ? AppId : null, ModuleId = Header, GroupId = r.Group, Action = r.Action, Scope = r.Scope };

    private static AppPackageData PackageOf(Case c)
    {
        var permissions = new[] { (c.Declared.Read, Edit: false), (c.Declared.Edit, Edit: true) }.Where(d => d.Item1 is not null)
            .Select(d => new TemplatePermission("a", new PrivilegesDto(!d.Edit, false, d.Edit, false, false, c.Pricing, false), d.Item1)).ToList();
        if (c.PricingOnly) permissions.Add(new TemplatePermission("a", new PrivilegesDto(false, false, false, false, false, true, false), DataScope.All));
        var module = c.Kind switch { Kind.OwnHeader => "doc", Kind.OwnDetail => "line", _ => "mst/bp" };
        var access = new[] { ("a", c.Want, Target), ("b", c.Other, c.OtherField) }.Where(x => x.Item2 is not null)
            .Select(x => new AppFieldAccess($"{module}.{(x.Item3 == Target ? "target" : "second")}", x.Item1, x.Item2!.Value)).ToList();
        TemplateField F(string code, FieldType type) => new(code, type, Zh(code), JsonDocument.Parse("{}").RootElement, []);
        TemplateModule M(string code, List<TemplatePermission> given) => new(code, code, Zh(code), null, null, ModuleKind.Standalone, null, null, [], [], [], given);
        var manifest = new AppManifest("pack", "1.0.0", Zh("pack"), null, null, null, new AppManifestRequires([], [], OnMaster(c) ? [new AppRequirementData("mst", ["bp"])] : []));
        return new AppPackageData(AppPackageData.FormatName, AppPackageData.CurrentFormatVersion, manifest, [new AppGroup("a", Zh("甲")), new AppGroup("b", Zh("乙"))],
            OnMaster(c) ? [] : c.Kind == Kind.OwnHeader ? [M("doc", permissions)] : [M("doc", permissions), M("line", [])],
            OnMaster(c) ? [] : access, null, null, null, null, null, null, null,
            Contributions: !OnMaster(c) ? null :
                [new AppContribution("mst", "bp", new AppContributionBlock("extra", Zh("貢獻")), c.Kind != Kind.Contributed ? []
                    : [F("target", c.Extra == Extra.Signing ? FieldType.Currency : FieldType.Text), F("calc", FieldType.Formula), .. c.Extra == Extra.SecondField ? [F("second", FieldType.Text)] : Array.Empty<TemplateField>()], permissions, access)]);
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
            _ => []
        };
        var onMaster = new Dictionary<string, long> { ["bp.name"] = Name };
        if (c.Kind == Kind.MasterBase) onMaster["bp.target"] = Target;
        if (c.Extra == Extra.SecondField) (c.Kind == Kind.MasterBase ? onMaster : mine)[c.Kind switch { Kind.OwnHeader => "doc.second", Kind.OwnDetail => "line.second", Kind.MasterBase => "bp.second", _ => "mst/bp.second" }] = Second;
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
            ? Task.FromResult<List<(long, string, ApprovalDefinition)>>(c.Extra == Extra.Signing ? [(1, "ok", SignedFlow)] : []) : null);
        var conversions = MasterGrantInvariantTests.Fake<IConversionRepository>.Of((method, _) =>
            method == nameof(IConversionRepository.ListTouchingAsync) ? Task.FromResult(new List<Conversion>()) : null);
        var events = MasterGrantInvariantTests.Fake<IEventRepository>.Of((method, _) => method == nameof(IEventRepository.ListAsync) ? Task.FromResult(new List<ModuleEvent>()) : null);
        return new GroupMapPlanner(apps, modules, permissions, shared, flows, conversions, null!, new MasterSymbols(apps, modules),
            new MasterGrants(shared, permissions, modules, apps), new MasterFieldRestrictions(shared, permissions, modules, new EventHiddenGuard(events, modules, null!)));
    }

    /// <summary>關卡可以改被限制的欄位。</summary>
    private static readonly ApprovalDefinition SignedFlow = new("sequence", null, null, null,
        [new ApprovalStageDef("lead", Zh("主管"), null, new ApproverSource(ApprovalSources.Group, GroupIds: [Y]), "any", [Target], null, "block")]);

    private static ModulePermissionRows RowsOf(PermissionInputs p) => new(p.GroupPrivileges.ToList(), [], p.Scopes.ToList(), p.FieldPermissions.ToList(), []);
}
