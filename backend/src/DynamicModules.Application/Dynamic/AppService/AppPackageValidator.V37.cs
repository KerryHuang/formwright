using System.Text.Json;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using static DynamicModules.Application.Dynamic.TemplateService.TemplateGraph;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 37（s4p2，s4p 設計 §11、§12.1）：結構 structures[]（K-02）、lockWhenReferenced 的 transitions（K-03）、模組 copy（K-04）、
// 事件效果 each 物件形 { via, lines }、trace、sync（K-05）、查表 date.orToday 與 value "$id"（C-01 擴充）。36 以下帶了整份拒絕。
public static partial class AppPackageValidator
{
    public const int StructureFormatVersion = 37;

    private static void Format37Structure(AppPackageData p, Dictionary<string, TemplateField> fields, List<string> errors)
    {
        Format37LockTransitions(p, errors);
        Format37EachVia(p, fields, errors);
        Format37Copy(p, errors);
        Format37Structures(p, fields, errors);
    }

    /// <summary>一份套件最多宣告幾個結構（技術限制：每次生效檢查都要載入全部結構的生效表頭）。</summary>
    public const int MaxStructures = 10;

    /// <summary>
    /// 模組 copy（K-04）：只能寫在非明細模組；reset 是本模組（表頭）的欄位代號、不重複。
    /// </summary>
    private static void Format37Copy(AppPackageData p, List<string> errors)
    {
        var parents = TemplateService.TemplateInstantiator.DetailParentsOf(AppPackageAdapter.ToTemplate(p));
        foreach (var m in p.Modules.Where(m => m?.Copy is not null))
        {
            var at = $"modules[{m.Code}].copy";
            if (parents.ContainsKey(m.Code)) { errors.Add($"{at}: 明細模組不能設定複製（跟著表頭複製）"); continue; }
            var own = m.Blocks.SelectMany(b => b.Fields).Select(f => f.Code).ToHashSet(StringComparer.Ordinal);
            var reset = m.Copy!.Reset ?? [];
            foreach (var code in reset.Where(c => !own.Contains(c))) errors.Add($"{at}.reset: {code} 不是這個模組的欄位");
            if (reset.Distinct(StringComparer.Ordinal).Count() != reset.Count) errors.Add($"{at}.reset: 欄位不能重複");
        }
    }

    /// <summary>
    /// 結構（K-02）：代號不重複；Module 是本套件的非明細模組，Lines 是它的明細模組；Output 與 Component 是參照同一個模組的一般參照；
    /// Base、Qty 是數字欄位、Scrap 是數字或百分比、Date 是日期；Status.Field 是 Module 的下拉欄位、Active 是它的選項代號（至少一個）；
    /// Label、Unit 是 Module、Lines 上的欄位。
    /// </summary>
    private static void Format37Structures(AppPackageData p, Dictionary<string, TemplateField> fields, List<string> errors)
    {
        if (p.Structures is not { } structures) return;
        if (structures.Count > MaxStructures) errors.Add($"structures: 最多 {MaxStructures} 個");
        var parents = TemplateService.TemplateInstantiator.DetailParentsOf(AppPackageAdapter.ToTemplate(p));
        var own = p.Modules.Select(m => m.Code).ToHashSet(StringComparer.Ordinal);
        var codes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var st in structures)
        {
            if (st is null) { errors.Add("structures: 不能有 null"); continue; }
            var at = $"structures[{st.Code}]";
            if (!CodePattern().IsMatch(st.Code ?? "")) errors.Add($"{at}.code: 代號格式不對");
            else if (!codes.Add(st.Code!)) errors.Add($"{at}.code: 重複");
            if (!own.Contains(st.Module ?? "") || parents.ContainsKey(st.Module!)) { errors.Add($"{at}.module: 要是本套件的非明細模組"); continue; }
            if (parents.GetValueOrDefault(st.Lines ?? "") != st.Module) { errors.Add($"{at}.lines: 要是 {st.Module} 的明細模組"); continue; }
            TemplateField? On(string? name, string module, string key)
            {
                if (name is not null && TemplateQualified.ModuleOf(name) == module && fields.TryGetValue(name, out var f)) return f;
                errors.Add($"{at}.{key}: 要是 {module} 的欄位");
                return null;
            }
            bool Numeric(TemplateField f, bool percent = false) => f.Type is FieldType.Integer or FieldType.Decimal || percent && f.Type == FieldType.Percent
                || f.Type == FieldType.Formula && TemplateService.TemplateGraph.ConfigString(f.Config, "resultType") == "number";
            string? TargetOf(TemplateField f) =>
                f.Type == FieldType.Reference && TemplateService.TemplateGraph.ConfigString(f.Config, "relation") is null or "lookup"
                && TemplateService.TemplateGraph.ConfigObject(f.Config, "refTarget") is { } rt
                    ? $"{TemplateService.TemplateGraph.ConfigString(rt, "app")}/{TemplateService.TemplateGraph.ConfigString(rt, "key")}" : null;
            var output = On(st.Output, st.Module!, "output");
            var component = On(st.Component, st.Lines!, "component");
            if (output is not null && component is not null && (TargetOf(output) is not { } o || TargetOf(component) != o))
                errors.Add($"{at}: output 與 component 要是指向同一個模組的一般參照欄位");
            if (On(st.Base, st.Module!, "base") is { } b && !Numeric(b)) errors.Add($"{at}.base: 要是數字欄位");
            if (On(st.Date, st.Module!, "date") is { } d && d.Type != FieldType.Date) errors.Add($"{at}.date: 要是日期欄位");
            if (On(st.Qty, st.Lines!, "qty") is { } q && !Numeric(q)) errors.Add($"{at}.qty: 要是數字欄位");
            if (st.Scrap is not null && On(st.Scrap, st.Lines!, "scrap") is { } sc && !Numeric(sc, percent: true)) errors.Add($"{at}.scrap: 要是數字或百分比欄位");
            if (st.Label is not null) On(st.Label, st.Module!, "label");
            if (st.Unit is not null) On(st.Unit, st.Lines!, "unit");
            if (On(st.Status?.Field, st.Module!, "status.field") is { } status)
            {
                var options = status.Options.Select(o => o.Code).ToHashSet(StringComparer.Ordinal);
                if (status.Type != FieldType.Enum || st.Status!.Active is not { Count: > 0 } active || active.Any(a => !options.Contains(a)))
                    errors.Add($"{at}.status: field 要是下拉欄位，active 至少一個、都是它的選項代號");
            }
        }
    }

    [System.Text.RegularExpressions.GeneratedRegex("^[a-z][a-z0-9-]{0,39}$")]
    private static partial System.Text.RegularExpressions.Regex CodePattern();

    /// <summary>
    /// 逐參照記錄的明細同步（K-05）的套件層檢查：each 物件形、trace、sync 要一起寫，只用在 create，不能和 lines、match、as、eachWhere 同時用；
    /// trace 是目標模組的欄位、each.via 是來源模組的欄位。參照目標、明細關係與追溯方向在開啟時由事件驗證檢查（模組都建好才判斷得了）。
    /// </summary>
    private static void Format37EachVia(AppPackageData p, Dictionary<string, TemplateField> fields, List<string> errors)
    {
        var events = p.Events.Where(e => e is not null).Select(e => (Event: e, At: $"events[{e.Code}]"))
            .Concat(p.Integrations.Where(g => g is not null)
                .SelectMany(g => g.Events.Where(e => e is not null).Select(e => (Event: e, At: $"integrations[{g.Code}].events[{e.Code}]"))));
        foreach (var (e, at) in events)
            foreach (var fx in e.Effects.Where(x => x is not null && (x.EachVia is not null || x.Trace is not null || x.Sync is not null)))
            {
                var fat = $"{at}.effects[{fx.Code}]";
                if (fx.Kind != "create" || fx.EachVia is null || fx.Trace is null || fx.Sync != true || fx.Lines is not null
                    || fx.Match is not null || fx.As is not null || fx.EachWhere is not null)
                {
                    errors.Add($"{fat}: each {{ via, lines }}、trace、sync: true 要一起寫，只用在 create，不能和 lines、match、as、eachWhere 同時用");
                    continue;
                }
                if (TemplateQualified.ModuleOf(fx.EachVia.Via) != e.Source || !fields.ContainsKey(fx.EachVia.Via))
                    errors.Add($"{fat}.each.via: 要是來源模組 {e.Source} 的欄位");
                if (string.IsNullOrEmpty(fx.EachVia.Lines)) errors.Add($"{fat}.each.lines: 要寫被參照模組的明細模組代號");
                if (TemplateQualified.ModuleOf(fx.Trace) != fx.Target || !fields.ContainsKey(fx.Trace))
                    errors.Add($"{fat}.trace: 要是目標模組 {fx.Target} 的欄位");
            }
    }

    /// <summary>
    /// 被引用後鎖轉移（K-03）：只能寫在下拉欄位，from、to 是這個欄位的選項代號且不同；形狀與格式號在 <see cref="LockWhenReferencedShape"/> 檢查。
    /// </summary>
    private static void Format37LockTransitions(AppPackageData p, List<string> errors)
    {
        var owners = p.Modules.Select(m => (Code: m.Code, Fields: m.Blocks.SelectMany(b => b.Fields)))
            .Concat(p.Contributions.Where(c => c?.Module is not null).Select(c => (Code: $"{c.Master}/{c.Module}", Fields: c.Fields.Where(f => f is not null))));
        foreach (var (code, list) in owners)
            foreach (var f in list)
            {
                if (ConfigObject(f.Config, "lockWhenReferenced") is not { } lockConfig || ConfigArray(lockConfig, "transitions") is not { } transitions) continue;
                var at = $"{code}.{f.Code}.config.lockWhenReferenced.transitions";
                if (f.Type != FieldType.Enum) { errors.Add($"{at}: 只能用在下拉欄位"); continue; }
                var options = f.Options.Select(o => o.Code).ToHashSet(StringComparer.Ordinal);
                foreach (var t in transitions.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.Object))
                {
                    var (from, to) = (ConfigString(t, "from"), ConfigString(t, "to"));
                    if (from is null || to is null || !options.Contains(from) || !options.Contains(to) || from == to)
                        errors.Add($"{at}: {from} → {to} 要是這個欄位兩個不同的選項代號");
                }
            }
    }
}
