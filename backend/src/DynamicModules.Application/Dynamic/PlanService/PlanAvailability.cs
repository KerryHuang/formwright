using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Application.Dynamic.TemplateService;
using DynamicModules.Application.Dynamic.TraceService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.PlanService;

/// <summary>計入的數量所依賴的一個履約欄位，與已開啟的應用程式對它宣告的每一條加總來源。</summary>
public sealed record PlanTraceNeed(PlanSource Source, Field Field, IReadOnlyList<PlanTraceDeclared> Declared);

/// <summary>Owner 是要指名的整合（或包內來源所屬的應用程式）；Module／Header 是來源模組與它的表頭，解析不到是 null。</summary>
public sealed record PlanTraceDeclared(App App, string Integration, object Name, object Owner, Module? Module, Module? Header, long? TraceFieldId, long? SumFieldId);

/// <summary>可用性（s4p 設計 §8.2 第 3 點）：夥伴應用程式 → 模組 → 整合 → 履約來源，第一個不成立的就擋並指名。</summary>
public class PlanAvailability(
    IAppRepository apps, IModuleRepository modules, IProgramRepository programs, IntegrationReconciler reconciler, AppCatalog catalog,
    PlanDependencies dependencies, ITraceTotalRepository traces, TraceTotalActivity activity, TraceTotalCalculator calculator)
{
    private readonly Dictionary<long, bool> _usable = [];

    /// <summary>模組可用：啟用中，而且（不是明細時）它的程式也啟用中。停用的模組連系統管理員都讀不到，所以要在這裡指名，不當成權限問題。</summary>
    public async Task<bool> UsableAsync(Module m, CancellationToken ct)
    {
        if (_usable.TryGetValue(m.Id, out var hit)) return hit;
        return _usable[m.Id] = m.IsWritable() && (ModuleRelations.IsDetail(m) || (await programs.GetAsync(m.ProgramCode, ct)) is { Active: true });
    }

    /// <summary>這次會計入的計畫：夥伴沒開的非必要需求與供給拿掉；必要的留著，由 <see cref="CheckAsync"/> 擋下。</summary>
    public async Task<ResolvedPlan> CountedAsync(ResolvedPlan plan, CancellationToken ct)
    {
        var appList = await apps.ListAsync(ct);
        List<PlanSource> Counted(IReadOnlyList<PlanSource> sources) => sources.Where(s => s.Decl.Required == true || PartnerOpen(plan, s, appList)).ToList();
        return plan with { Supply = Counted(plan.Supply), Demand = Counted(plan.Demand) };
    }

    private static bool PartnerOpen(ResolvedPlan plan, PlanSource s, IReadOnlyList<App> appList) => ClosedPartner(plan, s, appList) is null;

    /// <summary>
    /// 這個來源的夥伴（餘額所屬的、整合宣告的）裡第一個沒開的應用程式代號。整合宣告讀不出來（#578）時不算夥伴沒開：
    /// 不能當成可以略過的來源少算，留到 <see cref="CheckAsync"/> 的整合那一步擋下。
    /// </summary>
    private static string? ClosedPartner(ResolvedPlan plan, PlanSource s, IReadOnlyList<App> appList)
    {
        var partners = new List<string>();
        if (s.Partner is not null) partners.Add(s.Partner);
        if (s.Decl.Integration is { } code && IntegrationRegistry.Declaration(plan.App, code) is { } decl) partners.AddRange(decl.With.Select(w => w.Id));
        return partners.Distinct().FirstOrDefault(id => appList.FirstOrDefault(a => a.Key == id) is not { Status: AppStatus.Open });
    }

    public async Task<ServiceResult?> CheckAsync(ResolvedPlan plan, IReadOnlyList<PlanTraceNeed> needs, CancellationToken ct)
    {
        var appList = await apps.ListAsync(ct);
        // 1. 夥伴應用程式
        foreach (var s in plan.Sources)
            if (ClosedPartner(plan, s, appList) is { } closed)
                return PlanMessages.Unavailable(appList.FirstOrDefault(a => a.Key == closed)?.NameI18n
                    ?? catalog.BuiltIns.FirstOrDefault(p => p.Manifest.Id == closed)?.Manifest.Name ?? (object)closed);
        // 2. 模組（履約來源的表頭與明細也要逐一看：整合只看夥伴的模組，不看擁有者自己的）
        var used = new List<Module?> { plan.Subject, plan.Log.Header, plan.Log.Lines };
        foreach (var s in plan.Sources)
        {
            if (s.Module is null) return PlanMessages.Unavailable(appList.FirstOrDefault(a => a.Key == s.Partner)?.NameI18n ?? plan.App.NameI18n);
            used.AddRange([s.Header, s.Module]);
            foreach (var read in await dependencies.OfSourceAsync(s, ct)) used.AddRange([read.Header, read.Module]);
        }
        foreach (var read in await dependencies.OfPlanAsync(plan, ct)) used.AddRange([read.Header, read.Module]);
        foreach (var o in plan.Outputs) used.AddRange([o.Target, o.Lines]);
        used.AddRange(needs.SelectMany(n => n.Declared).SelectMany(d => new[] { d.Header, d.Module }));
        foreach (var m in used.OfType<Module>().DistinctBy(m => m.Id))
            if (!await UsableAsync(m, ct)) return PlanMessages.Unavailable(m.NameI18n);
        // 3. 整合：來源的，再來是帶值項目與夥伴產出的
        if (plan.Unreadable.Count > 0) return PlanMessages.Unavailable(plan.Unreadable[0].NameI18n);
        // 夥伴開著、卻沒有這個計畫要的產出：不能當成夥伴沒開而少做（D-117）
        if (plan.Outdated.Count > 0) return PlanMessages.PartnerOutdated(plan.Outdated[0].NameI18n);
        var rows = await apps.ListIntegrationsAsync(ct);
        foreach (var use in plan.Sources.Where(s => s.Decl.Integration is not null).Select(s => new PlanIntegrationUse(plan.App, s.Decl.Integration!)).Concat(plan.Uses).Distinct())
            if (rows.FirstOrDefault(r => r.AppId == use.Owner.Id && r.Code == use.Code) is not { } row || !await reconciler.IsRunningAsync(row, appList, ct))
                return PlanMessages.Unavailable(IntegrationRegistry.Declaration(use.Owner, use.Code)?.Name ?? use.Owner.NameI18n);
        // 4. 履約來源：宣告的每一條都要真的接上而且在運作
        var all = await traces.ListSourcesAsync(ct);
        // 整合讀不出來的來源在履約那邊仍算運作中（鎖住人工改），這裡要當成接不上
        var unreadable = rows.Where(r => appList.FirstOrDefault(a => a.Id == r.AppId) is not { } o || IntegrationRegistry.Damage(o, r) is not null)
            .Select(r => (r.AppId, r.Code)).ToHashSet();
        foreach (var row in rows.Where(r => r.Installed && needs.SelectMany(n => n.Declared).Any(d => d.App.Id == r.AppId && d.Integration == r.Code)))
            if (appList.FirstOrDefault(a => a.Id == row.AppId) is { } holder && IntegrationRegistry.Items(row) is { } listed
                && await IntegrationIdentity.FieldsMisplacedAsync(holder, listed, modules, ct)) unreadable.Add((row.AppId, row.Code));
        var active = (await activity.ActiveSourcesAsync(all, ct)).Where(x => !unreadable.Contains((x.AppId, x.IntegrationCode))).Select(x => x.Id).ToHashSet();
        foreach (var need in needs)
            foreach (var d in need.Declared)
            {
                var built = all.FirstOrDefault(r => r.TargetFieldId == need.Field.Id && r.AppId == d.App.Id && r.IntegrationCode == d.Integration
                    && r.SourceModuleId == d.Module?.Id && r.TraceFieldId == d.TraceFieldId && r.SumFieldId == d.SumFieldId);
                if (built is null || !active.Contains(built.Id) || (await calculator.ResolveAsync(built, ct)).Broken is not null) return PlanMessages.Unavailable(d.Name);
            }
        return null;
    }

    /// <summary>計入的單據來源所依賴的履約欄位，與已開啟的應用程式對它們宣告的來源（以套件宣告為準，不只看已建立的）。</summary>
    public async Task<List<PlanTraceNeed>> TraceNeedsAsync(ResolvedPlan plan, CancellationToken ct)
    {
        var fields = new List<(PlanSource Source, Field Field)>();
        foreach (var s in plan.Sources.Where(s => s is { IsBalance: false, Module: not null }))
        {
            var trace = TraceTotalSnapshot.TraceFields(s.Module!).Select(f => f.Id).ToHashSet();
            var used = new HashSet<Field> { s.Qty! };
            PlanDependencies.Transitive(s.Module!, s.Qty!, used, []);
            fields.AddRange(used.Where(f => trace.Contains(f.Id)).OrderBy(f => f.Id).Select(f => (s, f)));
        }
        if (fields.Count == 0) return [];
        var wanted = fields.Select(f => f.Field.Id).ToHashSet();
        var declared = new List<(long Target, PlanTraceDeclared Decl)>();
        var appList = await apps.ListAsync(ct);
        var rows = await apps.ListIntegrationsAsync(ct);
        foreach (var app in appList.Where(a => a.Status == AppStatus.Open).OrderBy(a => a.Key, StringComparer.Ordinal))
        {
            // 整合的宣告不可信（#578，不論裝了沒）：不知道它對這些欄位宣告了什麼，補一條接不上的，讓計畫回不可用而不是少算。
            // 只補履約欄位同意接收的整合：沒同意的本來就接不上，不相干的計畫不受影響。只有登記不可信時宣告還在，照下面逐條算，接不上的自然擋下
            var lost = rows.Where(r => r.AppId == app.Id && IntegrationRegistry.Read(app, r).Decl is null).Select(r => r.Code).ToHashSet(StringComparer.Ordinal);
            if (lost.Count > 0)
                declared.AddRange(fields.Select(f => f.Field).DistinctBy(f => f.Id)
                    .Where(f => f.Config.TraceTotal?.Accepts.Any(a => a.App == app.Key && lost.Contains(a.Integration)) == true)
                    .Select(f => (f.Id, new PlanTraceDeclared(app, "", app.NameI18n, app.NameI18n, null, null, null, null))));
            var list = IntegrationRegistry.Readable(app).SelectMany(g => (g.TraceTotals ?? []).Select(t => (Code: g.Code, Name: (object?)g.Name, Total: t))).ToList();
            list.AddRange((await PackageTotalsAsync(app, ct)).Select(t => (IntegrationReconciler.PackageSourceCode, (object?)null, t)));
            if (list.Count == 0) continue;
            var names = new Dictionary<long, AppBindings>();
            // 整合自己新增的欄位（例如來源明細）不在應用程式的對照裡，記在整合的項目清單
            var added = rows.Where(r => r.AppId == app.Id).SelectMany(r => (IntegrationRegistry.Items(r)?.Fields ?? []).Select(f => (r.Code, Name: $"{f.Module}.{f.Code}", f.FieldId)))
                .ToDictionary(x => (x.Code, x.Name), x => x.FieldId);
            async Task<long?> FieldAsync(string integration, string? symbol)
            {
                if (symbol is null) return null;
                if (added.TryGetValue((integration, symbol), out var mine)) return mine;
                var own = names.TryGetValue(app.Id, out var hit) ? hit : names[app.Id] = await apps.GetBindingsAsync(app.Id, ct);
                if (own.Fields.TryGetValue(symbol, out var id)) return id;
                var slash = symbol.IndexOf('/');
                if (slash < 0 || appList.FirstOrDefault(a => a.Key == symbol[..slash]) is not { } other) return null;
                var theirs = names.TryGetValue(other.Id, out var t) ? t : names[other.Id] = await apps.GetBindingsAsync(other.Id, ct);
                return theirs.Fields.TryGetValue(symbol[(slash + 1)..], out var oid) ? oid : null;
            }
            foreach (var (code, name, total) in list)
            {
                if (await FieldAsync(code, total.Target) is not { } target || !wanted.Contains(target)) continue;
                var module = app.Modules.FirstOrDefault(m => m.Code == total.Module) is { } member ? await modules.GetByIdAsync(member.ModuleId, includeChildren: true, ct) : null;
                var header = module is not null && ModuleRelations.ParentKeyOf(module) is { } key ? await modules.GetByKeyAsync(key, includeChildren: true, ct) : null;
                var label = name ?? module?.NameI18n ?? (object)app.NameI18n;
                declared.Add((target, new PlanTraceDeclared(app, code, label, name ?? app.NameI18n, module, header,
                    await FieldAsync(code, Qualified(total.Module, total.Trace)), await FieldAsync(code, Qualified(total.Module, total.Sum)))));
            }
        }
        return fields.Select(f => new PlanTraceNeed(f.Source, f.Field, declared.Where(d => d.Target == f.Field.Id).Select(d => d.Decl).ToList())).ToList();
    }

    private static string Qualified(string module, string field) => field.Contains('.') ? field : $"{module}.{field}";

    /// <summary>包內來源沒有另存宣告，從開啟（或最近一次升版）時的套件原文取。</summary>
    private async Task<List<AppTraceTotal>> PackageTotalsAsync(App app, CancellationToken ct) =>
        await apps.GetBaselineAsync(app.Id, ct) is { } baseline ? AppJson.Parse(System.Text.Encoding.UTF8.GetBytes(baseline.PackageJson)).V2?.TraceTotals ?? [] : [];
}
