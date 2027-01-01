using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Application.Dynamic.TemplateService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.PlanService;

/// <summary>一個計畫引用到的東西。Indexed 是執行時靠索引加總的欄位；Protected 是執行紀錄裡會依讀者遮住的欄位（產出單號、供給、合計）與備註，不能當標題。</summary>
public sealed record PlanReference(
    string Key, I18nText Name, IReadOnlySet<long> FieldIds, IReadOnlySet<long> Indexed, IReadOnlySet<long> OptionIds, IReadOnlySet<long> ModuleIds, IReadOnlySet<long> Protected, long? LogModuleId)
{
    /// <summary>
    /// 只為了夥伴才引用的欄位（D-121）：夥伴的來源，以及標了整合的帶值與來源記錄（含整合加在計畫自己模組上的）。單獨停用、刪除照樣擋，
    /// 但夥伴整個移除時不算：計畫之後照「沒開這個夥伴」執行，或指名它不可用。同一個欄位另有必要用途的不在裡面。
    /// </summary>
    public IReadOnlySet<long> Partner { get; init; } = new HashSet<long>();
}

/// <summary>
/// 計畫引用的保護（s4p 設計 §12、T-P51）：引用的欄位不能停用、刪除，靠索引加總的不能取消索引，設計器不能改位數。
/// 依宣告的代號對照，不要求計畫解析得出來；應用程式關閉後照樣保護。資料完整性守衛，寫死。
/// </summary>
public class PlanFieldGuard(IAppRepository apps, IModuleRepository modules)
{
    public async Task<List<PlanReference>> ListAsync(CancellationToken ct)
    {
        var result = new List<PlanReference>();
        var all = await apps.ListAsync(ct);
        var bindings = new Dictionary<long, AppBindings>();
        async Task<AppBindings> Of(App a) => bindings.TryGetValue(a.Id, out var hit) ? hit : bindings[a.Id] = await apps.GetBindingsAsync(a.Id, ct);
        var added = (await apps.ListIntegrationsAsync(ct)).SelectMany(r => (IntegrationRegistry.Items(r)?.Fields ?? []).Select(f => (r.AppId, Name: $"{f.Module}.{f.Code}", f.FieldId)))
            .ToLookup(x => (x.AppId, x.Name), x => x.FieldId);
        foreach (var app in all.Where(a => !string.IsNullOrWhiteSpace(a.PlansJson) || IntegrationRegistry.Readable(a).Count > 0))
        {
            async Task<HashSet<long>> Ids(IEnumerable<string> symbols, Func<AppBindings, IReadOnlyDictionary<string, long>> map)
            {
                var ids = new HashSet<long>();
                foreach (var symbol in symbols.Distinct(StringComparer.Ordinal))
                {
                    if (map(await Of(app)).TryGetValue(symbol, out var own)) { ids.Add(own); continue; }
                    ids.UnionWith(added[(app.Id, symbol)]);   // 整合加的欄位不在應用程式的對照裡
                    var slash = symbol.IndexOf('/');
                    if (slash > 0 && all.FirstOrDefault(a => a.Key == symbol[..slash]) is { } other && map(await Of(other)).TryGetValue(symbol[(slash + 1)..], out var id)) ids.Add(id);
                }
                return ids;
            }
            async Task<HashSet<long>> FieldsAsync(AppPlan plan)
            {
                var from = plan.Supply.Concat(plan.Demand ?? []).ToList();
                var ids = await Ids(SymbolsOf(plan).Fields, b => b.Fields);
                ids.UnionWith((await StatesAsync(app, from, all, async a => (await Of(a)).Options, ct)).Fields);
                ids.UnionWith(await Ids(await RowSymbolsAsync(app, from, all, ct), b => b.Fields));
                return ids;
            }
            foreach (var plan in PlanDeclarations.Parse(app.PlansJson))
            {
                var (_, options) = SymbolsOf(plan);
                var log = plan.RunLog;
                long? Module(string? code) => app.Modules.FirstOrDefault(m => m.Code == code)?.ModuleId;
                var sources = plan.Supply.Concat(plan.Demand ?? []).ToList();
                var (_, states) = await StatesAsync(app, sources, all, async a => (await Of(a)).Options, ct);
                var fields = await FieldsAsync(plan);
                result.Add(new PlanReference(PlanDeclarations.KeyOf(app.Key, plan.Code), plan.Name, fields,
                    await Ids(sources.SelectMany(s => new[] { s.Subject, s.Qty }).OfType<string>(), b => b.Fields), (await Ids(options, b => b.Options)).Concat(states).ToHashSet(),
                    new[] { log.Module, log.Lines }.Concat(sources.Select(s => s.Module)).Concat(plan.Outputs.SelectMany(o => new[] { o.Target, o.Lines })).Select(Module).OfType<long>().ToHashSet(),
                    await Ids([log.Note, .. PlanCatalog.MaskedSymbols(log)], b => b.Fields), Module(log.Module)) { Partner = fields.Except(await FieldsAsync(WithoutPartners(plan))).ToHashSet() });
            }
            // 替夥伴的計畫加的產出：保護同自己的產出；跟著目標模組一起移除時不算
            foreach (var g in IntegrationRegistry.Readable(app).Where(g => g.PlanOutputs is { Count: > 0 }))
                foreach (var o in g.PlanOutputs!)
                {
                    var (fields, options, needed) = (new List<string?>(), new List<string>(), new List<string?>());
                    OutputSymbols(o, fields);
                    OutputSymbols(WithoutPartners(o), needed);
                    // 條件裡的欄位在計畫的對象上，寫法已帶模組；只補選項要的模組
                    var subject = (o.LineSet ?? []).Concat(o.Set ?? []).FirstOrDefault(s => s.From.Contains('.') && !s.From.StartsWith('$')) is { } any ? TemplateQualified.ModuleOf(any.From) : null;
                    if (o.When is { } when)
                    {
                        ConditionSymbols(when, subject ?? "", fields, options);
                        ConditionSymbols(when, subject ?? "", needed, []);
                    }
                    long? Module(string? code) => app.Modules.FirstOrDefault(m => m.Code == code)?.ModuleId;
                    var ids = await Ids(fields.OfType<string>(), b => b.Fields);
                    result.Add(new PlanReference($"{app.Key}/{g.Code}.{o.Code}", g.Name, ids, new HashSet<long>(),
                        await Ids(options, b => b.Options), new[] { o.Target, o.Lines }.Select(Module).OfType<long>().ToHashSet(), new HashSet<long>(), Module(o.Target))
                    { Partner = ids.Except(await Ids(needed.OfType<string>(), b => b.Fields)).ToHashSet() });
                }
        }
        return result;
    }

    /// <summary>
    /// 單據來源計入的狀態：選項，和它們所在的下拉欄位（來源自己的，或明細的表頭上的）。那個欄位不一定有狀態流程保護，停用了整個計畫就不能執行。
    /// </summary>
    private async Task<(HashSet<long> Fields, HashSet<long> Options)> StatesAsync(
        App app, IReadOnlyList<AppPlanSource> sources, IReadOnlyList<App> all, Func<App, Task<IReadOnlyDictionary<string, long>>> optionsOf, CancellationToken ct)
    {
        var (fields, options) = (new HashSet<long>(), new HashSet<long>());
        foreach (var s in sources.Where(s => s.HeaderStates is { Count: > 0 }))
        {
            if (await HeaderAsync(app, s, all, ct) is not { } found) continue;
            var (holder, code, bound) = (found.Header, found.Code, await optionsOf(found.Owner));
            var ids = s.HeaderStates!.Where(x => bound.ContainsKey($"{code}.{x}")).Select(x => bound[$"{code}.{x}"]).ToHashSet();
            options.UnionWith(ids);
            fields.UnionWith(holder.Blocks.SelectMany(b => b.Fields).Where(f => f.Options.Any(o => ids.Contains(o.Id))).Select(f => f.Id));
        }
        return (fields, options);
    }

    /// <summary>夥伴都沒開時還剩下的計畫：沒有夥伴的來源、沒有標整合的帶值與來源記錄。</summary>
    private static AppPlan WithoutPartners(AppPlan p) => p with
    {
        Supply = p.Supply.Where(s => !IsPartner(s)).ToList(),
        Demand = p.Demand?.Where(s => !IsPartner(s)).Select(s => s with { Origin = s.Origin?.Where(o => o.Integration is null).ToList() }).ToList(),
        Outputs = p.Outputs.Select(WithoutPartners).ToList(),
    };

    private static AppPlanOutput WithoutPartners(AppPlanOutput o) =>
        o with { Set = o.Set?.Where(s => s.Integration is null).ToList(), LineSet = o.LineSet?.Where(s => s.Integration is null).ToList() };

    private static bool IsPartner(AppPlanSource s) => s.Integration is not null || s.Module?.Contains('/') == true;

    /// <summary>單據來源的表頭（沒有表頭就是自己）、它所屬的應用程式與在那裡的代號；模組不在了回 null。</summary>
    private async Task<(Module Header, App Owner, string? Code)?> HeaderAsync(App app, AppPlanSource s, IReadOnlyList<App> all, CancellationToken ct)
    {
        var slash = s.Module?.IndexOf('/') ?? -1;
        var owner = slash < 0 ? app : all.FirstOrDefault(a => a.Key == s.Module![..slash]);
        var local = slash < 0 ? s.Module : s.Module![(slash + 1)..];
        if (owner?.Modules.FirstOrDefault(m => m.Code == local) is not { } member || await modules.GetByIdAsync(member.ModuleId, includeChildren: true, ct) is not { } holder) return null;
        if (ModuleRelations.ParentKeyOf(holder) is { } parent)
        {
            if (await modules.GetByKeyAsync(parent, includeChildren: true, ct) is not { } header) return null;
            holder = header;
        }
        return (holder, owner, owner.Modules.FirstOrDefault(m => m.ModuleId == holder.Id)?.Code);
    }

    /// <summary>需求日與來源記錄清單的欄位；$parent.&lt;欄位&gt; 換成表頭模組的寫法。</summary>
    private async Task<List<string>> RowSymbolsAsync(App app, IReadOnlyList<AppPlanSource> sources, IReadOnlyList<App> all, CancellationToken ct)
    {
        var result = new List<string>();
        foreach (var s in sources)
            foreach (var symbol in (s.Date ?? []).Concat((s.Origin ?? []).Select(o => o.Field)).Where(x => x != PlanParent.Self))
                if (!symbol.StartsWith(PlanParent.Prefix, StringComparison.Ordinal)) result.Add(symbol);
                else if (await HeaderAsync(app, s, all, ct) is { } h) result.Add($"{(h.Owner.Id == app.Id ? "" : h.Owner.Key + "/")}{h.Code}.{symbol[PlanParent.Prefix.Length..]}");
        return result;
    }

    /// <summary>停用。</summary>
    public async Task<ServiceResult?> RejectDeactivateAsync(Field field, CancellationToken ct) => InUse(field, (await ListAsync(ct)).FirstOrDefault(r => r.FieldIds.Contains(field.Id)));

    /// <summary>改設定：取消索引一律擋；改位數只擋設計器（套件升版由新版宣告自己負責，套完會整批重算）。</summary>
    public async Task<ServiceResult?> RejectConfigAsync(Field field, FieldConfig config, bool designer, CancellationToken ct)
    {
        var unindexed = !(config.IsFilterable || config.IsSortable || field.Type is FieldType.MultiEnum or FieldType.Reference);
        var rescaled = designer && field.Config.Scale != config.Scale;
        if (!unindexed && !rescaled) return null;
        return InUse(field, (await ListAsync(ct)).FirstOrDefault(r => unindexed && r.Indexed.Contains(field.Id) || rescaled && r.FieldIds.Contains(field.Id)));
    }

    /// <summary>停用選項：條件用到的、來源計入的狀態，以及執行紀錄要寫的狀態、觸發方式、處理結果。</summary>
    public async Task<ServiceResult?> RejectOptionAsync(Field field, long optionId, CancellationToken ct) =>
        InUse(field, (await ListAsync(ct)).FirstOrDefault(r => r.OptionIds.Contains(optionId)));

    private static ServiceResult? InUse(Field field, PlanReference? by) =>
        by is null ? null : ServiceResult.Conflict(MessageRef.Of(MessageText.PlanFieldInUse, field.LabelI18n, by.Name), MessageText.PlanFieldInUse);

    private static (List<string> Fields, List<string> Options) SymbolsOf(AppPlan p)
    {
        var log = p.RunLog;
        var (h, c) = (log.Header, log.Columns);
        var fields = new List<string?>
        {
            p.Threshold, p.Lot, log.Note, h.Status.Field, h.Reason, h.Trigger.Field, h.Date, h.StartedAt, h.FinishedAt, h.Checked, h.Below, h.Suggested, h.OutputCount, h.Outputs, h.Recycled,
            c.Level, c.Demand, c.Net, c.Date,
            c.Subject, c.Threshold, c.Lot, c.Total, c.Qty, c.Unit, c.UnitQty, c.Result, c.Notes, c.Output,
        };
        fields.AddRange(c.Supply.Values);
        fields.AddRange((h.Counts ?? []).Values);
        fields.AddRange((c.Copy ?? []).SelectMany(x => new[] { x.To, x.From }));
        fields.AddRange(p.Supply.Concat(p.Demand ?? []).SelectMany(s => new[] { s.Subject, s.Qty }));
        foreach (var o in p.Outputs) OutputSymbols(o, fields);
        var options = log.Results.Values.Select(o => $"{log.Lines}.{o}")
            .Concat(new[] { h.Status.Succeeded, h.Status.Failed, h.Trigger.Manual, h.Trigger.Scheduled }.Select(o => $"{log.Module}.{o}")).ToList();
        foreach (var when in new[] { p.Subject.Where, p.Explode?.When }.Concat(p.Outputs.Select(o => o.When)).Concat((p.Otherwise ?? []).Select(o => o.When)).OfType<System.Text.Json.JsonElement>())
            ConditionSymbols(when, p.Subject.Module, fields, options);
        return (fields.OfType<string>().ToList(), options);
    }

    private static void OutputSymbols(AppPlanOutput o, List<string?> fields)
    {
        fields.AddRange((o.Set ?? []).Concat(o.LineSet ?? []).SelectMany(s => new[] { s.To, s.From.StartsWith('$') ? null : s.From }));
        fields.AddRange([o.OrderBy, o.StructureField]);
        if (o.Unit is { } u) fields.AddRange([u.Field, u.Fallback, u.Decimals, u.Active, u.Ratio.Value, u.Ratio.Active, .. u.Ratio.Match.Select(m => m.Field)]);
    }

    private static void ConditionSymbols(System.Text.Json.JsonElement when, string subject, List<string?> fields, List<string> options)
    {
        foreach (var leaf in TemplateGraph.ConditionLeaves(TemplateGraph.QualifyCondition(when, subject)))
        {
            var field = TemplateGraph.LeafField(leaf);
            fields.AddRange([field, TemplateGraph.LeafFieldRef(leaf)]);
            if (field is null || TemplateQualified.ModuleOf(field) is not { } module || !leaf.TryGetProperty("value", out var value)) continue;
            var values = value.ValueKind == System.Text.Json.JsonValueKind.Array ? value.EnumerateArray().ToList() : [value];
            options.AddRange(values.Where(v => v.ValueKind == System.Text.Json.JsonValueKind.String).Select(v => v.GetString()!)
                .Where(v => v.StartsWith("opt_", StringComparison.Ordinal)).Select(v => $"{module}.{v[4..]}"));
        }
    }
}
