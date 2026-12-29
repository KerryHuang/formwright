using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.TemplateService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.PlanService;

/// <summary>一個計畫引用到的東西。Indexed 是執行時靠索引加總的欄位；Protected 是執行紀錄裡會依讀者遮住的欄位（產出單號、供給、合計）與備註，不能當標題。</summary>
public sealed record PlanReference(
    string Key, I18nText Name, IReadOnlySet<long> FieldIds, IReadOnlySet<long> Indexed, IReadOnlySet<long> OptionIds, IReadOnlySet<long> ModuleIds, IReadOnlySet<long> Protected, long? LogModuleId);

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
        foreach (var app in all.Where(a => !string.IsNullOrWhiteSpace(a.PlansJson)))
        {
            async Task<HashSet<long>> Ids(IEnumerable<string> symbols, Func<AppBindings, IReadOnlyDictionary<string, long>> map)
            {
                var ids = new HashSet<long>();
                foreach (var symbol in symbols.Distinct(StringComparer.Ordinal))
                {
                    if (map(await Of(app)).TryGetValue(symbol, out var own)) { ids.Add(own); continue; }
                    var slash = symbol.IndexOf('/');
                    if (slash > 0 && all.FirstOrDefault(a => a.Key == symbol[..slash]) is { } other && map(await Of(other)).TryGetValue(symbol[(slash + 1)..], out var id)) ids.Add(id);
                }
                return ids;
            }
            foreach (var plan in PlanDeclarations.Parse(app.PlansJson))
            {
                var (fields, options) = SymbolsOf(plan);
                var log = plan.RunLog;
                long? Module(string? code) => app.Modules.FirstOrDefault(m => m.Code == code)?.ModuleId;
                var (stateFields, states) = await StatesAsync(app, plan, (await Of(app)).Options, ct);
                result.Add(new PlanReference(PlanDeclarations.KeyOf(app.Key, plan.Code), plan.Name, (await Ids(fields, b => b.Fields)).Concat(stateFields).ToHashSet(),
                    await Ids(plan.Supply.SelectMany(s => new[] { s.Subject, s.Qty }).OfType<string>(), b => b.Fields), (await Ids(options, b => b.Options)).Concat(states).ToHashSet(),
                    new[] { log.Module, log.Lines }.Concat(plan.Supply.Select(s => s.Module)).Concat(plan.Outputs.SelectMany(o => new[] { o.Target, o.Lines })).Select(Module).OfType<long>().ToHashSet(),
                    await Ids([log.Note, log.Header.Outputs, log.Columns.Output, log.Columns.Total, .. log.Columns.Supply.Values], b => b.Fields), Module(log.Module)));
            }
        }
        return result;
    }

    /// <summary>
    /// 單據來源計入的狀態：選項，和它們所在的下拉欄位（來源自己的，或明細的表頭上的）。那個欄位不一定有狀態流程保護，停用了整個計畫就不能執行。
    /// </summary>
    private async Task<(HashSet<long> Fields, HashSet<long> Options)> StatesAsync(App app, AppPlan plan, IReadOnlyDictionary<string, long> bound, CancellationToken ct)
    {
        var (fields, options) = (new HashSet<long>(), new HashSet<long>());
        foreach (var s in plan.Supply.Where(s => s.HeaderStates is { Count: > 0 }))
        {
            if (app.Modules.FirstOrDefault(m => m.Code == s.Module) is not { } member || await modules.GetByIdAsync(member.ModuleId, includeChildren: true, ct) is not { } holder) continue;
            if (ModuleRelations.ParentKeyOf(holder) is { } parent)
            {
                if (await modules.GetByKeyAsync(parent, includeChildren: true, ct) is not { } header) continue;
                holder = header;
            }
            var code = app.Modules.FirstOrDefault(m => m.ModuleId == holder.Id)?.Code;
            var ids = s.HeaderStates!.Where(x => bound.ContainsKey($"{code}.{x}")).Select(x => bound[$"{code}.{x}"]).ToHashSet();
            options.UnionWith(ids);
            fields.UnionWith(holder.Blocks.SelectMany(b => b.Fields).Where(f => f.Options.Any(o => ids.Contains(o.Id))).Select(f => f.Id));
        }
        return (fields, options);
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
            p.Threshold, p.Lot, log.Note, h.Status.Field, h.Reason, h.Trigger.Field, h.Date, h.StartedAt, h.FinishedAt, h.Checked, h.Below, h.Suggested, h.OutputCount, h.Outputs,
            c.Subject, c.Threshold, c.Lot, c.Total, c.Qty, c.Unit, c.UnitQty, c.Result, c.Notes, c.Output,
        };
        fields.AddRange(c.Supply.Values);
        fields.AddRange(p.Supply.SelectMany(s => new[] { s.Subject, s.Qty }));
        foreach (var o in p.Outputs)
        {
            fields.AddRange((o.Set ?? []).Concat(o.LineSet).SelectMany(s => new[] { s.To, s.From.StartsWith('$') ? null : s.From }));
            fields.Add(o.OrderBy);
            if (o.Unit is { } u) fields.AddRange([u.Field, u.Fallback, u.Decimals, u.Active, u.Ratio.Value, u.Ratio.Active, .. u.Ratio.Match.Select(m => m.Field)]);
        }
        var options = log.Results.Values.Select(o => $"{log.Lines}.{o}")
            .Concat(new[] { h.Status.Succeeded, h.Status.Failed, h.Trigger.Manual, h.Trigger.Scheduled }.Select(o => $"{log.Module}.{o}")).ToList();
        foreach (var when in new[] { p.Subject.Where }.Concat(p.Outputs.Select(o => o.When)).Concat((p.Otherwise ?? []).Select(o => o.When)).OfType<System.Text.Json.JsonElement>())
            foreach (var leaf in TemplateGraph.ConditionLeaves(TemplateGraph.QualifyCondition(when, p.Subject.Module)))
            {
                var field = TemplateGraph.LeafField(leaf);
                fields.AddRange([field, TemplateGraph.LeafFieldRef(leaf)]);
                if (field is null || TemplateQualified.ModuleOf(field) is not { } module || !leaf.TryGetProperty("value", out var value)) continue;
                var values = value.ValueKind == System.Text.Json.JsonValueKind.Array ? value.EnumerateArray().ToList() : [value];
                options.AddRange(values.Where(v => v.ValueKind == System.Text.Json.JsonValueKind.String).Select(v => v.GetString()!)
                    .Where(v => v.StartsWith("opt_", StringComparison.Ordinal)).Select(v => $"{module}.{v[4..]}"));
            }
        return (fields.OfType<string>().ToList(), options);
    }
}
