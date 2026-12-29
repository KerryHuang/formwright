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
    /// <summary>共用主檔基本欄位的收緊（來源是這個積木包）。</summary>
    public Dictionary<long, FieldAccess> BaseFields { get; } = [];
}

/// <summary>給人看的預覽，與套用時要寫的東西。</summary>
public sealed record GroupMapPlan(GroupMapPreview Preview, List<GroupMapWrite> Writes);

/// <summary>
/// 調整群組對應的計算（階段 5 設計 §9.3，U-05 只增不減）：拿基準裡積木包群組的定義對照目標群組現在的權限，只列新增與放寬。
/// 欄位例外與選項範圍本質是限制，只有「不會讓任何人失去現有權限」時才寫，其餘列為沒有套用。預覽與套用都用它。
/// </summary>
public sealed class GroupMapPlanner(
    IAppRepository apps, IModuleRepository modules, IPermissionRepository permissions, ISharedMasterRepository shared,
    IApprovalFlowRepository flows, AppPackageSource packages, MasterSymbols symbols, MasterGrants grants, MasterFieldRestrictions restrictions)
{
    private static readonly PermissionAction[] AllActions = Enum.GetValues<PermissionAction>();
    /// <summary>建立新群組的預覽還沒有群組 id；資料庫的 id 從 1 開始。</summary>
    public const long NewGroup = 0;

    /// <summary>沒有基準（範本、更新功能上線前開啟的）或基準讀不回來時 Source 是 null。</summary>
    public async Task<GroupMapSource?> LoadAsync(App app, CancellationToken ct)
    {
        if (await apps.GetBaselineAsync(app.Id, ct) is not { } baseline) return null;
        if ((await packages.ReadAsync(baseline.PackageJson, ct)).Package is not { } package) return null;
        return new GroupMapSource(app, baseline, package, JsonSerializer.Deserialize<Dictionary<string, long?>>(baseline.GroupMapJson) ?? []);
    }

    /// <summary>這個群組沒有對應時，簽核流程裡由備援頂替的來源；流程已刪除的不列。</summary>
    public async Task<List<AppApprovalFlowCodec.Substitution>> SubstitutionsAsync(GroupMapSource source, string code, CancellationToken ct)
    {
        if (source.Map.GetValueOrDefault(code) is not null) return [];
        var mapped = source.Map.Where(kv => kv.Value is not null).Select(kv => kv.Key).ToHashSet();
        var result = new List<AppApprovalFlowCodec.Substitution>();
        foreach (var f in source.Package.ApprovalFlows)
        {
            var mine = AppApprovalFlowCodec.Substitutions(f, mapped, source.Package.Groups, "").Where(s => s.Group == code).ToList();
            if (mine.Count > 0 && await flows.ModuleKeyOfAsync(f.Code, ct) is { } moduleKey)
                result.AddRange(mine.Select(s => s with { ModuleKey = moduleKey }));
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
        var build = new Build(group.Code, target, bindings, excluded, await MemberAccessAsync(target, ct));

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
            var rows = await permissions.LoadModuleRowsAsync(module, ct);
            var write = build.WriteOf(module);
            if (app.Kind == AppKind.Master) await SourcesAsync(build, write, GrantSource.Master, app, declared, ct);
            else Access(build, write, rows, declared);
            await FieldsAsync(build, write, rows, fields, name => LabelOf(m, name), ct);
            Options(build, write, rows, options, m);
        }

        if (package.Contributions.Count > 0) await ContributionsAsync(build, source, ct);

        var current = source.Map.GetValueOrDefault(group.Code);
        var preview = new GroupMapPreview(
            TokenOf(source, group.Code, target, targetName, build), group.Code, group.Name, current,
            current is { } id ? allGroups.FirstOrDefault(g => g.Id == id)?.NameI18n : null, target == NewGroup ? null : target, targetName,
            build.Modules, build.Fields, build.Options, build.NotApplied, build.Skipped, await SubstitutionsAsync(source, group.Code, ct));
        return new GroupMapPlan(preview, build.Writes);
    }

    /// <summary>計算途中的累積；Members 是目標群組的成員（不含系統管理員，他不受限制影響）目前各自所屬的群組。</summary>
    private sealed class Build(string group, long target, AppBindings bindings, IReadOnlySet<string> excluded, IReadOnlyDictionary<string, HashSet<long>> members)
    {
        public string Group => group;
        public long Target => target;
        public AppBindings Bindings => bindings;
        public IReadOnlySet<string> Excluded => excluded;
        public IReadOnlyDictionary<string, HashSet<long>> Members => members;
        public List<GroupMapModule> Modules { get; } = [];
        public List<GroupMapField> Fields { get; } = [];
        public List<GroupMapOption> Options { get; } = [];
        public List<GroupMapNotApplied> NotApplied { get; } = [];
        public List<GroupMapSkipped> Skipped { get; } = [];
        public List<GroupMapWrite> Writes { get; } = [];

        public GroupMapWrite WriteOf(Module module)
        {
            if (Writes.FirstOrDefault(w => w.Module.Id == module.Id) is { } had) return had;
            var write = new GroupMapWrite(module);
            Writes.Add(write);
            return write;
        }
    }

    private async Task<IReadOnlyDictionary<string, HashSet<long>>> MemberAccessAsync(long target, CancellationToken ct)
    {
        if (target == NewGroup) return new Dictionary<string, HashSet<long>>();
        var memberships = await permissions.ListMembershipsAsync(ct);
        var admins = (await permissions.ListUsersAsync(ct)).Where(u => u.IsSystemAdmin).Select(u => u.UserId).ToHashSet(StringComparer.Ordinal);
        return memberships.Where(m => m.GroupId == target && !admins.Contains(m.UserId)).Select(m => m.UserId).Distinct()
            .ToDictionary(u => u, u => memberships.Where(m => m.UserId == u).Select(m => m.GroupId).ToHashSet(), StringComparer.Ordinal);
    }

    /// <summary>一般模組：動作取聯集，資料範圍整個模組共用一個值，可比較時取較寬。</summary>
    private static void Access(Build b, GroupMapWrite write, ModulePermissionRows rows, List<TemplatePermission> declared)
    {
        if (declared.Count == 0) return;
        var row = rows.GroupPrivileges.FirstOrDefault(p => p.GroupId == b.Target);
        var had = AllActions.Where(a => row is not null && Has(row, a)).ToList();
        var wanted = AllActions.Where(a => declared.Any(p => MasterGrants.Has(p.Privileges, a))).ToList();
        var added = wanted.Except(had).ToList();
        var scope = DataScopeOrder.Widest(declared.Select(p => p.Scope ?? DataScope.All), DataScope.All);
        // 範圍只看讀得到的群組（PermissionResolver）：原本不能讀就沒有「現在的範圍」，用套件的
        DataScope? current = had.Contains(PermissionAction.Read)
            ? rows.Scopes.FirstOrDefault(s => s.GroupId == b.Target)?.Scope ?? DataScope.All : null;
        var after = current is { } now ? DataScopeOrder.Wider(now, scope) : scope;
        if (!DataScopeOrder.Covers(after, scope))
            b.NotApplied.Add(new GroupMapNotApplied("scope", write.Module.Key, write.Module.NameI18n, null, CamelEnum.Text(scope), "notComparable"));
        var changes = new List<GroupMapChange>();
        if (added.Count > 0) changes.Add(new GroupMapChange(true, added, [], [after]));
        if (current is { } before && before != after) changes.Add(new GroupMapChange(false, had, [before], [after]));
        if (changes.Count == 0) return;
        b.Modules.Add(new GroupMapModule(write.Module.Key, write.Module.NameI18n, changes));
        write.Access = (Of(had.Union(added).ToHashSet()), after);
    }

    /// <summary>
    /// 共用主檔模組：套件給的動作全部記成來源（別的來源之後收回時不會跟著不見），預覽只列有效值的差異。
    /// 有效值把這個積木包當成開啟中來算：關閉中調整時，寫入類動作要等重新開啟才生效。
    /// </summary>
    private async Task SourcesAsync(Build b, GroupMapWrite write, GrantSource kind, App app, List<TemplatePermission> declared, CancellationToken ct)
    {
        if (declared.Count == 0) return;
        var status = new Dictionary<long, AppStatus>(await grants.AppStatusAsync(ct)) { [app.Id] = AppStatus.Open };
        var existing = (await shared.ListGrantsAsync(write.Module.Id, ct)).Where(g => g.GroupId == b.Target).ToList();
        var before = MasterGrants.Effective(existing, status);
        // 模擬 MasterGrants.GrantAsync：同一來源同一動作只有一列，已有的放寬
        var simulated = existing.Select(g => new AppGrant
            { SourceKind = g.SourceKind, AppId = g.AppId, ModuleId = g.ModuleId, GroupId = g.GroupId, Action = g.Action, Scope = g.Scope }).ToList();
        foreach (var p in declared)
        {
            var scope = p.Scope ?? DataScope.All;
            write.Sources.Add((kind, p.Privileges, scope));
            foreach (var action in AllActions.Where(a => MasterGrants.Has(p.Privileges, a)))
                if (simulated.FirstOrDefault(g => g.SourceKind == kind && g.AppId == app.Id && g.Action == action) is { } own)
                    own.Scope = DataScopeOrder.Wider(own.Scope, scope);
                else
                    simulated.Add(new AppGrant { SourceKind = kind, AppId = app.Id, ModuleId = write.Module.Id, GroupId = b.Target, Action = action, Scope = scope });
            var effective = MasterGrants.Effective(simulated, status);
            if (AllActions.Any(a => MasterGrants.Has(p.Privileges, a) && !DataScopeOrder.AllCovered([scope], effective[(b.Target, a)])))
                b.NotApplied.Add(new GroupMapNotApplied("scope", write.Module.Key, write.Module.NameI18n, null, CamelEnum.Text(scope), "notComparable"));
        }
        var after = MasterGrants.Effective(simulated, status);
        var changes = after.OrderBy(x => x.Key.Action)
            .Select(x => (x.Key.Action, Had: before.TryGetValue(x.Key, out var h) ? h.ToList() : null, Now: x.Value.ToList()))
            .Where(x => x.Had is null || !x.Had.SequenceEqual(x.Now))
            .GroupBy(x => (Added: x.Had is null, Had: string.Join(",", x.Had ?? []), Now: string.Join(",", x.Now)))
            .Select(g => new GroupMapChange(g.Key.Added, g.Select(x => x.Action).ToList(), g.First().Had ?? [], g.First().Now)).ToList();
        if (changes.Count > 0) b.Modules.Add(new GroupMapModule(write.Module.Key, write.Module.NameI18n, changes));
    }

    /// <summary>本套件欄位的例外：已有設定只放寬（隱藏 → 唯讀）；沒有設定時照 <see cref="SafeAccessAsync"/>。</summary>
    private async Task FieldsAsync(Build b, GroupMapWrite write, ModulePermissionRows rows, List<AppFieldAccess> declared, Func<string, I18nText?> label, CancellationToken ct)
    {
        foreach (var g in declared.GroupBy(a => a.Field, StringComparer.Ordinal))
        {
            if (b.Excluded.Contains(g.Key)) continue;
            if (!b.Bindings.Fields.TryGetValue(g.Key, out var fieldId))
            {
                b.Skipped.Add(new GroupMapSkipped("field", g.Key, label(g.Key)));
                continue;
            }
            var want = MasterFieldRestrictions.Strictest(g.Select(a => a.Access));
            var current = rows.FieldPermissions.FirstOrDefault(p => p.FieldId == fieldId && p.GroupId == b.Target)?.Access;
            if (current == want) continue;
            if (current is FieldAccess.Hidden) Set(FieldAccess.ReadOnly);
            else if (current is not null) Refuse(b, write.Module, fieldId, want, "wouldTighten");
            else if (await SafeAccessAsync(b, write.Module, fieldId, want, ct) is { } safe) Set(safe);

            void Set(FieldAccess access)
            {
                write.Fields[fieldId] = access;
                b.Fields.Add(new GroupMapField(write.Module.Key, write.Module.NameI18n, fieldId, NameOf(write.Module, fieldId),
                    current is { } c ? CamelEnum.Text(c) : null, CamelEnum.Text(access)));
            }
        }
    }

    /// <summary>
    /// 目標群組原本沒有設定的欄位，在不讓任何成員失去現有權限的前提下能寫多嚴：欄位例外取使用者所有群組的最嚴，
    /// 所以成員現在（經任何群組或個人授權）讀得到就不能寫隱藏、能新增修改就連唯讀也不能寫。比套件要的寬時列進沒有套用。
    /// </summary>
    private async Task<FieldAccess?> SafeAccessAsync(Build b, Module module, long fieldId, FieldAccess want, CancellationToken ct)
    {
        var access = await AccessRowsAsync(module, ct);
        bool Any(Func<ProgramPrivilege, bool> can) =>
            access.GroupPrivileges.Any(p => p.GroupId == b.Target && can(p))
            || b.Members.Any(m => access.GroupPrivileges.Any(p => m.Value.Contains(p.GroupId) && can(p)) || access.UserPrivileges.Any(p => p.UserId == m.Key && can(p)));
        if (Any(p => p.CanAdd || p.CanEdit))
        {
            Refuse(b, module, fieldId, want, "wouldTighten");
            return null;
        }
        if (want == FieldAccess.ReadOnly) return want;
        // 只看得到、不能改：唯讀不會拿掉任何人的權限，隱藏會
        if (Any(p => AllActions.Any(a => Has(p, a))))
        {
            Refuse(b, module, fieldId, want, "wouldTighten");
            return FieldAccess.ReadOnly;
        }
        // 標題欄位、標題樣板與自動動作用到的欄位不能隱藏（同權限頁與開啟的守衛）
        if (await restrictions.CheckAsync(module, [(fieldId, b.Target, want)], ct) is null) return want;
        Refuse(b, module, fieldId, want, "protected");
        return FieldAccess.ReadOnly;
    }

    /// <summary>動作權限所在的模組：明細沿用最上層表頭。</summary>
    private async Task<ModulePermissionRows> AccessRowsAsync(Module module, CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { module.Key };
        while (ModuleRelations.ParentKeyOf(module) is { } parent && seen.Add(parent) && await modules.GetByKeyAsync(parent, includeChildren: true, ct) is { } header)
            module = header;
        return await permissions.LoadModuleRowsAsync(module, ct);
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
    private async Task ContributionsAsync(Build b, GroupMapSource source, CancellationToken ct)
    {
        var masters = new List<App>();
        foreach (var r in source.Package.Manifest.Requires.Masters)
            if (await apps.GetByKeyAsync(r.Id, ct) is { } master) masters.Add(master);
        var seeds = await symbols.SeedsAsync(masters, ct);
        foreach (var c in source.Package.Contributions)
        {
            var prefix = $"{c.Master}/{c.Module}";
            var declared = c.Permissions.Where(p => p.Group == b.Group).ToList();
            var access = c.FieldAccess.Where(a => a.Group == b.Group).ToList();
            if (declared.Count == 0 && access.Count == 0) continue;
            if (!seeds.Modules.TryGetValue(prefix, out var hit) || await modules.GetByIdAsync(hit.Id, includeChildren: true, ct) is not { } module)
            {
                b.Skipped.Add(new GroupMapSkipped("module", prefix, c.Block.Name));
                continue;
            }
            var rows = await permissions.LoadModuleRowsAsync(module, ct);
            var write = b.WriteOf(module);
            var own = c.Fields.ToDictionary(f => TemplateGraph.Qualify(prefix, f.Code), f => f.Label, StringComparer.Ordinal);
            await SourcesAsync(b, write, GrantSource.App, source.App, declared, ct);
            if (declared.Count > 0) await VisibleAsync(b, write, source.App, own, ct);
            await FieldsAsync(b, write, rows, access.Where(a => own.ContainsKey(a.Field)).ToList(), own.GetValueOrDefault, ct);

            // 主檔基本欄位：取所有來源最嚴（MasterFieldRestrictions），已有設定的不動
            foreach (var g in access.Where(a => !own.ContainsKey(a.Field)).GroupBy(a => a.Field, StringComparer.Ordinal))
            {
                if (!seeds.Fields.TryGetValue(g.Key, out var fieldId))
                {
                    b.Skipped.Add(new GroupMapSkipped("field", g.Key, null));
                    continue;
                }
                var want = MasterFieldRestrictions.Strictest(g.Select(a => a.Access));
                if (rows.FieldPermissions.FirstOrDefault(p => p.FieldId == fieldId && p.GroupId == b.Target) is { } set)
                {
                    if (set.Access == FieldAccess.ReadOnly && want == FieldAccess.Hidden) Refuse(b, module, fieldId, want, "wouldTighten");
                    continue;
                }
                if (await SafeAccessAsync(b, module, fieldId, want, ct) is not { } safe) continue;
                write.BaseFields[fieldId] = safe;
                b.Fields.Add(new GroupMapField(module.Key, module.NameI18n, fieldId, NameOf(module, fieldId), null, CamelEnum.Text(safe)));
            }
        }
    }

    private async Task VisibleAsync(Build b, GroupMapWrite write, App app, IReadOnlyDictionary<string, I18nText> own, CancellationToken ct)
    {
        foreach (var name in own.Keys.Where(n => !b.Excluded.Contains(n) && !b.Bindings.Fields.ContainsKey(n)))
            b.Skipped.Add(new GroupMapSkipped("field", name, own[name]));
        var ids = own.Keys.Where(b.Bindings.Fields.ContainsKey).Select(n => b.Bindings.Fields[n]).ToHashSet();
        var restricted = write.Module.Blocks.SelectMany(x => x.Fields).Where(f => ids.Contains(f.Id) && f.VisibilityRestricted).ToList();
        var rows = (await shared.ListFieldGrantsAsync(restricted.Select(f => f.Id).ToList(), ct)).Where(r => r.GroupId == b.Target).ToList();
        foreach (var f in restricted.Where(f => !rows.Any(r => r.FieldId == f.Id && r.AppId == app.Id)))
        {
            write.VisibleFields.Add(f.Id);
            if (!rows.Any(r => r.FieldId == f.Id))
                b.Fields.Add(new GroupMapField(write.Module.Key, write.Module.NameI18n, f.Id, f.LabelI18n, null, "visible"));
        }
    }

    private static void Refuse(Build b, Module module, long fieldId, FieldAccess want, string reason) =>
        b.NotApplied.Add(new GroupMapNotApplied("field", module.Key, module.NameI18n, NameOf(module, fieldId), CamelEnum.Text(want), reason));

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

    /// <summary>基準（套件原文與對應）、積木包狀態、選擇、算出來的每一項都在裡面；任何一項變了就要重新預覽。只用 id 與值，不受語系影響。</summary>
    private static string TokenOf(GroupMapSource source, string code, long target, I18nText targetName, Build b)
    {
        var text = JsonSerializer.Serialize(new
        {
            source.App.Key, Status = source.App.Status.ToString(), source.Baseline.PackageJson, source.Baseline.GroupMapJson, code, target,
            name = target == NewGroup ? targetName.Values.Select(v => $"{v.Key}={v.Value}").Order(StringComparer.Ordinal) : null,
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
