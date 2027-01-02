using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.AppService.SharedMasters;
using DynamicModules.Application.Dynamic.TemplateService;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Formulas;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.AppService.GroupMap;

/// <summary>要給權限的一個客戶群組；幾個套件群組對應到同一個客戶群組時併成一個。預覽時還沒建立的群組 Id 是負數。</summary>
internal sealed record MasterGrantGroup(IReadOnlySet<string> Codes, long Id, I18nText Name)
{
    /// <summary>依套件群組的宣告順序。</summary>
    public static List<MasterGrantGroup> Of(IEnumerable<AppGroup> declared, Func<string, long?> idOf, IReadOnlyList<PermissionGroup> existing) =>
        declared.Select(g => (Group: g, Id: idOf(g.Code))).Where(x => x.Id is not null).GroupBy(x => x.Id!.Value)
            .Select(x => new MasterGrantGroup(x.Select(y => y.Group.Code).ToHashSet(StringComparer.Ordinal), x.Key,
                existing.FirstOrDefault(g => g.Id == x.Key)?.NameI18n ?? x.First().Group.Name)).ToList();
}

/// <summary>一筆貢獻要在主檔模組寫的權限。</summary>
/// <param name="Module">主檔模組，已經含這次新增的貢獻欄位（標好限定可見）。</param>
/// <param name="Fresh">整筆貢獻是新的：要給動作與範圍。既有貢獻只加新欄位的可見列。</param>
/// <param name="NewFields">這次新增的貢獻欄位；<paramref name="OldFields"/> 是先前就有的。</param>
/// <param name="Reattached"><paramref name="NewFields"/> 裡接回的孤兒欄位：和真正新建的不同，可能有人原本就看得到。</param>
/// <param name="OwnAccess">對自己貢獻欄位的限制。</param>
/// <param name="BaseAccess">對主檔基本欄位的收緊。</param>
internal sealed record MasterGrantInput(
    Module Module, IReadOnlyList<TemplatePermission> Permissions, bool Fresh, IReadOnlySet<long> NewFields, IReadOnlySet<long> OldFields, IReadOnlySet<long> Reattached,
    IReadOnlyList<(string Group, long FieldId, FieldAccess Access)> OwnAccess, IReadOnlyList<(string Group, long FieldId, FieldAccess Access)> BaseAccess)
{
    /// <summary>預覽時還沒建立的欄位的暫代 id 從這裡起：比真的 id 大得多，又是一般的正整數，公式引用的解析才認得（#598）。</summary>
    public const long FirstTemporaryId = 1L << 62;

    /// <summary>更新的預覽已經判定套不上的基本欄位收緊：不寫、不再列一次，只在比「多得」時當成套不上的限制。</summary>
    public IReadOnlyList<(string Group, long FieldId, FieldAccess Access)> RefusedAccess { get; init; } = [];

    /// <summary>更新的預覽：既有貢獻的基本欄位收緊單獨列成一項，套不上就不能勾、整項不寫，所以只算套或不套，不試唯讀。</summary>
    public bool WholeItems { get; init; }

    /// <param name="idOf">欄位符號（<c>主檔/模組.欄位</c>）→ 欄位 id。</param>
    /// <param name="picked">要一起決定的基本欄位收緊；這次才新增的主檔欄位沒有東西可比，由呼叫端直接寫。</param>
    /// <param name="reattached">接回的孤兒欄位 id。</param>
    /// <param name="refused">預覽已經判定套不上的基本欄位收緊（<see cref="RefusedAccess"/>）。</param>
    public static MasterGrantInput Of(AppContribution c, Module module, bool fresh, IReadOnlySet<string> added, IEnumerable<long> reattached, Func<string, long?> idOf,
        Func<AppFieldAccess, bool> picked, Func<AppFieldAccess, bool>? refused = null)
    {
        var own = c.Fields.Select(f => TemplateGraph.Qualify($"{c.Master}/{c.Module}", f.Code)).ToHashSet(StringComparer.Ordinal);
        HashSet<long> Ids(IEnumerable<string> names) => names.Select(idOf).OfType<long>().ToHashSet();
        List<(string, long, FieldAccess)> Access(IEnumerable<AppFieldAccess> rows) =>
            rows.Where(a => idOf(a.Field) is not null).Select(a => (a.Group, idOf(a.Field)!.Value, a.Access)).ToList();
        return new MasterGrantInput(module, c.Permissions, fresh, Ids(own.Where(added.Contains)), Ids(own.Where(n => !added.Contains(n))), reattached.ToHashSet(),
            Access(c.FieldAccess.Where(a => own.Contains(a.Field) && added.Contains(a.Field))),
            Access(c.FieldAccess.Where(a => !own.Contains(a.Field) && picked(a))))
            { RefusedAccess = Access(c.FieldAccess.Where(a => !own.Contains(a.Field) && refused?.Invoke(a) == true)) };
    }

    /// <summary>
    /// 預覽用：貢獻欄位還沒建立，在主檔模組的副本上加暫代的欄位（id 從 <see cref="FirstTemporaryId"/> 起），不改追蹤中的實體。只帶判斷權限要用到的設定；
    /// 公式引用得到的換成 id，這次才要新增的主檔欄位給另一個暫代 id。<paramref name="ids"/> 會補上暫代欄位的對照。
    /// </summary>
    /// <param name="reattached">接回的孤兒欄位（<paramref name="ids"/> 已有對照）：開啟時會改回啟用、設定照套件改寫，所以副本上也換成新的（#598）。</param>
    public static Module Preview(Module host, string prefix, IEnumerable<TemplateField> added, Dictionary<string, long> ids, IEnumerable<TemplateField>? reattached = null)
    {
        long IdOf(string name) => ids.TryGetValue(name, out var id) ? id : ids[name] = Math.Max(FirstTemporaryId, ids.Values.DefaultIfEmpty().Max() + 1);
        Field Field(TemplateField f) => new()
        {
            Id = IdOf(TemplateGraph.Qualify(prefix, f.Code)), ModuleId = host.Id, Key = f.Code, LabelI18n = f.Label, Type = f.Type, VisibilityRestricted = true,
            Config = new FieldConfig
            {
                ReadOnly = f.Config.ValueKind == System.Text.Json.JsonValueKind.Object && f.Config.TryGetProperty("readOnly", out var on) && on.ValueKind == System.Text.Json.JsonValueKind.True,
                ResultType = TemplateGraph.ConfigString(f.Config, "resultType"),
                Formula = TemplateGraph.FormulaOf(f) is { } formula ? FormulaReferences.Replace(formula,
                    code => FormulaReferences.IsParent(code) ? null : IdOf(TemplateGraph.Qualify(prefix, code)).ToString(System.Globalization.CultureInfo.InvariantCulture)) : null
            }
        };
        var fields = added.Select(Field).ToList();
        var renewed = (reattached ?? []).Select(Field).ToDictionary(f => f.Id);
        return new Module
        {
            Id = host.Id, Version = host.Version, Key = host.Key, ProgramCode = host.ProgramCode, NameI18n = host.NameI18n, TitleFieldId = host.TitleFieldId, TitleTemplate = host.TitleTemplate,
            Status = host.Status, Kind = host.Kind, HostEntityKey = host.HostEntityKey, SubjectPersonFieldId = host.SubjectPersonFieldId,
            SubjectDepartmentFieldId = host.SubjectDepartmentFieldId,
            Blocks = [.. host.Blocks.Select(b => !b.Fields.Any(f => renewed.ContainsKey(f.Id)) ? b
                : new Block { Id = b.Id, ModuleId = b.ModuleId, Fields = [.. b.Fields.Select(f => renewed.TryGetValue(f.Id, out var now) ? Renewed(f, now) : f)] }),
                new Block { ModuleId = host.Id, Fields = fields }], Workflow = host.Workflow
        };

        static Field Renewed(Field was, Field now)
        {
            (now.BlockId, now.Key, now.Sequence, now.Options, now.ExcludeFromAi) = (was.BlockId, was.Key, was.Sequence, was.Options, was.ExcludeFromAi);
            return now;
        }
    }
}

/// <summary>對共用主檔的權限，哪些可以給。沒列到的照套件。</summary>
internal sealed class MasterGrantPlan
{
    private readonly HashSet<(long ModuleId, long GroupId)> _withheld = [];
    private readonly HashSet<(long FieldId, long GroupId)> _unseen = [];
    private readonly Dictionary<(long FieldId, long GroupId), FieldAccess?> _access = [];

    /// <summary>OnItem 不是 null：更新時單獨列成一項的基本欄位收緊（欄位, 群組）；預覽把那一項標成不能套用，不重複列。</summary>
    public List<(MasterNotApplied Row, (long FieldId, long GroupId)? OnItem)> NotApplied { get; } = [];
    /// <summary>照套件隱藏、而群組自己現在看得到的欄位（#598）：照寫，只在開啟的預覽說一聲。</summary>
    public List<(I18nText Group, I18nText Module, I18nText Field)> Hides { get; } = [];
    /// <summary>算的時候讀到的授權與結果；更新預覽的 token 用。</summary>
    public string TokenPart { get; set; } = "";
    public List<MasterNotApplied> Rows => NotApplied.Select(x => x.Row).ToList();

    public void Withhold(long moduleId, long groupId) => _withheld.Add((moduleId, groupId));
    public void WithholdSight(long fieldId, long groupId) => _unseen.Add((fieldId, groupId));
    public void Decide(long fieldId, long groupId, FieldAccess? access) => _access[(fieldId, groupId)] = access;

    /// <summary>這個群組在這個主檔模組拿不拿得到套件給的動作、範圍與貢獻欄位。</summary>
    public bool Gives(long moduleId, long groupId) => !_withheld.Contains((moduleId, groupId));
    /// <summary>貢獻欄位可不可以替這個群組寫可見列；整組給不給另看 <see cref="Gives"/>。</summary>
    public bool Shows(long fieldId, long groupId) => !_unseen.Contains((fieldId, groupId));
    /// <summary>欄位限制（主檔基本欄位的、自己貢獻欄位的）可以寫到哪一級；null 是不寫。</summary>
    public FieldAccess? Access(long fieldId, long groupId, FieldAccess declared) => _access.TryGetValue((fieldId, groupId), out var decided) ? decided : declared;
}

/// <summary>
/// 開啟與更新積木包寫共用主檔的權限（#570）：和調整群組對應同一條規則、同一份比對（<see cref="GroupMapImpact"/>），差別只有兩點。
/// 一、一次決定好幾個群組：逐一決定，失去什麼一律和整個動作之前比，已經決定要給的疊上去；不能給的，等別的群組給了再試，直到沒有新的可以給。
/// 二、欄位的收緊（主檔基本欄位的，和接回的孤兒欄位上自己貢獻的）：要收緊的群組自己就看得到的照套件收緊，只擋「成員經其他群組、個人授權，
/// 或幾個群組合起來才看得到，會被連帶收走」的，對全部群組最後的樣子一起判斷。真正新建的貢獻欄位沒有人原本看得到，照套件。
/// 接回的欄位只要有一個群組的限制套不上，這次就不替任何群組新增它的可見列（<see cref="HeldBack"/>）：寧可少給，由管理員自己開。
/// 同一次的結果和套件宣告群組的順序無關。兩次動作（先開哪一個積木包）之間不保證：貢獻的金額欄位照比「多得」，先開的那個給的範圍會影響後開的給不給得了，
/// 兩種順序都只會少給、並列出原因（主控裁決待確認）。
/// </summary>
public sealed partial class GroupMapPlanner
{
    private static readonly AppBindings NoBindings = new(new Dictionary<string, long>(), new Dictionary<string, long>(), new Dictionary<string, long>());

    /// <summary>一個群組在一個表頭模組上要決定的事與目前的結論。</summary>
    private sealed class Share(MasterGrantGroup group, Build build, Unit unit)
    {
        public MasterGrantGroup Group => group;
        public Build Build => build;
        public Unit Unit => unit;
        public List<AppGrant> Sources { get; set; } = [];
        public IReadOnlyDictionary<long, TargetGrants> Start { get; set; } = new Dictionary<long, TargetGrants>();
        public IReadOnlyList<IReadOnlyDictionary<long, PermissionInputs>> People { get; set; } = [];
        /// <summary>欄位的收緊與目前可以套到的級別。</summary>
        public List<LevelItem> Items { get; } = [];
        public string? Problem { get; set; }
        /// <summary>決定要給之後的授權（還沒套欄位限制）；null 是還沒決定或不給。</summary>
        public IReadOnlyDictionary<long, TargetGrants>? Next { get; set; }

        /// <summary>接回的欄位上，自己貢獻欄位的限制會不會寫：隨動作一起給，整組不給就不寫；套件沒給動作、只宣告限制的照寫。真正新建的欄位一律照寫。</summary>
        public bool WritesOwn => Problem is null && (Next is not null || !unit.AllDeclared.Any());

        /// <summary>照目前的結論寫下去的樣子；<paramref name="only"/> 不是 null 時，欄位的收緊只套這一項。</summary>
        public IReadOnlyDictionary<long, TargetGrants> Outcome(LevelItem? only = null) => Restricted(Next ?? Start, WritesOwn, only);

        public IReadOnlyDictionary<long, TargetGrants> Restricted(IReadOnlyDictionary<long, TargetGrants> grants, bool own, LevelItem? only = null) =>
            Apply(grants, i => i.Level is not null && (own || i.Item.OnBase || i.Fixed) && (only is null || i == only));

        /// <summary>不論這個群組最後給不給都會寫的樣子：現有的授權，加上對真正新建欄位的限制（沒有人原本看得到，不會收走誰的）。</summary>
        public IReadOnlyDictionary<long, TargetGrants> Always => Apply(Start, i => i.Fixed);

        private IReadOnlyDictionary<long, TargetGrants> Apply(IReadOnlyDictionary<long, TargetGrants> grants, Func<LevelItem, bool> picked) =>
            Items.Where(picked).Aggregate(grants, (now, i) => With(now, i.Item.Write.Module.Id, Tightened(now[i.Item.Write.Module.Id], i.Item.FieldId, i.Level!.Value)));

        private static TargetGrants Tightened(TargetGrants now, long fieldId, FieldAccess access) =>
            now.WithField(fieldId, MasterFieldRestrictions.Strictest(now.Fields.TryGetValue(fieldId, out var had) ? [had, access] : [access]));
    }

    /// <summary>一項欄位的收緊。Fresh：隨新貢獻一起給。Fixed：真正新建的貢獻欄位，沒有人原本看得到，不必降級。Level 是目前可以套到的級別，null 是不套。
    /// Refused：更新的預覽已經判定套不上並列在那一項，這裡從一開始就不套、不再列。Whole：只有套或不套（<see cref="MasterGrantInput.WholeItems"/>）。</summary>
    private sealed class LevelItem(Restriction item, bool fresh, bool isFixed, bool refused, bool whole)
    {
        public Restriction Item => item;
        public bool Fresh => fresh;
        public bool Fixed => isFixed;
        public bool Refused => refused;
        public bool Whole => whole;
        public FieldAccess? Level { get; set; } = refused ? null : item.Want;
    }

    /// <param name="app">要開啟或更新的積木包；開啟的預覽還沒有這一筆，給一個沒有 id 的。</param>
    /// <param name="reopening">這次會一起重新開啟的共用主檔：算的時候當成已經開啟。</param>
    internal async Task<MasterGrantPlan> PlanMastersAsync(
        App app, IReadOnlyList<MasterGrantGroup> groups, IReadOnlyList<MasterGrantInput> inputs, IReadOnlySet<long> reopening, CancellationToken ct)
    {
        var plan = new MasterGrantPlan();
        if (groups.Count == 0 || inputs.Count == 0) return plan;
        var given = inputs.ToDictionary(i => i.Module.Id, i => i.Module);
        var status = new Dictionary<long, AppStatus>(await grants.AppStatusAsync(ct)) { [app.Id] = AppStatus.Open };
        foreach (var id in reopening) status[id] = AppStatus.Open;
        var (memberships, users) = (await permissions.ListMembershipsAsync(ct), await permissions.ListUsersAsync(ct));
        var rows = new Dictionary<long, ModulePermissionRows>();
        var token = new List<string>();

        var headers = new List<(Module Header, List<MasterGrantInput> Inputs)>();
        foreach (var input in inputs)
        {
            var header = await HeaderOfAsync(input.Module, ct);
            if (headers.FirstOrDefault(h => h.Header.Id == header.Id) is { Inputs: { } same }) same.Add(input);
            else headers.Add((given.GetValueOrDefault(header.Id) ?? header, [input]));
        }
        foreach (var (header, mine) in headers)
        {
            var shares = groups.Select(g => ShareOf(app, g, header, mine, rows)).OfType<Share>().ToList();
            if (shares.Count == 0) continue;
            var family = (await FamilyOfAsync(header, ct)).Select(m => given.GetValueOrDefault(m.Id) ?? m).ToList();
            var paths = await PathsAsync(shares[0].Build, header, ct);
            await LoadAsync(shares, header, family, status, memberships, users, ct);
            Decide(shares, family, status, paths);
            var held = HeldBack(shares);
            foreach (var s in shares) Conclude(plan, s, mine, held, family, paths);
            token.AddRange(shares.SelectMany(s => s.Build.Inputs.Select(i => $"{s.Group.Id}:{i}")));
        }
        plan.TokenPart = string.Join("\n", token.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Concat(plan.Rows.Select(r => $"{r.GroupId}:{r.Item.Kind}:{r.Item.ModuleKey}:{r.Item.Wanted}:{r.Item.Reason}")));
        return plan;
    }

    private static Share? ShareOf(App app, MasterGrantGroup group, Module header, List<MasterGrantInput> inputs, Dictionary<long, ModulePermissionRows> rows)
    {
        var b = new Build(group.Codes.First(), group.Id, app, NoBindings, new HashSet<string>()) { Rows = rows };
        var unit = b.UnitOf(header);
        unit.Source = GrantSource.App;
        var share = new Share(group, b, unit);
        foreach (var input in inputs)
        {
            var write = b.WriteOf(input.Module);
            var declared = input.Permissions.Where(p => group.Codes.Contains(p.Group)).ToList();
            if (declared.Count > 0 && input.Fresh && input.Module.Id == header.Id) unit.Declared.AddRange(declared);
            else if (declared.Count > 0 && (input.Fresh || input.NewFields.Count > 0)) unit.OnDetails.Add((write, declared));
            if (declared.Count > 0)
            {
                unit.Contributed.UnionWith(input.NewFields);
                unit.ContributedBefore.UnionWith(input.OldFields);
            }
            foreach (var (access, onBase, refused) in new[] { (input.OwnAccess, false, false), (input.BaseAccess, true, false), (input.RefusedAccess, true, true) })
                foreach (var f in access.Where(a => group.Codes.Contains(a.Group)).GroupBy(a => a.FieldId))
                {
                    var item = new Restriction(write, f.Key, MasterFieldRestrictions.Strictest(f.Select(a => a.Access)), onBase);
                    unit.Restrictions.Add(item);
                    share.Items.Add(new LevelItem(item, input.Fresh, isFixed: !onBase && !input.Reattached.Contains(f.Key), refused, whole: onBase && input is { WholeItems: true, Fresh: false }));
                }
        }
        return unit.AllDeclared.Any() || share.Items.Count > 0 ? share : null;
    }

    private async Task LoadAsync(List<Share> shares, Module header, List<Module> family, IReadOnlyDictionary<long, AppStatus> status,
        List<UserGroupMapping> memberships, List<AppUser> users, CancellationToken ct)
    {
        var sources = await shared.ListGrantsAsync(header.Id, ct);
        var effective = MasterGrants.Effective(sources, status);
        foreach (var s in shares) Members(s.Build, memberships, users);
        // 動作與範圍從來源記錄算：這次會一起重新開啟的主檔，權限列要等重算才會更新
        PermissionInputs FromRecords(PermissionInputs p)
        {
            var mine = p.GroupIds.Select(g => (Group: g, Grants: FromSources(header, g, effective, TargetGrants.None.Fields, TargetGrants.None.Visible))).ToList();
            return p with
            {
                GroupPrivileges = mine.Select(x => x.Grants.Privilege).OfType<GroupProgramPrivilege>().ToList(),
                Scopes = mine.Where(x => x.Grants.Scope is not null).Select(x => new ModuleDataScope { ModuleId = header.Id, GroupId = x.Group, Scope = x.Grants.Scope!.Value }).ToList(),
                ActionScopes = mine.SelectMany(x => x.Grants.ActionScopes).ToList()
            };
        }
        var people = (await PeopleAsync(shares.SelectMany(s => s.Build.Members).Distinct(StringComparer.Ordinal).ToList(), family, ct))
            .ToDictionary(p => p.Key, p => (IReadOnlyDictionary<long, PermissionInputs>)new Dictionary<long, PermissionInputs>(p.Value) { [header.Id] = FromRecords(p.Value[header.Id]) },
                StringComparer.Ordinal);
        foreach (var s in shares)
        {
            s.Sources = sources.Where(g => g.GroupId == s.Group.Id).ToList();
            s.Start = await CurrentAsync(s.Build, s.Unit, family, s.Sources, status, ct);
            s.People = s.Build.Members.Where(people.ContainsKey).Select(m => people[m]).ToList();
        }
    }

    /// <summary>
    /// 決定每個群組給不給、欄位收緊到哪一級。整組不給的群組，隨新貢獻的收緊也不寫；有收緊被降級，欄位可能因此露出來。兩件事互相影響，所以交替重算，
    /// 直到最後要寫入的完整組合沒有變化；級別只降不升、確定不給的不會再給，一定會停。依群組 id 的順序決定，不看套件宣告的順序。
    /// </summary>
    private static void Decide(List<Share> declared, List<Module> family, IReadOnlyDictionary<long, AppStatus> status, FieldWritePaths paths)
    {
        GroupMapImpact Compare(Share s, IReadOnlyDictionary<long, IReadOnlyDictionary<long, TargetGrants>> others) => new(family, s.Group.Id, s.People, s.Start,
            Declared(s.Build, s.Unit, family, s.Unit.Declared), s.Unit.OnDetails.ToDictionary(d => d.Write.Module.Id, d => Declared(s.Build, s.Unit, family, d.Rows)), paths,
            person => others.Count == 0 ? person : family.ToDictionary(m => m.Id, m => others.Where(o => person[m.Id].GroupIds.Contains(o.Key))
                .Aggregate(person[m.Id], (p, o) => GroupMapImpact.Overlay(p, m, o.Key, o.Value[m.Id]))), follow: true, unmet: Unmet(declared));

        var shares = declared.OrderBy(s => s.Group.Id).ToList();
        var together = new GroupMapTogether(family, shares.SelectMany(s => s.People), shares.ToDictionary(s => s.Group.Id, s => s.Start), paths);
        LowerRestrictions(shares, together);
        while (Give(shares, Compare, status) | LowerRestrictions(shares, together)) { }
    }

    /// <summary>
    /// 這次不替任何群組新增可見列的接回欄位：有任何一個群組對它的限制套不到宣告級別（整組不給的，限制也沒寫）。看得到、寫得進去的範圍也不當成
    /// 「跟著主檔走」放行，每個群組都照比「多得」。只看單一群組不夠：同時屬於兩個群組的人，會從沒有限制的那個得到套件要對他限制的。
    /// </summary>
    private static HashSet<long> HeldBack(IEnumerable<Share> shares) => Unmet(shares, onBase: false).Select(u => u.FieldId).ToHashSet();

    /// <summary>套不到宣告級別的限制：哪個欄位、哪個群組、套件要的級別。主檔基本欄位（<paramref name="onBase"/>）的也算；真正新建的一律照寫，不會有。</summary>
    private static List<(long FieldId, long GroupId, FieldAccess Want)> Unmet(IEnumerable<Share> shares, bool onBase = true) =>
        shares.SelectMany(s => s.Items.Where(i => !i.Fixed && (i.Item.OnBase ? onBase && i.Level != i.Item.Want : s.Problem is not null || i.Level != i.Item.Want))
            .Select(i => (i.Item.FieldId, s.Group.Id, i.Item.Want))).ToList();

    /// <summary>從頭給一輪；這一輪給不了的，等同一輪有別的群組給了再試。最後仍給不了的確定不給，有的話回 true。</summary>
    private static bool Give(List<Share> shares, Func<Share, IReadOnlyDictionary<long, IReadOnlyDictionary<long, TargetGrants>>, GroupMapImpact> compare,
        IReadOnlyDictionary<long, AppStatus> status)
    {
        // 給動作只看動作會不會讓人失去；欄位收緊的部分由 LowerRestrictions 看
        var plain = new Dictionary<long, IReadOnlyDictionary<long, TargetGrants>>();
        var waiting = shares.Where(s => s.Problem is null && s.Unit.AllDeclared.Any()).ToList();
        var reasons = new Dictionary<Share, string>();
        foreach (var s in waiting) s.Next = null;
        // 還沒給的，先疊上一定會寫的限制；已經確定不給的、只宣告限制的，寫下去的樣子不會再因為給不給而變
        var restricted = shares.Where(s => s.Items.Count > 0).ToDictionary(s => s.Group.Id, s => waiting.Contains(s) ? s.Always : s.Outcome());
        var held = HeldBack(shares);
        for (var given = true; given;)
        {
            given = false;
            foreach (var s in waiting.ToList())
            {
                var proposal = Shared(s.Build, s.Unit, GrantSource.App, s.Start[s.Unit.Header.Id], s.Sources, status);
                var problem = proposal.Problem;
                var next = s.Unit.OnDetails.Select(d => d.Write.Module.Id).Aggregate(With(s.Start, s.Unit.Header.Id, proposal.After),
                    (now, id) => With(now, id, now[id] with { Visible = now[id].Visible.Union(s.Unit.Contributed).ToHashSet() }));
                if (held.Count > 0)
                    next = next.ToDictionary(x => x.Key, x => x.Value with { Visible = x.Value.Visible.Except(held).Union(s.Start[x.Key].Visible).ToHashSet() });
                if (problem is null && compare(s, plain).Loses(next)) problem = WouldTighten;
                var tight = s.Restricted(next, own: true);
                if (problem is null && compare(s, restricted) is var impact && impact.Exceeds(tight))
                    problem = impact.Exceeds(Forced(tight, s.Unit)) ? WouldExceed : FieldExposed;
                if (problem is not null) { reasons[s] = problem; continue; }
                (plain[s.Group.Id], restricted[s.Group.Id], s.Next, given) = (next, tight, next, true);
                waiting.Remove(s);
            }
        }
        foreach (var s in waiting)
        {
            s.Problem = reasons[s];
            Refuse(s.Build, s.Unit, s.Problem, s.Start);
            // 主檔基本欄位的收緊也跟著不寫，別的群組可能因此給不了，一律列出來
            s.Build.NotApplied.AddRange(s.Items.Where(i => i.Fresh && (i.Item.OnBase || (s.Problem == FieldExposed && i.Level != i.Item.Want)))
                .Select(i => Refused(i.Item, i.Level != i.Item.Want ? WouldTighten : s.Problem)));
            foreach (var i in s.Items.Where(i => i.Fresh && i.Item.OnBase)) i.Level = null;
        }
        return waiting.Count > 0;
    }

    /// <summary>
    /// 欄位的收緊降到最後的組合不會收走不該收的為止：隱藏不行就試唯讀，再不行就不套（<see cref="LevelItem.Whole"/> 的不試唯讀）。每一輪只降真的會收走的那幾項，而且都對同一個狀態判斷，不看先後。有降級回 true。
    /// </summary>
    private static bool LowerRestrictions(List<Share> shares, GroupMapTogether together)
    {
        Dictionary<long, IReadOnlyDictionary<long, TargetGrants>> Each(Func<Share, IReadOnlyDictionary<long, TargetGrants>> of) => shares.ToDictionary(s => s.Group.Id, of);
        var lowered = false;
        while (shares.SelectMany(s => s.Items.Where(i => i.Level is not null && !i.Fixed && (i.Item.OnBase || s.WritesOwn))).ToList() is { Count: > 0 } items)
        {
            var after = Each(s => s.Outcome());
            var takes = together.Against(after);
            if (!takes(after)) break;
            var guilty = items.Where(i => takes(Each(s => s.Outcome(only: i)))).ToList();
            // 單看每一項都沒事、合起來才會收走的，全部降一級
            foreach (var i in guilty.Count > 0 ? guilty : items) i.Level = i.Level == FieldAccess.Hidden && !i.Whole ? FieldAccess.ReadOnly : null;
            lowered = true;
        }
        return lowered;
    }

    private static void Conclude(MasterGrantPlan plan, Share s, List<MasterGrantInput> inputs, IReadOnlySet<long> held, List<Module> family, FieldWritePaths paths)
    {
        // 群組自己現在（整個動作之前）看得到的欄位：照有效權限算，沒有價格權的金額、引用隱藏來源的公式本來就看不到（#598）
        var seenNow = new Lazy<HashSet<long>>(() => GroupMapImpact.Of(
                family.ToDictionary(m => m.Id, m => GroupMapImpact.Overlay(GroupMapImpact.OnlyIn(s.Group.Id, family)[m.Id], m, s.Group.Id, s.Start[m.Id])),
                family.Select(m => (m, GroupMapImpact.AllVisible(m))).ToList(), paths)
            .Seen.Keys.Where(k => k.Item1 == PermissionAction.Read).Select(k => k.Item2).ToHashSet());
        MasterNotApplied Row(GroupMapNotApplied item) => new(s.Group.Id > 0 ? s.Group.Id : null, s.Group.Name, item);
        plan.NotApplied.AddRange(s.Build.NotApplied.Select(n => (Row(n), ((long, long)?)null)));
        if (s.Problem is not null)
            foreach (var input in inputs) plan.Withhold(input.Module.Id, s.Group.Id);
        foreach (var i in s.Items)
        {
            // 整組不給時，接回欄位的限制也不寫；真正新建的照寫，否則同屬別的群組的人會看到套件要對他隱藏的
            plan.Decide(i.Item.FieldId, s.Group.Id, s.Problem is null || i.Item.OnBase || i.Fixed ? i.Level : null);
            if (i.Level == FieldAccess.Hidden && !i.Fixed && (s.Problem is null || i.Item.OnBase) && seenNow.Value.Contains(i.Item.FieldId)
                && family.SelectMany(m => m.Blocks.SelectMany(b => b.Fields).Select(f => (Module: m, Field: f))).First(x => x.Field.Id == i.Item.FieldId) is var seen)
                plan.Hides.Add((s.Group.Name, seen.Module.NameI18n, seen.Field.LabelI18n));   // 只給說明用，不影響給不給
            // 整組不給的，隨新貢獻的收緊已經在上面列過原因
            if (i.Level == i.Item.Want || i.Refused || (i.Fresh && s.Problem is not null)) continue;
            plan.NotApplied.Add((Row(Refused(i.Item, WouldTighten)), i.Fresh || !i.Item.OnBase ? null : (i.Item.FieldId, s.Group.Id)));
        }
        foreach (var fieldId in held) plan.WithholdSight(fieldId, s.Group.Id);
        // 整組不給的，上面已經列過原因
        if (s.Problem is null)
            plan.NotApplied.AddRange(Unopened(s, inputs.Select(i => i.Module).ToList(), held)
                .Select(x => (Row(new GroupMapNotApplied("field", x.Module.Key, x.Module.NameI18n, x.Field.LabelI18n, "visible", FieldExposed)), ((long, long)?)null)));
    }

    /// <summary>
    /// 套件要讓這個群組看得到、這次卻沒開放的貢獻欄位：<paramref name="held"/> 裡的，加上（間接）引用它們、因此一起看不到的公式。
    /// 群組早就有可見列的、套件本來就要對它隱藏的不算。
    /// </summary>
    private static IEnumerable<(Module Module, Field Field)> Unopened(Share s, IReadOnlyList<Module> modules, IReadOnlySet<long> held)
    {
        var fields = modules.SelectMany(m => m.Blocks.SelectMany(b => b.Fields).Select(f => (Module: m, Field: f))).ToList();
        var hides = s.Items.Where(i => i.Item.Want == FieldAccess.Hidden).Select(i => i.Item.FieldId).ToHashSet();
        bool Expected((Module Module, Field Field) x) =>
            s.Unit.Contributed.Contains(x.Field.Id) && !s.Start[x.Module.Id].Visible.Contains(x.Field.Id) && !hides.Contains(x.Field.Id);
        var unseen = fields.Where(x => held.Contains(x.Field.Id) && Expected(x)).Select(x => x.Field.Id).ToHashSet();
        // 直接看引用的內容：預覽時還沒建立的欄位用的是暫代 id
        while (unseen.Count > 0 && fields.Where(x => x.Field.Type == FieldType.Formula && !unseen.Contains(x.Field.Id)
                   && FormulaReferences.Tokens(x.Field.Config.Formula).Any(t => long.TryParse(t, out var id) && unseen.Contains(id))).Select(x => x.Field.Id).ToList() is { Count: > 0 } more)
            unseen.UnionWith(more);
        return fields.Where(x => unseen.Contains(x.Field.Id) && Expected(x));
    }
}
