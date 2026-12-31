using System.Collections.Concurrent;
using System.Reflection;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.AppService.GroupMap;
using DynamicModules.Application.Dynamic.AppService.SharedMasters;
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
/// 開啟與更新積木包給共用主檔的權限（#570）：把小範圍的組合全部跑過，用 <see cref="PermissionResolver"/> 算每個人套用前後真正讀得到、改得了什麼，
/// 直接驗不變式，不問規劃器自己的判斷。規劃器是 internal（Application 不開 InternalsVisibleTo），所以用反射呼叫；repository 換成記憶體裡的，不碰資料庫。
/// </summary>
public class MasterGrantInvariantTests(ITestOutputHelper output)
{
    private const long Bp = 1, Line = 2, Name = 10, Target = 11, Parent = 20, Outside = 9;
    private const PermissionAction Read = PermissionAction.Read, Edit = PermissionAction.Edit, Pricing = PermissionAction.Pricing;

    /// <summary>主檔原有的欄位、接回的貢獻欄位（可能有人原本就看得到）、真正新建的貢獻欄位。</summary>
    public enum Kind { Base, Reattached, Fresh }

    /// <summary>一組動作與範圍；null 是沒有這個動作。</summary>
    private sealed record Rights(DataScope? Read = null, DataScope? Edit = null, DataScope? Pricing = null)
    {
        public IEnumerable<(PermissionAction Action, DataScope Scope)> Rows =>
            new[] { (MasterGrantInvariantTests.Read, Read), (MasterGrantInvariantTests.Edit, Edit), (MasterGrantInvariantTests.Pricing, Pricing) }
                .Where(x => x.Item2 is not null).Select(x => (x.Item1, x.Item2!.Value));
        public DataScope? this[PermissionAction action] => Rows.Where(r => r.Action == action).Select(r => (DataScope?)r.Scope).FirstOrDefault();
        public override string ToString() => Rows.Any() ? string.Join("+", Rows.Select(r => $"{r.Action}:{r.Scope}")) : "無";
    }

    /// <summary>一個套件群組：套件宣告的、對欄位的限制，和對應到的客戶群組原有的授權、可見列。</summary>
    private sealed record Side(Rights Declared, FieldAccess? Want, Rights Had, bool Saw = false)
    {
        public override string ToString() => $"宣告 {Declared}／限制 {(Want is { } w ? w : "無")}／原有 {Had}{(Saw ? "＋可見列" : "")}";
    }

    /// <summary>人的群組用旗標記：1 是甲、2 是乙、4 是不在對應裡的群組。</summary>
    private sealed record Case(Kind Kind, bool Money, Side A, Side B, Rights Out, bool OutSaw, int[] People)
    {
        /// <summary>要限制的欄位在主檔的明細上；動作與範圍在表頭，明細沿用。</summary>
        public bool OnDetail { get; init; }
        /// <summary>更新：貢獻先前就在，套件宣告的動作早就給了，這次只加基本欄位的限制（#599）。</summary>
        public bool AddsLimits { get; init; }
        public long FieldModule => OnDetail ? Line : Bp;

        public int Weight => new[] { A.Declared, B.Declared, A.Had, B.Had, Out }.Sum(r => r.Rows.Count()) + People.Length * 2 + (Money ? 1 : 0) + (A.Saw ? 1 : 0)
            + (B.Saw ? 1 : 0) + (OutSaw ? 1 : 0) + (A.Want is null ? 0 : 1) + (B.Want is null ? 0 : 1);
        public override string ToString() => $"{Kind}{(Money ? "（金額）" : "")}{(OnDetail ? "（明細）" : "")}{(AddsLimits ? "（既有貢獻只加限制）" : "")}；甲：{A}；乙：{B}；外部：{Out}{(OutSaw ? "＋可見列" : "")}；人：{string.Join("、", People.Select(Who))}";
    }

    private static string Who(int person) => string.Concat((person & 1) != 0 ? "甲" : "", (person & 2) != 0 ? "乙" : "", (person & 4) != 0 ? "外" : "");

    // ---- 不變式 ----

    [Fact]
    public void EveryCombination_NobodyLosesOrGains_AndOrderDoesNotMatter() =>
        Check(from kind in Enum.GetValues<Kind>() from c in Exhaustive(kind) select c, expected: 3 * PerKind, counted: "");

    /// <summary>表頭加明細（#599）：動作與範圍在表頭，要限制的欄位在明細。</summary>
    [Fact]
    public void EveryCombination_FieldOnADetailModule_KeepsTheSameInvariants_599() =>
        Check(from kind in Enum.GetValues<Kind>() from c in Exhaustive(kind) select c with { OnDetail = true }, expected: 3 * PerKind, counted: "");

    /// <summary>更新時既有貢獻只加限制（#599）：不給新的動作，限制只能收走要限制的群組自己給的；表頭與明細的欄位都跑。</summary>
    [Fact]
    public void EveryCombination_ExistingContributionAddsOnlyLimits_KeepsTheSameInvariants_599() =>
        Check(from detail in new[] { false, true } from c in Exhaustive(Kind.Base) select c with { OnDetail = detail, AddsLimits = true }, expected: 2 * PerKind, counted: "");

    private const int PerKind = 27 * 28 / 2 * 12;

    private static IEnumerable<Case> Exhaustive(Kind kind)
    {
        DataScope?[] scopes = [null, DataScope.Own, DataScope.All];
        FieldAccess?[] wants = [null, FieldAccess.ReadOnly, FieldAccess.Hidden];
        var none = new Rights();
        var sides = (from r in scopes from e in scopes from w in wants select new Side(new Rights(r, e), w, none)).ToList();
        // 外部群組沒有任何授權時，屬不屬於它都一樣，所以「無」就是只屬於甲、乙的那三種人
        Rights[] outside = [new(DataScope.Own), new(DataScope.All), new(Edit: DataScope.Own)];
        var worlds = new[] { 1, 2, 3 }.Select(p => (Person: p, Out: none)).Concat(from p in new[] { 5, 6, 7 } from o in outside select (Person: p, Out: o)).ToList();
        // 甲乙對調就是另一種 id 順序，每一組本來就兩種都跑，所以只列一半
        return from i in Enumerable.Range(0, sides.Count) from j in Enumerable.Range(i, sides.Count - i)
            from w in worlds
            select new Case(kind, false, sides[i], sides[j], w.Out, false, [w.Person]);
    }

    /// <summary>窮舉沒有涵蓋、但出過事的幾個面向：對應到的群組原本就有權限或可見列、金額欄位與價格權、好幾種人同時存在。組合太多，用固定種子取樣。</summary>
    [Fact]
    public void SampledCombinations_WithExistingRightsAndMoney_KeepTheSameInvariants()
    {
        const int count = 3_000;
        var random = new Random(570);
        T Pick<T>(params T[] of) => of[random.Next(of.Length)];
        DataScope? Scope() => Pick<DataScope?>(null, null, DataScope.Own, DataScope.All);
        Rights Some() => new(Scope(), Scope(), Scope());
        Side SideOf() => new(Some(), Pick<FieldAccess?>(null, FieldAccess.ReadOnly, FieldAccess.Hidden), Pick(new Rights(), Some()), Pick(true, false));
        var cases = Enumerable.Range(0, count).Select(_ => new Case(Pick(Enum.GetValues<Kind>()), Pick(true, false), SideOf(), SideOf(), Some(), Pick(true, false),
            Enumerable.Range(1, 7).Where(p => p != 4 && random.Next(3) == 0).DefaultIfEmpty(3).ToArray())).ToList();
        // 新建的欄位不可能原本就有可見列；基本欄位不看可見列
        Check(cases.Select(c => c.Kind == Kind.Reattached ? c : c with { OutSaw = false, A = c.A with { Saw = false }, B = c.B with { Saw = false } }), expected: count,
            counted: $"{SmallerGains} 18、{SmallerLoses} 1、{MoneyOrder} 1");
    }

    /// <summary>
    /// 已知限制（#570，等裁決）：金額欄位上，先給的群組讓另一個給不了，之後自己也因為對方的限制沒寫而不給，不會回頭重試；換另一種 id 順序就給得了一個。
    /// 只會少給、都列得出來，不會多給。修好時這裡和取樣的筆數會一起變，不要改成例外。
    /// </summary>
    [Fact]
    public void KnownLimit_MoneyField_OneOrderGivesNobody()
    {
        var c = new Case(Kind.Base, true, new Side(new Rights(DataScope.All), FieldAccess.ReadOnly, new Rights()),
            new Side(new Rights(Edit: DataScope.Own, Pricing: DataScope.All), null, new Rights()), new Rights(), false, [3]);
        var (first, second) = (Apply(c, 1, 2), Apply(c, 2, 1));
        (first.GivesA, first.GivesB, second.GivesA, second.GivesB).Should().Be((true, false, false, false));
        ProblemsOf(c).Should().Equal(MoneyOrder);
    }

    /// <summary>順序不同、結果不同，但已經裁決接受的：金額的已知限制，和合起來超出時給 id 較小的（兩個都給會多得、或會失去）。分開計數，筆數固定，變多變少都要看。</summary>
    private const string MoneyOrder = "順序：金額已知限制", SmallerGains = "順序：合起來多得", SmallerLoses = "順序：合起來失去";

    private void Check(IEnumerable<Case> cases, int expected, string counted)
    {
        var (count, broken) = (0, new ConcurrentBag<(Case Case, string Problem)>());
        Parallel.ForEach(cases, c =>
        {
            Interlocked.Increment(ref count);
            foreach (var problem in ProblemsOf(c)) broken.Add((c, problem));
        });
        var known = broken.Where(b => b.Problem is MoneyOrder or SmallerGains or SmallerLoses).ToList();
        var counts = string.Join("、", known.GroupBy(b => b.Problem).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Key} {g.Count()}"));
        output.WriteLine($"{count} 組（每組兩種 id 順序），違例 {broken.Count - known.Count}；{counts}");
        count.Should().Be(expected);
        // 每一類只列最小的重現
        var least = broken.Except(known).GroupBy(b => $"{b.Problem.Split('：')[0]}／{b.Case.Kind}").OrderBy(g => g.Key)
            .Select(g => $"{g.Key}（{g.Count()}）\n{string.Join("\n", g.OrderBy(b => b.Case.Weight).Take(3).Select(b => $"  {b.Case}\n    → {b.Problem}"))}").ToList();
        // 併成一段再比：BeEmpty 只會印出第一類
        string.Join("\n", least).Should().BeEmpty();
        counts.Should().Be(counted);
    }

    private static IEnumerable<string> ProblemsOf(Case c)
    {
        var (first, second) = (Apply(c, 1, 2), Apply(c, 2, 1));
        foreach (var world in new[] { first, second })
            foreach (var problem in Broken(c, world)) yield return $"{problem}（甲的 id 是 {world.A}）";
        if (c.People.All(p => Same(Effective(first, p, first.After), Effective(second, p, second.After)))) yield break;
        // 例外（裁決：合起來超出時給 id 較小的）：兩種順序各只給了 id 較小的那一個，而且兩個都給確實會讓人得到不該有的或失去原有的。
        // 規劃是拿每個群組自己的宣告比，所以這裡的「不該有」也包含一個給價格、另一個給讀取，合起來才看得到、哪一個都沒單獨宣告的金額
        if (first is { GivesA: true, GivesB: false } && second is { GivesA: false, GivesB: true })
        {
            var both = Broken(c, first with { GivesB = true, After = Merge(first.After, second.After) }, eachAlone: true).ToList();
            var (gains, loses) = (both.Any(p => p.StartsWith("多得", StringComparison.Ordinal)), both.Any(p => p.StartsWith("失去", StringComparison.Ordinal)));
            if (gains) yield return SmallerGains;
            if (loses) yield return SmallerLoses;
            if (gains || loses) yield break;
        }
        yield return c.Money ? MoneyOrder : "順序不同結果不同";
    }

    /// <param name="eachAlone">金額要同一個群組自己的宣告就看得到才算有給；平常是他所屬的群組合起來算。</param>
    private static IEnumerable<string> Broken(Case c, World w, bool eachAlone = false)
    {
        foreach (var person in c.People)
        {
            var (before, after) = (Effective(w, person, w.Before), Effective(w, person, w.After));
            var mine = new[] { (Side: c.A, Id: w.A, In: (person & 1) != 0), (Side: c.B, Id: w.B, In: (person & 2) != 0) }.Where(x => x.In).ToList();
            foreach (var action in new[] { Read, Edit, Pricing })
                foreach (var field in new[] { 0, Name, Target })
                {
                    var (had, has) = (before(action, field), after(action, field));
                    if (!DataScopeOrder.AllCovered(had, has) && !TakenByOwnRestriction(action, field, has))
                        yield return $"失去：{Who(person)} 的 {action} {(field == 0 ? "動作" : field == Name ? "名稱" : "欄位")} 從 {Text(had)} 變 {Text(has)}";
                    if (!DataScopeOrder.AllCovered(has, [.. had, .. Allowed(action, field)]))
                        yield return $"多得：{Who(person)} 的 {action} {(field == 0 ? "動作" : field == Name ? "名稱" : "欄位")} 從 {Text(had)} 變 {Text(has)}";
                }

            // 例外（裁決：套件要對這個群組收緊，由開啟、更新的人決定）：要限制的群組自己單獨就看得到（改得了）、套用後自己也沒有了，
            // 而且拿掉這些群組給的，這個人本來就沒有更多
            bool TakenByOwnRestriction(PermissionAction action, long field, IReadOnlyList<DataScope> has)
            {
                if (field != Target) return false;
                bool Alone(long id, State state) => Effective(w, w.A == id ? 1 : 2, state)(action, field).Count > 0;
                var givers = mine.Where(m => Restricts(m.Side, action) && Alone(m.Id, w.Before) && !Alone(m.Id, w.After)).Select(m => m.Id).ToHashSet();
                return givers.Count > 0 && DataScopeOrder.AllCovered(Effective(w, person, w.Before.Without(givers))(action, field), has);
            }

            // 他所屬的套件群組宣告的，先扣掉他所屬的套件群組宣告的限制
            IReadOnlyList<DataScope> Allowed(PermissionAction action, long field)
            {
                if (field == Target && mine.Any(m => Restricts(m.Side, action))) return [];
                // 例外（裁決：共用主檔設計 §6 的聯集）：貢獻欄位跟著這個人在主檔上的讀取與修改範圍走（看不看得到兩個都算）；
                // 金額看不看得到不在內，照樣比
                if (field == Target && c.Kind != Kind.Base && mine.Any(m => m.Side.Declared.Rows.Any()) && !(c.Money && action == Read))
                    return action == Read ? [.. after(Read, 0), .. after(Edit, 0)] : after(action, 0);
                var given = mine.SelectMany(m => m.Side.Declared.Rows).ToList();
                // 例外（裁決：看不看得到不分動作）：改得到的記錄本來就看得到，不算多得
                var scopes = given.Where(g => g.Action == action || (action == Read && field != 0 && g.Action == Edit)).Select(g => g.Scope).ToList();
                // 金額要有價格權才看得到、改得了：套件給的只到讀取（修改）與價格都涵蓋的範圍
                if (field != Target || !c.Money) return scopes;
                var priced = mine.Select(m => m.Side.Declared.Rows.ToList()).ToList();
                if (!eachAlone) priced = [given];
                return priced.SelectMany(rows => rows.Where(g => g.Action == action || (action == Read && g.Action == Edit)).Select(g => g.Scope)
                    .Where(s => rows.Any(g => g.Action == Pricing && DataScopeOrder.Covers(g.Scope, s)))).ToList();
            }
        }

        // 沒有照寫的要列得出來
        foreach (var (side, id, gives, wrote) in new[] { (c.A, w.A, w.GivesA, w.WroteA), (c.B, w.B, w.GivesB, w.WroteB) })
        {
            if (!gives && side.Declared.Rows.Any() && !w.Listed.Contains((id, "access"))) yield return "沒列出：整組不給";
            if (side.Want is { } want && c.Kind == Kind.Base && wrote != want && !w.Listed.Contains((id, "field"))) yield return $"沒列出：基本欄位要 {want}，只寫 {wrote}";
        }
    }

    private static bool Restricts(Side side, PermissionAction action) => action != Pricing && (side.Want == FieldAccess.Hidden || (side.Want == FieldAccess.ReadOnly && action == Edit));

    private static string Text(IReadOnlyList<DataScope> scopes) => scopes.Count == 0 ? "無" : string.Join("+", scopes);

    // ---- 授權狀態與真正的有效權限 ----

    /// <summary>主檔上的全部授權：每個群組的動作與範圍、欄位限制、可見列。</summary>
    private sealed record State(IReadOnlyList<AppGrant> Grants, IReadOnlyDictionary<long, FieldAccess> Limits, IReadOnlySet<long> Sees)
    {
        /// <summary>拿掉這幾個群組給的動作與可見列，欄位限制留著。</summary>
        public State Without(IReadOnlySet<long> groups) => this with { Grants = Grants.Where(g => !groups.Contains(g.GroupId)).ToList(), Sees = Sees.Except(groups).ToHashSet() };
    }

    private static State Merge(State x, State y) => new([.. x.Grants, .. y.Grants],
        x.Limits.Concat(y.Limits).GroupBy(l => l.Key).ToDictionary(g => g.Key, g => g.Any(l => l.Value == FieldAccess.Hidden) ? FieldAccess.Hidden : FieldAccess.ReadOnly),
        x.Sees.Union(y.Sees).ToHashSet());

    /// <summary>甲、乙的 id，套用前後，和規劃的結論。</summary>
    private sealed record World(long A, long B, Module Module, Module? Detail, State Before, State After, bool GivesA, bool GivesB, FieldAccess? WroteA, FieldAccess? WroteB, HashSet<(long, string)> Listed)
    {
        public List<long> GroupsOf(int person) => [.. (person & 1) != 0 ? new[] { A } : [], .. (person & 2) != 0 ? new[] { B } : [], .. (person & 4) != 0 ? new[] { Outside } : []];
    }

    private static readonly Dictionary<long, AppStatus> Open = new() { [5] = AppStatus.Open };

    /// <param name="holdsField">這個模組就是欄位所在的模組：限制與可見列在它上面。</param>
    private static PermissionInputs InputsOf(List<long> groups, State state, bool holdsField = true)
    {
        var effective = MasterGrants.Effective(state.Grants.Where(g => groups.Contains(g.GroupId)), Open);
        return new PermissionInputs(new AppUser { UserId = string.Join(",", groups) }, groups,
            effective.Keys.Select(k => k.Group).Distinct().Select(g => new GroupProgramPrivilege
            {
                GroupId = g, ProgramCode = "bp", CanRead = effective.ContainsKey((g, Read)), CanEdit = effective.ContainsKey((g, Edit)), CanAmt = effective.ContainsKey((g, Pricing))
            }).ToList(), null,
            effective.Where(e => e.Key.Action == Read).Select(e => new ModuleDataScope { ModuleId = Bp, GroupId = e.Key.Group, Scope = e.Value[0] }).ToList(),
            !holdsField ? [] : state.Limits.Where(l => groups.Contains(l.Key)).Select(l => new FieldPermission { FieldId = Target, GroupId = l.Key, Access = l.Value }).ToList(), [], new HashSet<string>(),
            effective.SelectMany(e => e.Value.Select(s => new ModuleActionScope { ModuleId = Bp, GroupId = e.Key.Group, Action = e.Key.Action, Scope = s })).ToList(),
            !holdsField ? [] : state.Sees.Where(groups.Contains).Select(g => new FieldGrant { FieldId = Target, GroupId = g }).ToList());
    }

    /// <summary>（動作, 欄位）→ 範圍；欄位 0 是動作本身。讀取是看得到，讀取與修改哪個看得到都算；修改是改得了；價格只看動作本身。</summary>
    private static Func<PermissionAction, long, IReadOnlyList<DataScope>> Effective(World w, int person, State state)
    {
        var inputs = InputsOf(w.GroupsOf(person), state, holdsField: w.Detail is null);
        var (read, edit) = (PermissionResolver.Resolve(w.Module, inputs, forAction: Read), PermissionResolver.Resolve(w.Module, inputs, forAction: Edit));
        var on = new[] { Read, Edit, Pricing }.ToDictionary(a => a,
            a => read.Can(a) ? DataScopeOrder.Maximal(PermissionResolver.ScopesFor(w.Module, inputs, a)) : (IReadOnlyList<DataScope>)[]);
        var (lineRead, lineEdit) = (read, edit);
        if (w.Detail is { } detail)
        {
            var own = InputsOf(w.GroupsOf(person), state) with { GroupPrivileges = [], Scopes = [], ActionScopes = [] };
            (lineRead, lineEdit) = (PermissionResolver.ResolveDetail(w.Module, detail, inputs, own, Read), PermissionResolver.ResolveDetail(w.Module, detail, inputs, own, Edit));
        }
        return (action, field) =>
        {
            var (seen, written) = field == Target ? (lineRead, lineEdit) : (read, edit);
            return field == 0 ? on[action] : action switch
            {
                Read => DataScopeOrder.Maximal([.. seen.HiddenFieldIds.Contains(field) ? [] : on[Read], .. written.HiddenFieldIds.Contains(field) ? [] : on[Edit]]),
                Edit => written.HiddenFieldIds.Contains(field) || written.ReadOnlyFieldIds.Contains(field) ? [] : on[Edit],
                _ => []
            };
        };
    }

    private static bool Same(Func<PermissionAction, long, IReadOnlyList<DataScope>> x, Func<PermissionAction, long, IReadOnlyList<DataScope>> y) =>
        new[] { Read, Edit, Pricing }.All(a => new[] { 0, Name, Target }.All(f => x(a, f).SequenceEqual(y(a, f))));

    // ---- 呼叫規劃器，照它的結論寫 ----

    private static readonly Assembly App = typeof(GroupMapPlanner).Assembly;
    private static readonly Type GroupType = App.GetType("DynamicModules.Application.Dynamic.AppService.GroupMap.MasterGrantGroup", true)!;
    private static readonly Type InputType = App.GetType("DynamicModules.Application.Dynamic.AppService.GroupMap.MasterGrantInput", true)!;
    private static readonly Type PlanType = App.GetType("DynamicModules.Application.Dynamic.AppService.GroupMap.MasterGrantPlan", true)!;
    private static readonly MethodInfo Plan = typeof(GroupMapPlanner).GetMethod("PlanMastersAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static World Apply(Case c, long a, long b)
    {
        var name = new Field { Id = Name, ModuleId = Bp, Key = "name", Type = FieldType.Text, Config = new FieldConfig() };
        var target = new Field { Id = Target, ModuleId = c.FieldModule, Key = "target", Type = c.Money ? FieldType.Currency : FieldType.Text, VisibilityRestricted = c.Kind != Kind.Base, Config = new FieldConfig() };
        var module = new Module { Id = Bp, Key = "bp", ProgramCode = "bp", Blocks = [new Block { ModuleId = Bp, Fields = c.OnDetail ? [name] : [name, target] }] };
        var detail = !c.OnDetail ? null : new Module { Id = Line, Key = "line", ProgramCode = "line", Blocks = [new Block { ModuleId = Line, Fields =
        [
            new Field { Id = Parent, ModuleId = Line, Key = "parent", Type = FieldType.Reference,
                Config = new FieldConfig { RefTarget = new ReferenceTarget(ReferenceTarget.ModuleKind, "bp"), Relation = ReferenceRelation.Detail } },
            target
        ] }] };
        var groups = new[] { (Code: "a", Side: c.A, Id: a), (Code: "b", Side: c.B, Id: b) };
        IEnumerable<AppGrant> Rows(Rights rights, long group, GrantSource kind) => rights.Rows.Select(r => new AppGrant
            { SourceKind = kind, AppId = kind == GrantSource.App ? 5 : null, ModuleId = Bp, GroupId = group, Action = r.Action, Scope = r.Scope });
        var before = new State([.. groups.SelectMany(g => Rows(g.Side.Had, g.Id, GrantSource.Manual)),
            .. c.AddsLimits ? groups.SelectMany(g => Rows(g.Side.Declared, g.Id, GrantSource.App)) : [], .. Rows(c.Out, Outside, GrantSource.Manual)],
            new Dictionary<long, FieldAccess>(), groups.Where(g => g.Side.Saw).Select(g => g.Id).Concat(c.OutSaw ? [Outside] : []).ToHashSet());
        var world = new World(a, b, module, detail, before, before, false, false, null, null, []);

        var contributed = c.Kind == Kind.Base ? new HashSet<long>() : [Target];
        var access = groups.Where(g => g.Side.Want is not null).Select(g => (g.Code, Target, g.Side.Want!.Value)).ToList();
        var permissions = groups.SelectMany(g => g.Side.Declared.Rows.Select(r => new TemplatePermission(g.Code,
            new PrivilegesDto(r.Action == Read, false, r.Action == Edit, false, false, r.Action == Pricing, false), r.Scope))).ToList();
        var nothing = new List<(string, long, FieldAccess)>();
        object InputOf(Module on, List<TemplatePermission> given, bool holdsField) => Activator.CreateInstance(InputType, on, given, !c.AddsLimits,
            holdsField ? contributed : new HashSet<long>(), new HashSet<long>(), holdsField && c.Kind == Kind.Reattached ? contributed : new HashSet<long>(),
            holdsField && c.Kind != Kind.Base ? access : nothing, holdsField && c.Kind == Kind.Base ? access : nothing)!;
        // 欄位在明細時是兩筆貢獻：表頭的給動作；明細的只帶限制，有貢獻欄位時才另外宣告同樣的權限（決定誰看得到）
        object[] inputs = detail is null ? [InputOf(module, permissions, true)]
            : [InputOf(module, permissions, false), InputOf(detail, c.Kind == Kind.Base ? [] : permissions, true)];
        var plan = Run(PlannerOver(world, c), ListOf(GroupType, groups.Select(g => Activator.CreateInstance(GroupType, new HashSet<string> { g.Code }, g.Id, new I18nText([KeyValuePair.Create("zh-TW", g.Code)]))!)),
            ListOf(InputType, inputs));

        // 和開啟、更新的寫入相同：給的寫動作與可見列，限制寫到規劃的級別（實際的寫入由 SharedMasterGrantImpactTests 驗）
        T Ask<T>(string method, params object[] args) => (T)PlanType.GetMethod(method)!.Invoke(plan, args)!;
        var given = groups.Where(g => Ask<bool>("Gives", Bp, g.Id) && g.Side.Declared.Rows.Any()).ToList();
        var wrote = groups.Where(g => g.Side.Want is not null).Select(g => (g.Id, Access: Ask<FieldAccess?>("Access", Target, g.Id, g.Side.Want!.Value))).ToDictionary(x => x.Id, x => x.Access);
        var after = new State([.. before.Grants, .. c.AddsLimits ? [] : given.SelectMany(g => Rows(g.Side.Declared, g.Id, GrantSource.App))],
            wrote.Where(x => x.Value is not null).ToDictionary(x => x.Key, x => x.Value!.Value),
            before.Sees.Union(c.Kind == Kind.Base ? [] : given.Where(g => Ask<bool>("Gives", c.FieldModule, g.Id) && Ask<bool>("Shows", Target, g.Id)).Select(g => g.Id)).ToHashSet());
        var rows = (List<MasterNotApplied>)PlanType.GetProperty("Rows")!.GetValue(plan)!;
        return world with
        {
            After = after, GivesA = given.Any(g => g.Id == a), GivesB = given.Any(g => g.Id == b), WroteA = wrote.GetValueOrDefault(a), WroteB = wrote.GetValueOrDefault(b),
            Listed = rows.Select(r => (r.GroupId!.Value, r.Item.Kind)).ToHashSet()
        };
    }

    private static object Run(GroupMapPlanner planner, object groups, object inputs)
    {
        var task = (Task)Plan.Invoke(planner, [new App { Id = 5, Key = "pack", Status = AppStatus.Open }, groups, inputs, new HashSet<long>(), CancellationToken.None])!;
        task.GetAwaiter().GetResult();
        return task.GetType().GetProperty("Result")!.GetValue(task)!;
    }

    private static Array ListOf(Type type, IEnumerable<object> items)
    {
        var all = items.ToArray();
        var typed = Array.CreateInstance(type, all.Length);
        all.CopyTo(typed, 0);
        return typed;
    }

    private static GroupMapPlanner PlannerOver(World w, Case c)
    {
        var everyone = c.People.ToDictionary(p => $"u{p}", w.GroupsOf);
        var all = InputsOf([w.A, w.B, Outside], w.Before);
        var shared = Fake<ISharedMasterRepository>.Of((method, _) => method switch
        {
            nameof(ISharedMasterRepository.ListGrantsAsync) => Task.FromResult(w.Before.Grants.ToList()),
            nameof(ISharedMasterRepository.ListFieldGrantsAsync) => Task.FromResult(all.FieldGrants!.ToList()),
            nameof(ISharedMasterRepository.ListActionScopesAsync) => Task.FromResult(all.ActionScopes!.ToList()),
            nameof(ISharedMasterRepository.ListFieldRestrictionsAsync) => Task.FromResult(new List<MasterFieldRestriction>()),
            _ => null
        });
        var permissions = Fake<IPermissionRepository>.Of((method, args) => method switch
        {
            nameof(IPermissionRepository.ListMembershipsAsync) =>
                Task.FromResult(everyone.SelectMany(p => p.Value.Select(g => new UserGroupMapping { UserId = p.Key, GroupId = g })).ToList()),
            nameof(IPermissionRepository.ListUsersAsync) => Task.FromResult(everyone.Keys.Select(u => new AppUser { UserId = u }).ToList()),
            nameof(IPermissionRepository.LoadModuleRowsAsync) => 
                Task.FromResult(((Module)args[0]!).Id == Bp ? new ModulePermissionRows(all.GroupPrivileges.ToList(), [], all.Scopes.ToList(), [], []) : new ModulePermissionRows([], [], [], [], [])),
            nameof(IPermissionRepository.LoadInputsBatchAsync) => Task.FromResult<IReadOnlyDictionary<string, PermissionInputs?>>(
                ((IReadOnlyCollection<string>)args[0]!).ToDictionary(u => u, u => (PermissionInputs?)InputsOf(everyone[u], w.Before, holdsField: ((Module)args[1]!).Id == c.FieldModule))),
            _ => null
        });
        var modules = Fake<IModuleRepository>.Of((method, args) => method switch
        {
            nameof(IModuleRepository.ListDetailModulesAsync) => Task.FromResult<IReadOnlyList<(Module, Field)>>(
                w.Detail is { } line && (string)args[0]! == "bp" ? [(line, line.Blocks[0].Fields[0])] : []),
            nameof(IModuleRepository.GetByKeyAsync) => Task.FromResult((string)args[0]! == "bp" ? w.Module : null),
            _ => null
        });
        var apps = Fake<IAppRepository>.Of((method, _) => method == nameof(IAppRepository.ListAsync) ? Task.FromResult(new List<App>()) : null);
        var flows = Fake<IApprovalFlowRepository>.Of((method, _) => method == nameof(IApprovalFlowRepository.ListDefinitionsInUseAsync)
            ? Task.FromResult(new List<(long, string, ApprovalDefinition)>()) : null);
        var conversions = Fake<IConversionRepository>.Of((method, _) => method == nameof(IConversionRepository.ListTouchingAsync) ? Task.FromResult(new List<Conversion>()) : null);
        return new GroupMapPlanner(apps, modules, permissions, shared, flows, conversions, null!, null!, new MasterGrants(shared, permissions, modules, apps), null!);
    }

    /// <summary>只回答規劃用得到的幾個查詢；問了別的就丟例外，不默默回空值。</summary>
    public class Fake<T> : DispatchProxy where T : class
    {
        private Func<string, object?[], object?> _answer = (_, _) => null;

        public static T Of(Func<string, object?[], object?> answer)
        {
            var proxy = Create<T, Fake<T>>();
            ((Fake<T>)(object)proxy)._answer = answer;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            _answer(method!.Name, args ?? []) ?? throw new NotSupportedException($"{typeof(T).Name}.{method.Name}");
    }
}
