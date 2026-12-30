using DynamicModules.Application.Dynamic.PermissionService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.AppService.SharedMasters;

/// <summary>
/// 主檔模組的權限是「來源記錄 → 重算有效值」（設計 §6）：動作取聯集，資料範圍依每一種動作分別取各來源的聯集
/// （留下極大元素：可比較的取最寬，不可比較的如同群組與本部門兩個都留，逐動作範圍各寫一列，hr1b 審查 r1 必修 4）。
/// 關閉中的應用程式只計入讀取類動作（讀取、列印匯出、價格）；手動來源永遠計入。只看來源記錄，所以結果與開啟順序無關。
/// </summary>
public sealed class MasterGrants(
    ISharedMasterRepository shared, IPermissionRepository permissions, IModuleRepository modules, IAppRepository apps)
{
    private static readonly PermissionAction[] AllActions = Enum.GetValues<PermissionAction>();

    public static bool IsReadAction(PermissionAction a) => a is PermissionAction.Read or PermissionAction.PrintExport or PermissionAction.Pricing;

    /// <summary>這筆來源記錄目前是否計入有效值。</summary>
    public static bool Counts(AppGrant g, IReadOnlyDictionary<long, AppStatus> appStatus) =>
        g.SourceKind == GrantSource.Manual || IsReadAction(g.Action)
        || g.AppId is { } id && appStatus.TryGetValue(id, out var s) && s == AppStatus.Open;

    /// <summary>
    /// 貢獻欄位「可看見」的群組（開啟、升級預覽、升級套用共用這一條，審查 M2）：貢獻的權限列裡對應得到客戶群組的全部算，不另看讀取權；
    /// 沒有對應的群組不給（fail closed）。
    /// </summary>
    public static List<long> ContributionVisibleTo(IEnumerable<TemplateService.Data.TemplatePermission> permissions, Func<string, long?> groupOf) =>
        permissions.Select(p => groupOf(p.Group)).OfType<long>().Distinct().ToList();

    /// <summary>有效值：（群組, 動作）→ 各來源範圍的極大元素（聯集，與來源順序無關）。</summary>
    public static Dictionary<(long Group, PermissionAction Action), IReadOnlyList<DataScope>> Effective(
        IEnumerable<AppGrant> grants, IReadOnlyDictionary<long, AppStatus> appStatus) =>
        grants.Where(g => Counts(g, appStatus)).GroupBy(g => (g.GroupId, g.Action))
            .ToDictionary(x => x.Key, x => DataScopeOrder.Maximal(x.Select(g => g.Scope)));

    /// <summary>
    /// 把一個來源授予的權限記成來源記錄（每個群組、每個動作一列，已有的同鍵列就放寬範圍），合併方式見 <see cref="Merge"/>。
    /// 呼叫端負責提交與重算。
    /// </summary>
    public async Task GrantAsync(GrantSource kind, long? appId, long moduleId,
        IEnumerable<(long GroupId, PrivilegesDto Privileges, DataScope Scope)> grants, CancellationToken ct)
    {
        var given = grants.ToList();
        if (given.Count == 0) return;
        foreach (var row in Merge(await shared.ListGrantsAsync(moduleId, ct), kind, appId, moduleId, given)) shared.AddGrant(row);
    }

    /// <summary>
    /// 同一來源、群組、動作只有一列：從原有的那列開始，照宣告順序逐一取較寬的，不可比較的保留原來的（#593）。
    /// 原有的列直接改範圍，要新增的列回傳。調整群組對應的預覽也用這一份（傳複本），結果才會和寫入一樣；
    /// 不能先把這次的宣告自己合併再和原有的比：宣告裡互相不可比較時，會少掉原有的列其實能放寬到的範圍。
    /// </summary>
    public static List<AppGrant> Merge(IReadOnlyList<AppGrant> existing, GrantSource kind, long? appId, long moduleId,
        IEnumerable<(long GroupId, PrivilegesDto Privileges, DataScope Scope)> grants)
    {
        var added = new List<AppGrant>();
        foreach (var (groupId, privileges, scope) in grants)
            foreach (var action in AllActions.Where(a => Has(privileges, a)))
                if (existing.Concat(added).FirstOrDefault(g => g.SourceKind == kind && g.AppId == appId && g.GroupId == groupId && g.Action == action) is { } row)
                    row.Scope = DataScopeOrder.Wider(row.Scope, scope);
                else
                    added.Add(new AppGrant { SourceKind = kind, AppId = appId, ModuleId = moduleId, GroupId = groupId, Action = action, Scope = scope });
        return added;
    }

    public static bool Has(PrivilegesDto p, PermissionAction a) => a switch
    {
        PermissionAction.Read => p.Read,
        PermissionAction.Add => p.Add,
        PermissionAction.Edit => p.Edit,
        PermissionAction.Delete => p.Delete,
        PermissionAction.PrintExport => p.PrintExport,
        PermissionAction.Pricing => p.Pricing,
        _ => p.Approve
    };

    public async Task<IReadOnlyDictionary<long, AppStatus>> AppStatusAsync(CancellationToken ct) =>
        (await apps.ListAsync(ct)).ToDictionary(a => a.Id, a => a.Status);

    /// <summary>
    /// 依來源記錄重寫主檔模組的群組權限列、資料範圍列（讀取動作的範圍）與逐動作範圍列。
    /// 個人權限、欄位例外與選項範圍原樣保留。呼叫端負責提交。
    /// </summary>
    public async Task RecalcAsync(long moduleId, IReadOnlyDictionary<long, AppStatus>? appStatus, CancellationToken ct)
    {
        var module = await modules.GetByIdAsync(moduleId, includeChildren: false, ct);
        if (module is null) return;
        appStatus ??= await AppStatusAsync(ct);
        var (privileges, scopes, actionScopes) = Rows(module, await shared.ListGrantsAsync(moduleId, ct), appStatus);
        var rows = await permissions.LoadModuleRowsAsync(module, ct);
        await permissions.ReplaceModuleRowsAsync(module, rows with { GroupPrivileges = privileges, Scopes = scopes }, ct);
        await shared.ReplaceActionScopesAsync(moduleId, actionScopes, ct);
    }

    /// <summary>重算每個主檔的每個模組；在主檔狀態或任何應用程式狀態改變之後呼叫，並提交。</summary>
    public async Task RecalcAllAsync(CancellationToken ct)
    {
        var all = await apps.ListAsync(ct);
        var status = all.ToDictionary(a => a.Id, a => a.Status);
        foreach (var member in all.Where(a => a.Kind == AppKind.Master).SelectMany(a => a.Modules))
            await RecalcAsync(member.ModuleId, status, ct);
    }

    /// <summary>模組是不是共用主檔的成員（權限走來源記錄重算、逐動作範圍）。</summary>
    public async Task<bool> IsMasterModuleAsync(long moduleId, CancellationToken ct) =>
        (await apps.ListAsync(ct)).Any(a => a.Kind == AppKind.Master && a.Modules.Any(m => m.ModuleId == moduleId));

    /// <summary>
    /// 管理員在權限頁儲存主檔模組（設計 §6「管理員手動修改」）：送來的是有效值，和**存檔當下重算出的有效值**比對，只把差異寫回來源。
    /// 多出的動作、放寬的範圍記成手動來源；拿掉的動作從目前有計入的來源移除（含應用程式授予的），之後重算不會長回來；
    /// 收窄的範圍把有計入的來源壓到送來的範圍。關閉中的應用程式授予的寫入不計入有效值，所以不在差異裡、不會被刪。
    /// 群組沒給某個動作的範圍時沿用目前的有效範圍，新授予的動作用群組的 scope（再沒有就 all）。呼叫端負責提交與重算。
    /// </summary>
    public async Task SaveAsync(Module module, IReadOnlyList<GroupPermissionDto> groups, CancellationToken ct)
    {
        var grants = await shared.ListGrantsAsync(module.Id, ct);
        var status = await AppStatusAsync(ct);
        var current = Effective(grants, status);
        // 同一個動作可以送多個範圍（不可比較的聯集，例如同群組＋本部門）；原封不動送回就和目前的有效值相同，不改任何來源
        var wanted = new Dictionary<(long Group, PermissionAction Action), IReadOnlyList<DataScope>>();
        foreach (var g in groups)
            foreach (var action in AllActions.Where(a => Has(g.Privileges, a)))
            {
                var sent = g.ActionScopes?.Where(s => s.Action == action).Select(s => s.Scope).ToList();
                wanted[(g.GroupId, action)] = sent is { Count: > 0 } ? DataScopeOrder.Maximal(sent)
                    : current.TryGetValue((g.GroupId, action), out var now) ? now : [g.Scope ?? DataScope.All];
            }

        foreach (var (key, have) in current)
        {
            var counted = grants.Where(x => x.GroupId == key.Group && x.Action == key.Action && Counts(x, status)).ToList();
            if (!wanted.TryGetValue(key, out var want))
                foreach (var x in counted) { shared.RemoveGrant(x); grants.Remove(x); }
            else if (!DataScopeOrder.AllCovered(have, want))
                // 收窄：沒被送來的範圍涵蓋的來源，壓到它涵蓋得到的送來範圍（取最寬的）；一個都涵蓋不到就移除（下一步再補手動來源）
                foreach (var x in counted.Where(x => !want.Any(w => DataScopeOrder.Covers(w, x.Scope))).ToList())
                    if (want.Where(w => DataScopeOrder.Covers(x.Scope, w)).ToList() is { Count: > 0 } inside
                        && DataScopeOrder.Widest(inside, inside[0]) is var narrowed
                        // 手動來源每個範圍一列：壓到的範圍已經有手動列時，這一列直接移除，不留重複
                        && !(x.SourceKind == GrantSource.Manual && grants.Any(o => o != x && SameManual(o, key) && o.Scope == narrowed)))
                        x.Scope = narrowed;
                    else { shared.RemoveGrant(x); grants.Remove(x); }
        }
        foreach (var (key, want) in wanted)
        {
            var have = Effective(grants.Where(x => x.GroupId == key.Group && x.Action == key.Action), status)
                .GetValueOrDefault(key) ?? [];
            // 手動來源每個範圍一列（hr1b 審查 r2 必修 2）：送來的範圍沒被涵蓋的各補一列，既有的手動列不改，送來要保留的範圍不會被覆寫
            foreach (var w in want.Where(w => !have.Any(h => DataScopeOrder.Covers(h, w))))
            {
                var manual = new AppGrant { SourceKind = GrantSource.Manual, ModuleId = module.Id, GroupId = key.Group, Action = key.Action, Scope = w };
                shared.AddGrant(manual);
                grants.Add(manual);
            }
        }
    }

    private static bool SameManual(AppGrant g, (long Group, PermissionAction Action) key) =>
        g.SourceKind == GrantSource.Manual && g.GroupId == key.Group && g.Action == key.Action;

    /// <summary>限定可見欄位的可見群組與來源（GET 權限頁用）。</summary>
    public async Task<List<FieldVisibilityDto>> VisibilityAsync(Module module, CancellationToken ct)
    {
        var restricted = module.Blocks.SelectMany(b => b.Fields).Where(f => f.VisibilityRestricted).Select(f => f.Id).Order().ToList();
        if (restricted.Count == 0) return [];
        var keyOf = (await apps.ListAsync(ct)).ToDictionary(a => a.Id, a => a.Key);
        var rows = await shared.ListFieldGrantsAsync(restricted, ct);
        return restricted.Select(id => new FieldVisibilityDto(id,
            rows.Where(r => r.FieldId == id && r.SourceKind == GrantSource.Manual).Select(r => r.GroupId).Order().ToList(),
            rows.Where(r => r.FieldId == id).OrderBy(r => r.GroupId).ThenBy(r => r.SourceKind)
            .Select(r => new FieldVisibilityGroupDto(r.GroupId, r.SourceKind, r.AppId is { } a ? keyOf.GetValueOrDefault(a) : null)).ToList())).ToList();
    }

    /// <summary>以送來的清單取代這個模組全部的手動可見授予；貢獻者給的可見列不動（要收回請用 Hidden）。呼叫端負責驗證與提交。</summary>
    public async Task SaveFieldGrantsAsync(Module module, IReadOnlyList<FieldGrantDto> body, CancellationToken ct)
    {
        var restricted = module.Blocks.SelectMany(b => b.Fields).Where(f => f.VisibilityRestricted).Select(f => f.Id).ToList();
        var rows = await shared.ListFieldGrantsAsync(restricted, ct);
        var wanted = body.SelectMany(f => f.GroupIds.Select(g => (f.FieldId, g))).ToHashSet();
        foreach (var r in rows.Where(r => r.SourceKind == GrantSource.Manual && !wanted.Contains((r.FieldId, r.GroupId))))
            shared.RemoveFieldGrant(r);
        foreach (var (fieldId, groupId) in wanted.Where(w => !rows.Any(r => r.SourceKind == GrantSource.Manual && r.FieldId == w.FieldId && r.GroupId == w.g)))
            shared.AddFieldGrant(new FieldGrant { SourceKind = GrantSource.Manual, FieldId = fieldId, GroupId = groupId });
    }

    /// <summary>完整性：模組現在的群組權限列、資料範圍列、逐動作範圍列等於重算結果。</summary>
    public async Task<IReadOnlyList<string>> CheckAsync(long moduleId, CancellationToken ct)
    {
        var module = await modules.GetByIdAsync(moduleId, includeChildren: false, ct);
        if (module is null) return [];
        var (privileges, scopes, actionScopes) = Rows(module, await shared.ListGrantsAsync(moduleId, ct), await AppStatusAsync(ct));
        var rows = await permissions.LoadModuleRowsAsync(module, ct);
        var problems = new List<string>();
        static string P(ProgramPrivilege p) => $"{p.CanRead}{p.CanAdd}{p.CanEdit}{p.CanDelete}{p.CanPrint}{p.CanAmt}{p.CanApprove}";
        var want = privileges.ToDictionary(p => p.GroupId, P);
        var have = rows.GroupPrivileges.ToDictionary(p => p.GroupId, P);
        if (want.Count != have.Count || want.Any(kv => !have.TryGetValue(kv.Key, out var h) || h != kv.Value))
            problems.Add($"模組 {module.Key} 的群組權限列與來源記錄重算的結果不同");
        var wantScopes = scopes.Select(s => (s.GroupId, s.Scope)).ToHashSet();
        if (!wantScopes.SetEquals(rows.Scopes.Select(s => (s.GroupId, s.Scope))))
            problems.Add($"模組 {module.Key} 的資料範圍列與重算結果不同");
        var haveActions = await shared.ListActionScopesAsync(moduleId, ct);
        if (!actionScopes.Select(s => (s.GroupId, s.Action, s.Scope)).ToHashSet().SetEquals(haveActions.Select(s => (s.GroupId, s.Action, s.Scope))))
            problems.Add($"模組 {module.Key} 的逐動作範圍與重算結果不同");
        return problems;
    }

    private static (List<GroupProgramPrivilege>, List<ModuleDataScope>, List<ModuleActionScope>) Rows(
        Module module, IEnumerable<AppGrant> grants, IReadOnlyDictionary<long, AppStatus> appStatus)
    {
        var effective = Effective(grants, appStatus);
        var privileges = new List<GroupProgramPrivilege>();
        var scopes = new List<ModuleDataScope>();
        foreach (var group in effective.Keys.Select(k => k.Group).Distinct().Order())
        {
            bool On(PermissionAction a) => effective.ContainsKey((group, a));
            privileges.Add(new GroupProgramPrivilege
            {
                GroupId = group, ProgramCode = module.ProgramCode, CanRead = On(PermissionAction.Read), CanAdd = On(PermissionAction.Add),
                CanEdit = On(PermissionAction.Edit), CanDelete = On(PermissionAction.Delete), CanPrint = On(PermissionAction.PrintExport),
                CanAmt = On(PermissionAction.Pricing), CanApprove = On(PermissionAction.Approve)
            });
            // 資料範圍列只能存一個值（權限頁與一般模組用）；主檔的實際判斷看逐動作範圍列（可以多列）。不可比較時取列舉值最前的那個
            if (effective.TryGetValue((group, PermissionAction.Read), out var read))
                scopes.Add(new ModuleDataScope { ModuleId = module.Id, GroupId = group, Scope = DataScopeOrder.Widest(read) ?? read[0] });
        }
        var actionScopes = effective.SelectMany(kv => kv.Value.Select(scope => new ModuleActionScope
            { ModuleId = module.Id, GroupId = kv.Key.Group, Action = kv.Key.Action, Scope = scope })).ToList();
        return (privileges, scopes, actionScopes);
    }
}
