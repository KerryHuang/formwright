using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.AppService.GroupMap;
using DynamicModules.Application.Dynamic.AppService.SharedMasters;
using DynamicModules.Application.Dynamic.TemplateService;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.AppService.Upgrade;

/// <summary>
/// 更新時對共用主檔的權限哪些可以給（#570）：新貢獻的動作與範圍、新貢獻欄位的可見、基本欄位的收緊。判斷同開啟
/// （<see cref="GroupMapPlanner.PlanMastersAsync"/>）。預覽當成能套的都套，套用時照實際勾選的再算一次。
/// </summary>
public sealed class UpgradeMasterGrants(GroupMapPlanner groupMaps, MasterSymbols symbols, IAppRepository apps, IModuleRepository modules, IPermissionRepository permissions)
{
    /// <summary>更新之前就有的主檔模組與欄位。同一次更新才新增的，沒有人原本看得到，不比、照套件給。</summary>
    public sealed record Known(IReadOnlySet<long> Modules, IReadOnlySet<long> Fields)
    {
        public static readonly Known None = new(new HashSet<long>(), new HashSet<long>());
    }

    internal sealed record Result(List<UpgradeItemResponse> Items, List<MasterNotApplied> NotApplied, string TokenPart, Known Known);

    internal async Task<Result> PreviewAsync(App app, AppUpgradePreviewer.CompareContext ctx, List<UpgradeItemResponse> items, CancellationToken ct)
    {
        var n = ctx.New;
        if (n.Contributions.Count == 0) return new Result(items, [], "", Known.None);
        var seeds = await SeedsAsync(n, ct);
        var ids = new Dictionary<string, long>(seeds.Fields);
        foreach (var (name, id) in ctx.Bindings.Fields) ids[name] = id;
        var applicable = items.Where(i => i.Applicable).Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        var inputs = new List<MasterGrantInput>();
        var hosts = new Dictionary<string, (AppContribution Decl, long ModuleId)>(StringComparer.Ordinal);
        foreach (var c in n.Contributions)
        {
            var symbol = $"{c.Master}/{c.Module}";
            if (!seeds.Modules.TryGetValue(symbol, out var host) || await modules.GetByIdAsync(host.Id, includeChildren: true, ct) is not { } module) continue;
            var fresh = !ctx.C.ContainsKey($"contribution:{symbol}");
            if (fresh && !applicable.Contains($"contribution:{symbol}")) continue;
            var added = c.Fields.Where(f => !ctx.Bindings.Fields.ContainsKey($"{symbol}.{f.Code}") && (fresh || applicable.Contains($"field:{symbol}.{f.Code}"))).ToList();
            if (fresh) hosts[$"contribution:{symbol}"] = (c, module.Id);
            else foreach (var f in added) hosts[$"field:{symbol}.{f.Code}"] = (c, module.Id);
            inputs.Add(MasterGrantInput.Of(c, MasterGrantInput.Preview(module, symbol, added, ids), fresh,
                added.Select(f => TemplateGraph.Qualify(symbol, f.Code)).ToHashSet(StringComparer.Ordinal), [],
                // 這次才新增的主檔欄位還對不到（公式引用到的是暫代 id）
                name => ids.TryGetValue(name, out var id) && (id < MasterGrantInput.FirstTemporaryId || added.Any(f => $"{symbol}.{f.Code}" == name)) ? id : null,
                a => fresh || applicable.Contains(ItemId(a, ctx.PackageGroups))) with { WholeItems = true });
        }
        var plan = await groupMaps.PlanMastersAsync(app, MasterGrantGroup.Of(n.Groups, code => ctx.PackageGroups.GetValueOrDefault(code), await permissions.ListGroupsAsync(ct)),
            inputs, new HashSet<long>(), ct);

        var blocked = plan.NotApplied.Where(x => x.OnItem is not null).Select(x => x.OnItem!.Value).ToHashSet();
        var blockedIds = n.Contributions.SelectMany(c => c.FieldAccess)
            .Where(a => ids.TryGetValue(a.Field, out var field) && ctx.PackageGroups.GetValueOrDefault(a.Group) is { } group && blocked.Contains((field, group)))
            .Select(a => ItemId(a, ctx.PackageGroups)).ToHashSet(StringComparer.Ordinal);
        return new Result(
            items.Select(i => blockedIds.Contains(i.Id) && i.Applicable
                ? i with { Applicable = false, DefaultSelected = false, Reason = UpgradeClassifier.ReasonRestrictionWouldTighten }
                : hosts.TryGetValue(i.Id, out var host) ? i with { AttachedPermissions = Given(i, host.Decl, host.ModuleId, plan, ids, ctx.PackageGroups) } : i).ToList(),
            plan.NotApplied.Where(x => x.OnItem is null).Select(x => x.Row).ToList(), plan.TokenPart,
            new Known(seeds.Modules.Values.Select(m => m.Id).ToHashSet(), seeds.Fields.Values.ToHashSet()));
    }

    /// <summary>項目附帶的權限只列真的會寫的：整組不給的群組拿掉給的權限，欄位限制換成實際套得上的級別（新欄位的整組不給時也照寫）。選項範圍不在這裡決定，照列。</summary>
    private static List<AttachedPermission> Given(UpgradeItemResponse item, AppContribution c, long moduleId, MasterGrantPlan plan,
        IReadOnlyDictionary<string, long> fields, IReadOnlyDictionary<string, long?> packageGroups)
    {
        var list = item.AttachedPermissions.Where(a => !a.Grants || plan.Gives(moduleId, a.GroupId)).ToList();
        if (!item.Id.StartsWith("contribution:", StringComparison.Ordinal)) return list;
        static string Effect(FieldAccess access) => access == FieldAccess.Hidden ? "hidden" : "readOnly";
        // 幾個套件群組對應到同一個客戶群組時，同一個欄位只列一項、取最嚴（同比對項目）；逐筆宣告換會改到另一個欄位的那一項（#598）
        foreach (var x in c.FieldAccess.Select(a => (a.Access, Field: fields.TryGetValue(a.Field, out var id) ? id : (long?)null, Group: packageGroups.GetValueOrDefault(a.Group)))
                     .Where(a => a.Field is not null && a.Group is not null).GroupBy(a => (Field: a.Field!.Value, Group: a.Group!.Value)))
        {
            var (declared, group) = (MasterFieldRestrictions.Strictest(x.Select(a => a.Access)), x.Key.Group);
            var level = plan.Access(x.Key.Field, group, declared);
            if (level == declared || list.FindIndex(p => p.GroupId == group && p.Effect == Effect(declared)) is not (>= 0 and var at)) continue;
            if (level is { } lowered) list[at] = list[at] with { Effect = Effect(lowered) };
            else list.RemoveAt(at);
        }
        return list;
    }

    /// <summary>套用時、寫任何主檔授權之前算；貢獻欄位要已經建好並標成限定可見。</summary>
    /// <param name="items">預覽的項目：判定套不上的收緊不能勾，但規劃要知道有它，否則會給出預覽說不給的（使用者自己不勾的不算）。</param>
    internal async Task<MasterGrantPlan> PlanAsync(App app, AppUpgradePreviewer.CompareContext ctx, Known known, IReadOnlyList<UpgradeItemResponse> items, IReadOnlySet<string> chosen,
        List<(AppContribution Decl, ContributionInput Input, bool Fresh)> contributed, InstantiationSeeds masterSeeds, IReadOnlyDictionary<string, long> ownFields,
        IReadOnlyDictionary<string, long> groupIds, CancellationToken ct)
    {
        var inputs = new List<MasterGrantInput>();
        var refused = items.Where(i => i.Reason == UpgradeClassifier.ReasonRestrictionWouldTighten).Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var c in ctx.New.Contributions)
        {
            var symbol = $"{c.Master}/{c.Module}";
            if (!masterSeeds.Modules.TryGetValue(symbol, out var host) || !known.Modules.Contains(host.Id)) continue;
            var hit = contributed.FirstOrDefault(x => x.Input.Prefix == symbol);
            bool Picked(AppFieldAccess a) => (hit.Fresh || chosen.Contains(ItemId(a, ctx.PackageGroups)))
                && masterSeeds.Fields.TryGetValue(a.Field, out var id) && known.Fields.Contains(id);
            bool Refused(AppFieldAccess a) => refused.Contains(ItemId(a, ctx.PackageGroups));
            if (hit.Decl is null && !c.FieldAccess.Any(a => Picked(a) || Refused(a))) continue;
            inputs.Add(MasterGrantInput.Of(c, (await modules.GetByIdAsync(host.Id, includeChildren: true, ct))!, hit.Fresh,
                (hit.Input?.Fields ?? []).Select(f => TemplateGraph.Qualify(symbol, f.Code)).ToHashSet(StringComparer.Ordinal), hit.Input?.ReattachFields.Values ?? [],
                name => ownFields.TryGetValue(name, out var own) ? own : masterSeeds.Fields.TryGetValue(name, out var id) ? id : null, Picked, Refused));
        }
        return await groupMaps.PlanMastersAsync(app, MasterGrantGroup.Of(ctx.New.Groups, code => groupIds.TryGetValue(code, out var id) ? id : null,
            await permissions.ListGroupsAsync(ct)), inputs, new HashSet<long>(), ct);
    }

    /// <summary>既有貢獻的一項欄位限制在預覽清單裡的識別；群組用比對時的 id。</summary>
    internal static string ItemId(AppFieldAccess a, IReadOnlyDictionary<string, long?> packageGroups) => $"fieldAccess:{a.Field}:{packageGroups.GetValueOrDefault(a.Group)}";

    private async Task<InstantiationSeeds> SeedsAsync(AppPackageData n, CancellationToken ct)
    {
        var masters = new List<App>();
        foreach (var r in n.Manifest.Requires.Masters)
            if (await apps.GetByKeyAsync(r.Id, ct) is { Kind: AppKind.Master } master) masters.Add(master);
        return await symbols.SeedsAsync(masters, ct);
    }
}
