using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.AppService.SharedMasters;
using DynamicModules.Application.Dynamic.PermissionService.Data;
using DynamicModules.Application.Dynamic.TemplateService;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Data.Configurations;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.AppService.GroupMap;

/// <summary>一個積木包的對應現況：基準裡的套件內容與群組對應。</summary>
public sealed record GroupMapSource(App App, AppBaseline Baseline, AppPackageData Package, Dictionary<string, long?> Map);

/// <summary>一個模組要寫的東西；全部由伺服器算出，預覽與套用同一份。</summary>
public sealed class GroupMapWrite(Module module)
{
    public Module Module { get; } = module;
    /// <summary>一般模組：合併後的動作與範圍；null 是不用改。</summary>
    public (PrivilegesDto Privileges, DataScope Scope)? Access { get; set; }
    /// <summary>共用主檔模組：記成來源（主檔自己或貢獻者），之後重算。</summary>
    public List<(GrantSource Kind, PrivilegesDto Privileges, DataScope Scope)> Sources { get; } = [];
    public Dictionary<long, FieldAccess> Fields { get; } = [];
    public List<long> Options { get; } = [];
    public List<long> VisibleFields { get; } = [];
    /// <summary>共用主檔基本欄位的收緊，記成這個積木包的來源；現在的限制已經一樣嚴或更嚴時也記，別的來源拿掉之後才不會跟著不見。</summary>
    public Dictionary<long, FieldAccess> BaseFields { get; } = [];
}

/// <summary>給人看的預覽，與套用時要寫的東西。</summary>
public sealed record GroupMapPlan(GroupMapPreview Preview, List<GroupMapWrite> Writes);

/// <summary>
/// 調整群組對應的計算（階段 5 設計 §9.3，U-05 只增不減）：拿基準裡積木包群組的定義對照目標群組現在的權限，只列新增與放寬。
/// 一個表頭模組（連同明細）的動作與範圍是一個整體：套下去會讓任何人失去權限、得到套件沒給的權限、範圍無法比較，或必要的欄位限制套不上，
/// 就整組不套、列出原因，不套一半。判斷集中在 <see cref="GroupMapImpact"/>。預覽與套用都用它。
/// </summary>
public sealed partial class GroupMapPlanner(
    IAppRepository apps, IModuleRepository modules, IPermissionRepository permissions, ISharedMasterRepository shared,
    IApprovalFlowRepository flows, IConversionRepository conversions, AppPackageSource packages, MasterSymbols symbols, MasterGrants grants, MasterFieldRestrictions restrictions)
{
    private static readonly PermissionAction[] AllActions = Enum.GetValues<PermissionAction>();
    /// <summary>建立新群組的預覽還沒有群組 id；資料庫的 id 從 1 開始。</summary>
    public const long NewGroup = 0;

    // 沒有套用的原因（畫面依代碼選文字）
    private const string WouldTighten = "wouldTighten", WouldExceed = "wouldExceed", NotComparable = "notComparable",
        FieldExposed = "fieldExposed", Protected = "protected", Managed = "managed";

    /// <summary>沒有基準（範本、更新功能上線前開啟的）或基準讀不回來時 Source 是 null。</summary>
    public async Task<GroupMapSource?> LoadAsync(App app, CancellationToken ct)
    {
        if (await apps.GetBaselineAsync(app.Id, ct) is not { } baseline) return null;
        if ((await packages.ReadAsync(baseline.PackageJson, ct)).Package is not { } package) return null;
        return new GroupMapSource(app, baseline, package, JsonSerializer.Deserialize<Dictionary<string, long?>>(baseline.GroupMapJson) ?? []);
    }

    /// <summary>
    /// 簽核流程裡因為這個群組開啟時沒有對應、現在仍由備援頂替（或沒有通知）的來源。看**目前生效的簽核定義**，不從群組對應反推：
    /// 之後補了對應，流程不會跟著改，仍要列；管理員在設計器接回去就不列。流程已刪除的不列。
    /// </summary>
    public async Task<List<AppApprovalFlowCodec.Substitution>> SubstitutionsAsync(GroupMapSource source, string code, CancellationToken ct)
    {
        var others = source.Package.Groups.Select(g => g.Code).Where(c => c != code).ToHashSet(StringComparer.Ordinal);
        var result = new List<AppApprovalFlowCodec.Substitution>();
        foreach (var f in source.Package.ApprovalFlows)
        {
            var declared = AppApprovalFlowCodec.Substitutions(f, others, source.Package.Groups, "").Where(s => s.Group == code).ToList();
            if (declared.Count == 0 || await flows.ModuleKeyOfAsync(f.Code, ct) is not { } moduleKey
                || await flows.GetByKeyAsync(f.Code, ct) is not { CurrentVersionId: { } versionId }
                || await flows.GetVersionAsync(versionId, ct) is not { } version) continue;
            result.AddRange(ApprovalSubstitutions.Unresolved(f, version.Definition, declared, source.Map).Select(s => s with { ModuleKey = moduleKey }));
        }
        return result;
    }

    /// <param name="target">目標群組 id；建立新群組的預覽是 <see cref="NewGroup"/>。</param>
    public async Task<GroupMapPlan> PlanAsync(GroupMapSource source, AppGroup group, long target, I18nText targetName,
        IReadOnlyList<PermissionGroup> allGroups, CancellationToken ct)
    {
        var (app, package) = (source.App, source.Package);
        var bindings = await apps.GetBindingsAsync(app.Id, ct);
        var excluded = (JsonSerializer.Deserialize<List<string>>(source.Baseline.ExcludedFieldsJson) ?? []).ToHashSet(StringComparer.Ordinal);
        var build = new Build(group.Code, target, app, bindings, excluded);
        await MembersAsync(build, ct);
        var others = OthersOf(build, source);
        Limit(build, others, package.FieldAccess, name => bindings.Fields.TryGetValue(name, out var id) ? id : null);

        foreach (var m in package.Modules)
        {
            var declared = m.Permissions.Where(p => p.Group == group.Code).ToList();
            var fields = package.FieldAccess.Where(a => a.Group == group.Code && TemplateGraph.SplitQualified(a.Field)?.Module == m.Code).ToList();
            var options = package.OptionScopes.Where(o => o.Groups.Contains(group.Code) && TemplateGraph.SplitQualified(o.Option)?.Module == m.Code).ToList();
            if (declared.Count == 0 && fields.Count == 0 && options.Count == 0) continue;
            var member = app.Modules.FirstOrDefault(x => x.Code == m.Code);
            if (member is null || await modules.GetByIdAsync(member.ModuleId, includeChildren: true, ct) is not { } module)
            {
                build.Skipped.Add(new GroupMapSkipped("module", m.Code, m.Name));
                continue;
            }
            var write = build.WriteOf(module);
            var unit = build.UnitOf(await HeaderOfAsync(module, ct));
            if (app.Kind == AppKind.Master) unit.Source = GrantSource.Master;
            unit.Declared.AddRange(declared);
            Restrict(build, unit, write, fields, build.Bindings.Fields, onBase: false, name => LabelOf(m, name));
            Options(build, write, await RowsAsync(build, module, ct), options, m);
        }

        if (package.Contributions.Count > 0) await ContributionsAsync(build, source, others, ct);
        foreach (var unit in build.Units) await DecideAsync(build, unit, ct);

        var current = source.Map.GetValueOrDefault(group.Code);
        var preview = new GroupMapPreview(
            TokenOf(source, group.Code, target, targetName, build), group.Code, group.Name, current,
            current is { } id ? allGroups.FirstOrDefault(g => g.Id == id)?.NameI18n : null, target == NewGroup ? null : target, targetName,
            build.Modules, build.Fields, build.Options, build.NotApplied, build.Skipped, await SubstitutionsAsync(source, group.Code, ct));
        return new GroupMapPlan(preview, build.Writes);
    }

    /// <summary>計算途中的累積。Members 是目標群組的成員（不含系統管理員，他不受限制影響）；Inputs 是算的時候讀到的授權，全部進 token。</summary>
    private sealed class Build(string group, long target, App app, AppBindings bindings, IReadOnlySet<string> excluded)
    {
        public string Group => group;
        public long Target => target;
        public App App => app;
        public AppBindings Bindings => bindings;
        public IReadOnlySet<string> Excluded => excluded;
        public List<string> Members { get; } = [];
        /// <summary>目標群組與它的成員所屬的全部群組：只有這些群組的授權會影響結果。</summary>
        public HashSet<long> Groups { get; } = [target];
        public List<string> Inputs { get; } = [];
        public List<GroupMapModule> Modules { get; } = [];
        public List<GroupMapField> Fields { get; } = [];
        public List<GroupMapOption> Options { get; } = [];
        public List<GroupMapNotApplied> NotApplied { get; } = [];
        public List<GroupMapSkipped> Skipped { get; } = [];
        public List<GroupMapWrite> Writes { get; } = [];
        public List<Unit> Units { get; } = [];
        /// <summary>套件對其他已對應群組宣告的欄位限制（欄位, 客戶群組, 級別），只留 <see cref="Groups"/> 裡的；有沒有生效由 <see cref="UnmetAsync"/> 比。</summary>
        public List<(long FieldId, long GroupId, FieldAccess Want)> Limits { get; } = [];
        /// <summary>每個模組現在的權限列：一次規劃只讀一次（規劃途中不寫入）。</summary>
        public Dictionary<long, ModulePermissionRows> Rows { get; init; } = [];

        public GroupMapWrite WriteOf(Module module)
        {
            if (Writes.FirstOrDefault(w => w.Module.Id == module.Id) is { } had) return had;
            var write = new GroupMapWrite(module);
            Writes.Add(write);
            return write;
        }

        public Unit UnitOf(Module header)
        {
            if (Units.FirstOrDefault(u => u.Header.Id == header.Id) is { } had) return had;
            var unit = new Unit(header);
            Units.Add(unit);
            return unit;
        }
    }

    /// <summary>一起決定的單位：一個表頭模組的動作與範圍，連同它與明細上必要的欄位限制。Source 不是 null 代表共用主檔模組（授權記成來源）。</summary>
    private sealed class Unit(Module header)
    {
        public Module Header { get; } = header;
        public GrantSource? Source { get; set; }
        /// <summary>宣告在表頭上的權限。</summary>
        public List<TemplatePermission> Declared { get; } = [];
        /// <summary>貢獻時宣告在主檔明細上的權限：和開啟時一樣記在明細，不是表頭的權限（明細沿用表頭），只決定看得到貢獻的欄位。</summary>
        public List<(GroupMapWrite Write, List<TemplatePermission> Rows)> OnDetails { get; } = [];
        public IEnumerable<TemplatePermission> AllDeclared => Declared.Concat(OnDetails.SelectMany(d => d.Rows));
        public List<Restriction> Restrictions { get; } = [];
        /// <summary>這個積木包貢獻的限定可見欄位；有動作權限的群組看得到。</summary>
        public HashSet<long> Contributed { get; } = [];
        /// <summary>同一個積木包先前就貢獻的欄位：不必再給，但套件給的權限包含看得到它們（新的公式可能引用）。</summary>
        public HashSet<long> ContributedBefore { get; } = [];
    }

    /// <param name="OnBase">貢獻者收緊主檔的基本欄位：記成來源（<see cref="MasterFieldRestrictions"/>）。</param>
    private sealed record Restriction(GroupMapWrite Write, long FieldId, FieldAccess Want, bool OnBase);

    /// <summary>打算給的動作與範圍；Problem 不是 null 代表寫不出來（不可比較）。</summary>
    private sealed record Proposal(TargetGrants After, List<GroupMapChange> Changes, string? Problem);

    private async Task MembersAsync(Build b, CancellationToken ct)
    {
        if (b.Target == NewGroup) return;
        Members(b, await permissions.ListMembershipsAsync(ct), await permissions.ListUsersAsync(ct));
    }

    private static void Members(Build b, List<UserGroupMapping> memberships, List<AppUser> users)
    {
        var admins = users.Where(u => u.IsSystemAdmin).Select(u => u.UserId).ToHashSet(StringComparer.Ordinal);
        foreach (var user in memberships.Where(m => m.GroupId == b.Target).Select(m => m.UserId).Distinct().Order(StringComparer.Ordinal))
        {
            var groups = memberships.Where(m => m.UserId == user).Select(m => m.GroupId).Order().ToList();
            b.Inputs.Add($"member:{user}:{admins.Contains(user)}:{string.Join(",", groups)}");
            if (admins.Contains(user)) continue;
            b.Members.Add(user);
            b.Groups.UnionWith(groups);
        }
    }

    /// <summary>
    /// 其他套件群組現在對應到的客戶群組，只留會影響這次結果的（目標群組與成員的其他群組）；和這次調整的群組對應到同一個客戶群組的也算。
    /// </summary>
    private static ILookup<string, long> OthersOf(Build b, GroupMapSource source) =>
        source.Map.Where(m => m.Key != b.Group && m.Value is { } id && b.Groups.Contains(id)).ToLookup(m => m.Key, m => m.Value!.Value, StringComparer.Ordinal);

    private static void Limit(Build b, ILookup<string, long> others, IEnumerable<AppFieldAccess> declared, Func<string, long?> idOf)
    {
        foreach (var a in declared.Where(a => !b.Excluded.Contains(a.Field)))
            foreach (var group in others[a.Group])
                if (idOf(a.Field) is { } field) b.Limits.Add((field, group, a.Access));
    }

    /// <summary>
    /// 其他已對應群組「宣告了、現況比宣告寬」的欄位限制（#599）：開啟或調整當下會收走別人的權限而沒套上，或管理員事後放寬的，兩種分不出來，一律當成沒生效。
    /// 屬於那個群組的人，套件不算有給他那個欄位，所以這次新給的不能讓他看到或改到；既有的權限不動。
    /// </summary>
    private async Task<List<(long FieldId, long GroupId, FieldAccess Want)>> UnmetAsync(Build b, List<Module> family, CancellationToken ct)
    {
        var unmet = new List<(long FieldId, long GroupId, FieldAccess Want)>();
        foreach (var module in family)
        {
            var fields = module.Blocks.SelectMany(x => x.Fields).Select(f => f.Id).ToHashSet();
            var limits = b.Limits.Where(l => fields.Contains(l.FieldId)).GroupBy(l => (l.FieldId, l.GroupId)).ToList();
            if (limits.Count == 0) continue;
            var now = (await RowsAsync(b, module, ct)).FieldPermissions.ToDictionary(p => (p.FieldId, p.GroupId), p => p.Access);
            foreach (var g in limits)
            {
                var want = MasterFieldRestrictions.Strictest(g.Select(l => l.Want));
                if (!now.TryGetValue(g.Key, out var level) || (want == FieldAccess.Hidden && level != FieldAccess.Hidden)) unmet.Add((g.Key.FieldId, g.Key.GroupId, want));
            }
        }
        b.Inputs.AddRange(unmet.Select(u => $"unmet:{u.FieldId}:{u.GroupId}:{u.Want}"));
        return unmet;
    }

    /// <summary>動作權限所在的模組：明細沿用最上層表頭。</summary>
    private async Task<Module> HeaderOfAsync(Module module, CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { module.Key };
        while (ModuleRelations.ParentKeyOf(module) is { } parent && seen.Add(parent) && await modules.GetByKeyAsync(parent, includeChildren: true, ct) is { } header)
            module = header;
        return module;
    }

    /// <summary>表頭與它底下的全部明細（含子表、不是套件裡的明細）：授權跟著表頭走，都會受影響。</summary>
    private async Task<List<Module>> FamilyOfAsync(Module header, CancellationToken ct)
    {
        var family = new List<Module> { header };
        for (var i = 0; i < family.Count; i++)
            foreach (var (child, _) in await modules.ListDetailModulesAsync(family[i].Key, ct))
                if (family.All(m => m.Id != child.Id)) family.Add(child);
        return family;
    }

    /// <summary>套件宣告的欄位限制；欄位找不到的列進略過。</summary>
    private static void Restrict(Build b, Unit unit, GroupMapWrite write, List<AppFieldAccess> declared, IReadOnlyDictionary<string, long> ids, bool onBase,
        Func<string, I18nText?> label)
    {
        foreach (var g in declared.GroupBy(a => a.Field, StringComparer.Ordinal))
        {
            if (b.Excluded.Contains(g.Key)) continue;
            if (ids.TryGetValue(g.Key, out var fieldId))
                unit.Restrictions.Add(new Restriction(write, fieldId, MasterFieldRestrictions.Strictest(g.Select(a => a.Access)), onBase));
            else b.Skipped.Add(new GroupMapSkipped("field", g.Key, label(g.Key)));
        }
    }

    /// <summary>決定一個單位要寫什麼：先看動作與範圍能不能整組給，再看欄位限制套不套得上，最後才放寬目標群組現有的隱藏欄位。</summary>
    private async Task DecideAsync(Build b, Unit unit, CancellationToken ct)
    {
        if (!unit.AllDeclared.Any() && unit.Restrictions.Count == 0) return;
        var family = await FamilyOfAsync(unit.Header, ct);
        var sources = unit.Source is null ? [] : (await shared.ListGrantsAsync(unit.Header.Id, ct)).Where(g => g.GroupId == b.Target).ToList();
        var status = new Dictionary<long, AppStatus>(await grants.AppStatusAsync(ct)) { [b.App.Id] = AppStatus.Open };
        var start = await CurrentAsync(b, unit, family, sources, status, ct);
        var (people, paths, unmet) = (await PeopleAsync(b.Members, family, ct), await PathsAsync(b, unit.Header, ct), await UnmetAsync(b, family, ct));
        GroupMapImpact Impact(List<(long, long, FieldAccess)> held) => new(family, b.Target, people.Values, start, Declared(b, unit, family, unit.Declared),
            unit.OnDetails.ToDictionary(d => d.Write.Module.Id, d => Declared(b, unit, family, d.Rows)), paths, unmet: held);
        var impact = Impact(unmet);

        var write = b.WriteOf(unit.Header);
        var header = start[unit.Header.Id];
        var proposal = !unit.AllDeclared.Any() ? null : unit.Source is { } kind ? Shared(b, unit, kind, header, sources, status) : Own(b, unit, header);
        var problem = proposal?.Problem;
        var next = start;
        if (proposal is not null && problem is null)
        {
            next = unit.OnDetails.Select(d => d.Write.Module.Id).Aggregate(With(start, unit.Header.Id, proposal.After),
                (now, id) => With(now, id, now[id] with { Visible = now[id].Visible.Union(unit.Contributed).ToHashSet() }));
            if (impact.Loses(next)) problem = WouldTighten;
        }

        var (chosen, refused) = (new List<(Restriction Item, FieldAccess Access)>(), new List<GroupMapNotApplied>());
        if (problem is null)
        {
            next = await RestrictAsync(unit, impact, start, next, b.Target, chosen, refused, ct);
            // 這次的限制全部照套件套上、其他群組的限制也都不缺，還是超出：是動作或範圍本身；否則是欄位限制套不上。兩邊要同時補齊才看得出來
            if (proposal is not null && impact.Exceeds(next)) problem = Impact([]).Exceeds(Forced(next, unit)) ? WouldExceed : FieldExposed;
        }
        if (problem is not null)
        {
            Refuse(b, unit, problem, start);
            (next, chosen) = (start, []);
            if (problem != FieldExposed) refused = [];
        }
        else if (proposal is not null) Accept(b, unit, write, proposal, start);
        b.NotApplied.AddRange(refused);
        foreach (var (item, access) in chosen)
        {
            var before = start[item.Write.Module.Id].Fields.TryGetValue(item.FieldId, out var had) ? had : (FieldAccess?)null;
            (item.OnBase ? item.Write.BaseFields : item.Write.Fields)[item.FieldId] = access;
            if (before is null) b.Fields.Add(FieldOf(item, null, access));
        }

        // 目標群組現在是隱藏、套件只要唯讀：放寬。共用主檔裡有來源記錄的限制是別的積木包或管理員設的，不蓋過去；
        // 對應到同一個群組的其他套件群組要隱藏它的，現在有生效，放寬之後就沒有了，照沒生效的比（#599）
        GroupMapImpact Relaxing(Restriction item) => b.Limits.Any(l => l == (item.FieldId, b.Target, FieldAccess.Hidden))
            ? Impact([.. unmet, (item.FieldId, b.Target, FieldAccess.Hidden)]) : impact;
        foreach (var item in unit.Restrictions.Where(r => !r.OnBase && r.Want == FieldAccess.ReadOnly && start[r.Write.Module.Id].Fields.GetValueOrDefault(r.FieldId, FieldAccess.ReadOnly) == FieldAccess.Hidden))
        {
            var relaxed = With(next, item.Write.Module.Id, next[item.Write.Module.Id].WithField(item.FieldId, FieldAccess.ReadOnly));
            if ((await shared.ListFieldRestrictionsAsync([item.FieldId], ct)).Any(r => r.GroupId == b.Target)) b.NotApplied.Add(Refused(item, Managed));
            else if (Relaxing(item).Exceeds(relaxed)) b.NotApplied.Add(Refused(item, Impact([]).Exceeds(relaxed) ? WouldExceed : FieldExposed));
            else
            {
                next = relaxed;
                item.Write.Fields[item.FieldId] = FieldAccess.ReadOnly;
                b.Fields.Add(FieldOf(item, FieldAccess.Hidden, FieldAccess.ReadOnly));
            }
        }
    }

    /// <summary>
    /// 欄位限制：目標群組還沒有設定的，在不讓任何人失去現有權限的前提下寫得越嚴越好（欄位例外取使用者所有群組最嚴，寫了會連帶影響成員的其他群組）；
    /// 比套件要的寬就列進沒有套用。已有設定的不收緊。
    /// </summary>
    private async Task<IReadOnlyDictionary<long, TargetGrants>> RestrictAsync(Unit unit, GroupMapImpact impact, IReadOnlyDictionary<long, TargetGrants> start,
        IReadOnlyDictionary<long, TargetGrants> next, long target, List<(Restriction, FieldAccess)> chosen, List<GroupMapNotApplied> refused, CancellationToken ct)
    {
        foreach (var item in unit.Restrictions)
        {
            var module = item.Write.Module;
            if (start[module.Id].Fields.TryGetValue(item.FieldId, out var had))
            {
                if (had == FieldAccess.ReadOnly && item.Want == FieldAccess.Hidden) refused.Add(Refused(item, WouldTighten));
                else if (item.OnBase) chosen.Add((item, item.Want));
                continue;
            }
            var reason = WouldTighten;
            FieldAccess? pick = null;
            foreach (var access in item.Want == FieldAccess.Hidden ? new[] { FieldAccess.Hidden, FieldAccess.ReadOnly } : [FieldAccess.ReadOnly])
            {
                // 標題欄位、標題樣板與自動動作用到的欄位不能隱藏（同權限頁與開啟的守衛）
                if (await restrictions.CheckAsync(module, [(item.FieldId, target, access)], ct) is not null) { reason = Protected; continue; }
                var tried = With(next, module.Id, next[module.Id].WithField(item.FieldId, access));
                if (impact.Loses(tried)) continue;
                (pick, next) = (access, tried);
                break;
            }
            if (pick is { } picked) chosen.Add((item, picked));
            if (pick != item.Want) refused.Add(Refused(item, reason));
        }
        return next;
    }

    /// <summary>套件的欄位限制全部照套（只用來分辨超出的原因）。</summary>
    private static IReadOnlyDictionary<long, TargetGrants> Forced(IReadOnlyDictionary<long, TargetGrants> grants, Unit unit) =>
        unit.Restrictions.Aggregate(grants, (now, r) => now[r.Write.Module.Id].Fields.GetValueOrDefault(r.FieldId, FieldAccess.ReadOnly) == FieldAccess.Hidden
            ? now : With(now, r.Write.Module.Id, now[r.Write.Module.Id].WithField(r.FieldId, r.Want)));

    private static IReadOnlyDictionary<long, TargetGrants> With(IReadOnlyDictionary<long, TargetGrants> grants, long moduleId, TargetGrants value) =>
        new Dictionary<long, TargetGrants>(grants) { [moduleId] = value };

    /// <summary>宣告在表頭的範圍裡最寬的（沒寫範圍是全部）；超過一個代表彼此無法比較。不依宣告順序。</summary>
    private static IReadOnlyList<DataScope> ScopesOf(Unit unit) => DataScopeOrder.Maximal(unit.Declared.Select(p => p.Scope ?? DataScope.All));

    private static bool Gives(Unit unit, PermissionAction action) => unit.Declared.Any(p => MasterGrants.Has(p.Privileges, action));

    /// <summary>整組不給：表頭的宣告列動作與範圍；宣告在明細上的不是表頭的權限，列那個明細裡看不到的貢獻欄位。</summary>
    private static void Refuse(Build b, Unit unit, string problem, IReadOnlyDictionary<long, TargetGrants> start)
    {
        if (unit.Declared.Count > 0)
        {
            var scopes = ScopesOf(unit);
            b.NotApplied.Add(new GroupMapNotApplied("access", unit.Header.Key, unit.Header.NameI18n, null, scopes.Count == 1 ? CamelEnum.Text(scopes[0]) : null, problem)
                { Actions = AllActions.Where(a => Gives(unit, a)).ToList(), Scopes = scopes.Count == 1 ? null : scopes });
        }
        foreach (var module in unit.OnDetails.Select(d => d.Write.Module))
            b.NotApplied.AddRange(module.Blocks.SelectMany(x => x.Fields).Where(f => unit.Contributed.Contains(f.Id) && !start[module.Id].Visible.Contains(f.Id))
                .OrderBy(f => f.Id).Select(f => new GroupMapNotApplied("field", module.Key, module.NameI18n, f.LabelI18n, "visible", problem)));
    }

    /// <summary>設定成唯讀仍寫得進去的欄位：由轉換與簽核流程的定義決定，一起進 token，預覽後改了就要重新預覽。</summary>
    private async Task<FieldWritePaths> PathsAsync(Build b, Module header, CancellationToken ct)
    {
        var paths = FieldWritePaths.Of(header.Id, await conversions.ListTouchingAsync(header.Id, ct),
            (await flows.ListDefinitionsInUseAsync(header.Id, ct)).Select(f => f.Definition).ToList());
        b.Inputs.Add($"converted:{header.Id}:{string.Join(",", paths.Converted.Order())}");
        b.Inputs.Add($"signable:{header.Id}:{string.Join(",", paths.Signable.Order())}:{paths.Signed}");
        return paths;
    }

    private async Task<ModulePermissionRows> RowsAsync(Build b, Module module, CancellationToken ct) =>
        b.Rows.TryGetValue(module.Id, out var rows) ? rows : b.Rows[module.Id] = await permissions.LoadModuleRowsAsync(module, ct);

    /// <summary>目標群組現在的授權（依模組），並把讀到的授權記進 token 的輸入。</summary>
    private async Task<IReadOnlyDictionary<long, TargetGrants>> CurrentAsync(Build b, Unit unit, List<Module> family, List<AppGrant> sources,
        IReadOnlyDictionary<long, AppStatus> status, CancellationToken ct)
    {
        var current = new Dictionary<long, TargetGrants>();
        foreach (var module in family)
        {
            var rows = await RowsAsync(b, module, ct);
            var contributed = module.Blocks.SelectMany(x => x.Fields).Where(f => f.VisibilityRestricted).Select(f => f.Id).ToList();
            var visible = contributed.Count == 0 ? [] : (await shared.ListFieldGrantsAsync(contributed, ct)).Where(g => b.Groups.Contains(g.GroupId)).ToList();
            var fields = rows.FieldPermissions.Where(p => p.GroupId == b.Target).ToDictionary(p => p.FieldId, p => p.Access);
            var seen = visible.Where(g => g.GroupId == b.Target).Select(g => g.FieldId).ToHashSet();
            current[module.Id] = module.Id == unit.Header.Id && unit.Source is not null
                ? FromSources(module, b.Target, MasterGrants.Effective(sources, status), fields, seen)
                : new TargetGrants(rows.GroupPrivileges.FirstOrDefault(p => p.GroupId == b.Target), rows.Scopes.FirstOrDefault(s => s.GroupId == b.Target)?.Scope,
                    [], fields, seen);
            Note(b, module, rows, visible);
        }
        if (unit.Source is null) return current;
        b.Inputs.AddRange((await shared.ListActionScopesAsync(unit.Header.Id, ct)).Where(s => b.Groups.Contains(s.GroupId))
            .Select(s => $"scope:{s.ModuleId}:{s.GroupId}:{s.Action}:{s.Scope}"));
        b.Inputs.AddRange(sources.Select(g => $"grant:{g.ModuleId}:{g.SourceKind}:{g.AppId}:{g.Action}:{g.Scope}:{(g.AppId is { } id ? status.GetValueOrDefault(id) : null)}"));
        b.Inputs.AddRange((await shared.ListFieldRestrictionsAsync(family.SelectMany(m => m.Blocks).SelectMany(x => x.Fields).Select(f => f.Id).ToList(), ct))
            .Where(r => r.GroupId == b.Target).Select(r => $"restriction:{r.FieldId}:{r.SourceKind}:{r.AppId}:{r.Access}"));
        return current;
    }

    private static void Note(Build b, Module module, ModulePermissionRows rows, List<FieldGrant> visible)
    {
        static string P(ProgramPrivilege p) => string.Join("", AllActions.Where(a => Has(p, a)).Select(a => (int)a));
        b.Inputs.Add($"module:{module.Id}:{module.Key}:{string.Join(",", module.Blocks.SelectMany(x => x.Fields).OrderBy(f => f.Id).Select(f => $"{f.Id}/{f.Type}/{f.VisibilityRestricted}/{f.Config.ReadOnly}/{f.Config.TraceTotal?.AllowsBaseline}"))}");
        b.Inputs.AddRange(rows.GroupPrivileges.Where(p => b.Groups.Contains(p.GroupId)).Select(p => $"group:{module.Id}:{p.GroupId}:{P(p)}"));
        b.Inputs.AddRange(rows.UserPrivileges.Where(p => b.Members.Contains(p.UserId)).Select(p => $"user:{module.Id}:{p.UserId}:{P(p)}"));
        b.Inputs.AddRange(rows.Scopes.Where(s => b.Groups.Contains(s.GroupId)).Select(s => $"range:{module.Id}:{s.GroupId}:{s.Scope}"));
        b.Inputs.AddRange(rows.FieldPermissions.Where(p => b.Groups.Contains(p.GroupId)).Select(p => $"field:{p.FieldId}:{p.GroupId}:{p.Access}"));
        b.Inputs.AddRange(visible.Select(g => $"visible:{g.FieldId}:{g.GroupId}:{g.SourceKind}:{g.AppId}"));
    }

    private async Task<Dictionary<string, IReadOnlyDictionary<long, PermissionInputs>>> PeopleAsync(IReadOnlyCollection<string> members, List<Module> family, CancellationToken ct)
    {
        var people = members.ToDictionary(u => u, _ => new Dictionary<long, PermissionInputs>(), StringComparer.Ordinal);
        if (people.Count == 0) return [];
        foreach (var module in family)
            foreach (var (user, inputs) in await permissions.LoadInputsBatchAsync(members, module, ct))
                if (inputs is not null) people[user][module.Id] = inputs;
        return people.Where(p => p.Value.Count == family.Count)
            .ToDictionary(p => p.Key, p => (IReadOnlyDictionary<long, PermissionInputs>)p.Value, StringComparer.Ordinal);
    }

    /// <summary>
    /// 套件給這個群組的授權，寫成和目標群組同一種形狀。範圍逐動作記：一般模組雖然只存得下一個範圍，套件對同一個群組宣告多列、範圍不同時
    /// 先併成最寬再當上限，就會把讀取也放寬成修改的範圍。
    /// </summary>
    private static IReadOnlyDictionary<long, TargetGrants> Declared(Build b, Unit unit, List<Module> family, List<TemplatePermission> rows)
    {
        var fields = unit.Restrictions.GroupBy(r => r.Write.Module.Id)
            .ToDictionary(g => g.Key, g => (IReadOnlyDictionary<long, FieldAccess>)g.GroupBy(r => r.FieldId)
                .ToDictionary(x => x.Key, x => MasterFieldRestrictions.Strictest(x.Select(r => r.Want))));
        var scopes = rows.SelectMany(p => AllActions.Where(a => MasterGrants.Has(p.Privileges, a)).Select(a => (Action: a, Scope: p.Scope ?? DataScope.All)))
            .GroupBy(x => x.Action).ToDictionary(g => (b.Target, g.Key), g => DataScopeOrder.Maximal(g.Select(x => x.Scope)));
        var visible = unit.Contributed.Union(unit.ContributedBefore).ToHashSet();
        return family.ToDictionary(m => m.Id, m =>
        {
            var access = fields.GetValueOrDefault(m.Id) ?? TargetGrants.None.Fields;
            if (m.Id != unit.Header.Id) return TargetGrants.None with { Fields = access, Visible = visible };
            var all = FromSources(m, b.Target, scopes, access, visible);
            return unit.Source is null && rows.Select(p => p.Scope ?? DataScope.All).Distinct().ToList() is { Count: <= 1 } same
                ? all with { Scope = same.FirstOrDefault(DataScope.All), ActionScopes = [] } : all;
        });
    }

    /// <summary>（動作 → 範圍）寫成共用主檔模組的授權形狀（同 <see cref="MasterGrants.RecalcAsync"/> 重寫的列）。</summary>
    private static TargetGrants FromSources(Module module, long target, IReadOnlyDictionary<(long Group, PermissionAction Action), IReadOnlyList<DataScope>> effective,
        IReadOnlyDictionary<long, FieldAccess> fields, IReadOnlySet<long> visible)
    {
        var mine = effective.Where(x => x.Key.Group == target).ToDictionary(x => x.Key.Action, x => x.Value);
        return new TargetGrants(
            mine.Count == 0 ? null : RowOf(module, target, mine.Keys.ToHashSet()),
            mine.TryGetValue(PermissionAction.Read, out var read) ? DataScopeOrder.Widest(read) ?? read[0] : null,
            mine.SelectMany(x => x.Value.Select(s => new ModuleActionScope { ModuleId = module.Id, GroupId = target, Action = x.Key, Scope = s })).ToList(),
            fields, visible);
    }

    /// <summary>
    /// 一般模組：動作取聯集，資料範圍整個模組共用一個值，可比較時取較寬；套件宣告的多列之間，或和現在的範圍不可比較就寫不出來。沒有要改的回 null。
    /// 讀不到的群組沒有自己的範圍，已有的動作只及於本人（PermissionResolver）；給了讀取，這些動作的範圍也跟著變，一起列出。
    /// </summary>
    private static Proposal? Own(Build b, Unit unit, TargetGrants now)
    {
        var had = AllActions.Where(a => now.Privilege is { } row && Has(row, a)).ToList();
        var added = AllActions.Where(a => Gives(unit, a)).Except(had).ToList();
        var wanted = ScopesOf(unit);
        DataScope? current = had.Contains(PermissionAction.Read) ? now.Scope ?? DataScope.All : null;
        DataScope after;
        if (current is { } mine && DataScopeOrder.AllCovered(wanted, [mine])) after = mine;
        else if (wanted is [var only] && (current is null || DataScopeOrder.Covers(only, current.Value))) after = only;
        else return new Proposal(now, [], NotComparable);
        var before = current ?? DataScope.Own;
        var reads = current is not null || added.Contains(PermissionAction.Read);
        var changes = new List<GroupMapChange>();
        if (added.Count > 0) changes.Add(new GroupMapChange(true, added, [], [reads ? after : DataScope.Own]));
        if (reads && had.Count > 0 && before != after) changes.Add(new GroupMapChange(false, had, [before], [after]));
        return changes.Count == 0 ? null
            : new Proposal(now with { Privilege = RowOf(unit.Header, b.Target, had.Union(added).ToHashSet()), Scope = after }, Timed(b, changes), null);
    }

    /// <summary>
    /// 共用主檔模組：套件給的動作全部記成來源（別的來源之後收回時不會跟著不見），預覽只列有效值的差異。
    /// 有效值把這個積木包當成開啟中來算：關閉中調整時，寫入類動作要等重新開啟才生效（預覽標明）。
    /// </summary>
    private static Proposal Shared(Build b, Unit unit, GrantSource kind, TargetGrants now, List<AppGrant> existing, IReadOnlyDictionary<long, AppStatus> status)
    {
        var before = MasterGrants.Effective(existing, status);
        // 和 MasterGrants.GrantAsync 用同一個合併，只是改在複本上
        var simulated = existing.Select(g => new AppGrant
            { SourceKind = g.SourceKind, AppId = g.AppId, ModuleId = g.ModuleId, GroupId = g.GroupId, Action = g.Action, Scope = g.Scope }).ToList();
        simulated.AddRange(MasterGrants.Merge(simulated, kind, b.App.Id, unit.Header.Id, unit.Declared.Select(p => (b.Target, p.Privileges, p.Scope ?? DataScope.All))));
        var after = MasterGrants.Effective(simulated, status);
        if (unit.Declared.Any(p => AllActions.Any(a => MasterGrants.Has(p.Privileges, a) && !DataScopeOrder.AllCovered([p.Scope ?? DataScope.All], after[(b.Target, a)]))))
            return new Proposal(now, [], NotComparable);
        var changes = after.OrderBy(x => x.Key.Action)
            .Select(x => (x.Key.Action, Had: before.TryGetValue(x.Key, out var h) ? h.ToList() : null, Now: x.Value.ToList()))
            .Where(x => x.Had is null || !x.Had.SequenceEqual(x.Now))
            .GroupBy(x => (Added: x.Had is null, Had: string.Join(",", x.Had ?? []), Now: string.Join(",", x.Now)))
            .Select(g => new GroupMapChange(g.Key.Added, g.Select(x => x.Action).ToList(), g.First().Had ?? [], g.First().Now)).ToList();
        return new Proposal(FromSources(unit.Header, b.Target, after, now.Fields, now.Visible.Union(unit.Contributed).ToHashSet()), Timed(b, changes), null);
    }

    /// <summary>積木包關閉中：只有讀取類的動作現在就生效，其餘標成重新開啟後生效。</summary>
    private static List<GroupMapChange> Timed(Build b, List<GroupMapChange> changes) => b.App.Status == AppStatus.Open ? changes
        : changes.SelectMany(c => c.Actions.GroupBy(a => !MasterGrants.IsReadAction(a)).OrderBy(g => g.Key)
            .Select(g => c with { Actions = g.ToList(), AfterReopen = g.Key })).ToList();

    private static void Accept(Build b, Unit unit, GroupMapWrite write, Proposal proposal, IReadOnlyDictionary<long, TargetGrants> start)
    {
        if (proposal.Changes.Count > 0) b.Modules.Add(new GroupMapModule(unit.Header.Key, unit.Header.NameI18n, proposal.Changes));
        if (unit.Source is not { } kind)
        {
            write.Access = (Of(AllActions.Where(a => Has(proposal.After.Privilege!, a)).ToHashSet()), proposal.After.Scope!.Value);
            return;
        }
        foreach (var (to, rows) in unit.OnDetails.Prepend((write, unit.Declared)))
        {
            to.Sources.AddRange(rows.Select(p => (kind, p.Privileges, p.Scope ?? DataScope.All)));
            var fields = to.Module.Blocks.SelectMany(x => x.Fields).Where(f => unit.Contributed.Contains(f.Id)).OrderBy(f => f.Id).ToList();
            to.VisibleFields.AddRange(fields.Select(f => f.Id));
            b.Fields.AddRange(fields.Where(f => !start[to.Module.Id].Visible.Contains(f.Id))
                .Select(f => new GroupMapField(to.Module.Key, to.Module.NameI18n, f.Id, f.LabelI18n, null, "visible")));
        }
    }

    /// <summary>選項範圍是「列出的群組才能選」：已有限制時加進去是放寬；沒有任何列代表人人可選，加了反而收緊別人，不加。</summary>
    private static void Options(Build b, GroupMapWrite write, ModulePermissionRows rows, List<AppOptionScope> declared, TemplateModule m)
    {
        foreach (var code in declared.Select(o => o.Option).Distinct(StringComparer.Ordinal))
        {
            if (!b.Bindings.Options.TryGetValue(code, out var optionId)
                || write.Module.Blocks.SelectMany(x => x.Fields).FirstOrDefault(f => f.Options.Any(o => o.Id == optionId)) is not { } field)
            {
                var option = TemplateGraph.SplitQualified(code)?.Field;
                b.Skipped.Add(new GroupMapSkipped("option", code, m.Blocks.SelectMany(x => x.Fields).SelectMany(f => f.Options).FirstOrDefault(o => o.Code == option)?.Label));
                continue;
            }
            var label = field.Options.First(o => o.Id == optionId).LabelI18n;
            var scopes = rows.OptionScopes.Where(o => o.OptionId == optionId).ToList();
            if (scopes.Any(o => o.GroupId == b.Target)) continue;
            if (scopes.Count == 0)
            {
                b.NotApplied.Add(new GroupMapNotApplied("option", write.Module.Key, write.Module.NameI18n, label, null, "wouldTighten"));
                continue;
            }
            write.Options.Add(optionId);
            b.Options.Add(new GroupMapOption(write.Module.Key, write.Module.NameI18n, optionId, field.LabelI18n, label));
        }
    }

    /// <summary>對共用主檔的貢獻：模組權限（來源記錄）、貢獻欄位的可見列與例外、基本欄位的收緊。</summary>
    private async Task ContributionsAsync(Build b, GroupMapSource source, ILookup<string, long> others, CancellationToken ct)
    {
        var masters = new List<App>();
        foreach (var r in source.Package.Manifest.Requires.Masters)
            if (await apps.GetByKeyAsync(r.Id, ct) is { } master) masters.Add(master);
        var seeds = await symbols.SeedsAsync(masters, ct);
        foreach (var c in source.Package.Contributions)
        {
            var prefix = $"{c.Master}/{c.Module}";
            var ownNames = c.Fields.Select(f => TemplateGraph.Qualify(prefix, f.Code)).ToHashSet(StringComparer.Ordinal);
            Limit(b, others, c.FieldAccess, name => (ownNames.Contains(name) ? b.Bindings.Fields : seeds.Fields).TryGetValue(name, out var id) ? id : null);
            var declared = c.Permissions.Where(p => p.Group == b.Group).ToList();
            var access = c.FieldAccess.Where(a => a.Group == b.Group).ToList();
            if (declared.Count == 0 && access.Count == 0) continue;
            if (!seeds.Modules.TryGetValue(prefix, out var hit) || await modules.GetByIdAsync(hit.Id, includeChildren: true, ct) is not { } module)
            {
                b.Skipped.Add(new GroupMapSkipped("module", prefix, c.Block.Name));
                continue;
            }
            var write = b.WriteOf(module);
            var unit = b.UnitOf(await HeaderOfAsync(module, ct));
            unit.Source = GrantSource.App;
            if (module.Id == unit.Header.Id) unit.Declared.AddRange(declared);
            else if (declared.Count > 0) unit.OnDetails.Add((write, declared));
            var own = c.Fields.ToDictionary(f => TemplateGraph.Qualify(prefix, f.Code), f => f.Label, StringComparer.Ordinal);
            if (declared.Count > 0) Visible(b, unit, module, own);
            Restrict(b, unit, write, access.Where(a => own.ContainsKey(a.Field)).ToList(), b.Bindings.Fields, onBase: false, own.GetValueOrDefault);
            Restrict(b, unit, write, access.Where(a => !own.ContainsKey(a.Field)).ToList(), seeds.Fields, onBase: true, _ => null);
        }
    }

    private static void Visible(Build b, Unit unit, Module module, IReadOnlyDictionary<string, I18nText> own)
    {
        foreach (var name in own.Keys.Where(n => !b.Excluded.Contains(n) && !b.Bindings.Fields.ContainsKey(n)))
            b.Skipped.Add(new GroupMapSkipped("field", name, own[name]));
        var ids = own.Keys.Where(b.Bindings.Fields.ContainsKey).Select(n => b.Bindings.Fields[n]).ToHashSet();
        unit.Contributed.UnionWith(module.Blocks.SelectMany(x => x.Fields).Where(f => ids.Contains(f.Id) && f.VisibilityRestricted).Select(f => f.Id));
    }

    private static GroupMapNotApplied Refused(Restriction r, string reason) =>
        new("field", r.Write.Module.Key, r.Write.Module.NameI18n, NameOf(r.Write.Module, r.FieldId), CamelEnum.Text(r.Want), reason);

    private static GroupMapField FieldOf(Restriction r, FieldAccess? before, FieldAccess after) =>
        new(r.Write.Module.Key, r.Write.Module.NameI18n, r.FieldId, NameOf(r.Write.Module, r.FieldId), before is { } b ? CamelEnum.Text(b) : null, CamelEnum.Text(after));

    private static I18nText NameOf(Module module, long fieldId) =>
        module.Blocks.SelectMany(x => x.Fields).First(f => f.Id == fieldId).LabelI18n;

    private static I18nText? LabelOf(TemplateModule m, string qualified) =>
        m.Blocks.SelectMany(x => x.Fields).FirstOrDefault(f => f.Code == TemplateGraph.SplitQualified(qualified)?.Field)?.Label;

    private static bool Has(ProgramPrivilege p, PermissionAction a) => a switch
    {
        PermissionAction.Read => p.CanRead,
        PermissionAction.Add => p.CanAdd,
        PermissionAction.Edit => p.CanEdit,
        PermissionAction.Delete => p.CanDelete,
        PermissionAction.PrintExport => p.CanPrint,
        PermissionAction.Pricing => p.CanAmt,
        _ => p.CanApprove
    };

    private static PrivilegesDto Of(IReadOnlySet<PermissionAction> on) => new(
        on.Contains(PermissionAction.Read), on.Contains(PermissionAction.Add), on.Contains(PermissionAction.Edit), on.Contains(PermissionAction.Delete),
        on.Contains(PermissionAction.PrintExport), on.Contains(PermissionAction.Pricing), on.Contains(PermissionAction.Approve));

    private static GroupProgramPrivilege RowOf(Module module, long target, IReadOnlySet<PermissionAction> on) => new()
    {
        GroupId = target, ProgramCode = module.ProgramCode, CanRead = on.Contains(PermissionAction.Read), CanAdd = on.Contains(PermissionAction.Add),
        CanEdit = on.Contains(PermissionAction.Edit), CanDelete = on.Contains(PermissionAction.Delete), CanPrint = on.Contains(PermissionAction.PrintExport),
        CanAmt = on.Contains(PermissionAction.Pricing), CanApprove = on.Contains(PermissionAction.Approve)
    };

    /// <summary>
    /// 管理員確認的是「這個時候、對這個群組的這些人」算出來的結果，所以算的時候讀到的每一項都在裡面：積木包版本（RowVersion）、基準（套件原文、對應、
    /// 排除的欄位）與狀態、選擇、目標群組名稱、成員與他們的其他群組、相關授權、模組與欄位對照，加上算出來的每一項。任何一項變了就要重新預覽。
    /// 只用 id 與值、排序固定，不受語系與讀取順序影響。
    /// </summary>
    private static string TokenOf(GroupMapSource source, string code, long target, I18nText targetName, Build b)
    {
        var text = JsonSerializer.Serialize(new
        {
            source.App.Key, source.App.RowVersion, Status = source.App.Status.ToString(),
            source.Baseline.PackageJson, source.Baseline.GroupMapJson, source.Baseline.ExcludedFieldsJson, code, target,
            name = targetName.Values.Select(v => $"{v.Key}={v.Value}").Order(StringComparer.Ordinal),
            members = source.App.Modules.Select(m => $"{m.Code}={m.ModuleId}").Order(StringComparer.Ordinal),
            bindings = b.Bindings.Fields.Select(f => $"{f.Key}={f.Value}").Concat(b.Bindings.Options.Select(o => $"option:{o.Key}={o.Value}")).Order(StringComparer.Ordinal),
            inputs = b.Inputs.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal),
            modules = b.Modules.Select(m => new { m.ModuleKey, changes = m.Changes.Select(c =>
                $"{c.Added}:{string.Join(",", c.Actions)}:{string.Join(",", c.Before)}:{string.Join(",", c.After)}") }),
            fields = b.Fields.Select(f => $"{f.FieldId}:{f.Before}:{f.After}"),
            options = b.Options.Select(o => o.OptionId),
            notApplied = b.NotApplied.Select(n => $"{n.Kind}:{n.ModuleKey}:{n.Wanted}:{n.Reason}"),
            skipped = b.Skipped.Select(s => $"{s.Kind}:{s.Code}")
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }
}
