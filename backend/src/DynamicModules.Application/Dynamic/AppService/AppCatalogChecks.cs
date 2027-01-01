using System.Text.Json;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.PlanService;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.AppService;

/// <summary>
/// 內建套件的目錄層靜態檢查（整合設計 §3.3、§8.1）：套件彼此對帳整合引用的夥伴欄位，
/// 並把所有內建事件（含整合事件）放進同一張模組層級的圖找循環。匯入的套件夥伴未知，只能在安裝時擋。
/// </summary>
public static class AppCatalogChecks
{
    public static List<string> Run(IReadOnlyList<AppPackageData> packages) => [.. PartnerSymbols(packages), .. EventCycles(packages), .. LockReferences(packages), .. PlanBalances(packages), .. PlanPartners(packages), .. PlanResultLabels(packages)];

    /// <summary>
    /// 整合引用的夥伴東西要在夥伴套件裡找得到：with[].modules、欄位 refTarget.key 指向的模組、事件寫入或讀取的欄位（&lt;appId&gt;/模組.欄位），
    /// 以及寫入夥伴下拉欄位的選項常數（opt_代號）。夥伴不在目錄就略過。
    /// </summary>
    private static IEnumerable<string> PartnerSymbols(IReadOnlyList<AppPackageData> packages)
    {
        var byId = packages.ToDictionary(p => p.Manifest.Id);
        foreach (var owner in packages)
            foreach (var integration in owner.Integrations)
            {
                var prefix = $"{owner.Manifest.Id} 的整合 {integration.Code}";
                foreach (var w in integration.With)
                    if (byId.TryGetValue(w.Id, out var withPartner))
                        foreach (var m in w.Modules.Where(m => withPartner.Modules.All(x => x.Code != m)))
                            yield return $"{prefix} 的 with 列了 {w.Id} 沒有的模組：{w.Id}/{m}";
                foreach (var f in integration.Fields)
                    if (RefTargetOf(f) is { } rt && byId.TryGetValue(rt.App, out var refPartner) && refPartner.Modules.All(m => m.Code != rt.Key))
                        yield return $"{prefix} 的欄位 {f.Module}.{f.Code} 參照了 {rt.App} 沒有的模組：{rt.App}/{rt.Key}";
                foreach (var set in integration.Events.SelectMany(e => e.Effects).SelectMany(x => x.Set))
                {
                    if (set.Const is not { ValueKind: JsonValueKind.String } c || c.GetString() is not { } value || !value.StartsWith("opt_")) continue;
                    if (AppPackageValidator.SplitPartner(set.To) is not { } to || !byId.TryGetValue(to.App, out var optPartner)) continue;
                    var parts = to.Remainder.Split('.');
                    var target = parts.Length == 2
                        ? optPartner.Modules.FirstOrDefault(m => m.Code == parts[0])?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(x => x.Code == parts[1])
                        : null;
                    if (target is { Type: FieldType.Enum or FieldType.MultiEnum } && target.Options.All(o => $"opt_{o.Code}" != value))
                        yield return $"{prefix} 寫入 {set.To} 的選項常數 {value} 是 {to.App} 沒有的選項";
                }
                foreach (var symbol in Symbols(integration).Distinct())
                {
                    if (AppPackageValidator.SplitPartner(symbol) is not { } split || !byId.TryGetValue(split.App, out var partner)) continue;
                    var qualified = split.Remainder;
                    var dot = qualified.IndexOf('.');
                    var module = dot < 0 ? qualified : qualified[..dot];
                    var field = dot < 0 ? null : qualified[(dot + 1)..];
                    var found = partner.Modules.FirstOrDefault(m => m.Code == module);
                    if (found is null) yield return $"{owner.Manifest.Id} 的整合 {integration.Code} 引用了 {split.App} 沒有的模組：{symbol}";
                    // 夥伴自己的整合加在那個模組上的欄位也算（s2g4 D-49，例：銷售對庫存的整合加的出貨倉）
                    else if (field is not null && !found.Blocks.SelectMany(b => b.Fields).Any(f => f.Code == field)
                             && !partner.Integrations.SelectMany(g => g.Fields).Any(f => f is not null && f.Module == module && f.Code == field))
                        yield return $"{owner.Manifest.Id} 的整合 {integration.Code} 引用了 {split.App} 沒有的欄位：{symbol}";
                }
            }
    }

    /// <summary>計畫引用夥伴的餘額（s4p D-56）：夥伴在目錄裡時，那個模組要真的是有餘額的帳；執行時才發現的話，補貨會整次不能執行。</summary>
    private static IEnumerable<string> PlanBalances(IReadOnlyList<AppPackageData> packages)
    {
        var byId = packages.ToDictionary(p => p.Manifest.Id);
        foreach (var owner in packages)
            foreach (var plan in owner.Plans ?? [])
                foreach (var balance in plan.Supply.Select(s => s.Balance).OfType<string>())
                    if (AppPackageValidator.SplitPartner(balance) is { } split && byId.TryGetValue(split.App, out var partner)
                        && partner.Ledgers.FirstOrDefault(l => l.Module == split.Remainder)?.Balance is null)
                        yield return $"{owner.Manifest.Id} 的計畫 {plan.Code} 引用了 {split.App} 沒有餘額的模組：{balance}";
    }

    /// <summary>
    /// 計畫和夥伴互相引用的東西（s4p5）：單一套件的驗證看不到對方，執行時才發現就整次不能執行。
    /// 需求與供給來源的模組、欄位、狀態要在；整合加的產出指到的計畫要在、是淨需求、對象相同，夥伴沒開時要有保底結果；表頭的項數欄位要指到真的有的產出。
    /// </summary>
    private static IEnumerable<string> PlanPartners(IReadOnlyList<AppPackageData> packages)
    {
        var byId = packages.ToDictionary(p => p.Manifest.Id);
        (AppPackageData App, string Code)? Partner(string? symbol) =>
            AppPackageValidator.SplitPartner(symbol) is { } s && byId.TryGetValue(s.App, out var app) ? (app, s.Remainder) : null;
        static IEnumerable<(string Code, FieldType Type, JsonElement Config, List<TemplateOption> Options)> FieldsOf(AppPackageData app, string module) =>
            (app.Modules.FirstOrDefault(m => m.Code == module)?.Blocks.SelectMany(b => b.Fields).Select(f => (f.Code, f.Type, f.Config, f.Options)) ?? [])
                .Concat(app.Integrations.SelectMany(g => g.Fields).Where(f => f.Module == module).Select(f => (f.Code, f.Type, f.Config, new List<TemplateOption>())));
        static string? Target(AppPackageData app, JsonElement config, bool detailOnly = false)
        {
            if (config.ValueKind != JsonValueKind.Object || !config.TryGetProperty("refTarget", out var t) || t.ValueKind != JsonValueKind.Object || !t.TryGetProperty("key", out var key)) return null;
            if (detailOnly && !(config.TryGetProperty("relation", out var r) && r.ValueKind == JsonValueKind.String && r.GetString() == "detail")) return null;
            return t.TryGetProperty("app", out var a) && a.GetString() is { } other && other != app.Manifest.Id ? $"{other}/{key.GetString()}" : key.GetString();
        }

        // 參照指到的模組一律寫成 應用程式/模組，兩邊才比得起來
        static string Full(AppPackageData app, string module) => module.Contains('/') ? module : $"{app.Manifest.Id}/{module}";
        static bool Flag(JsonElement config, string key) => config.ValueKind == JsonValueKind.Object && config.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.True;
        static PlanFieldView View(AppPackageData app, (string Code, FieldType Type, JsonElement Config, List<TemplateOption> Options) f) => new(
            f.Type == FieldType.Reference && Target(app, f.Config) is { } to ? Full(app, to) : null, f.Type == FieldType.Date,
            f.Type is FieldType.Integer or FieldType.Decimal or FieldType.Currency
                || f.Type == FieldType.Formula && f.Config.ValueKind == JsonValueKind.Object && f.Config.TryGetProperty("resultType", out var r) && r.GetString() == "number",
            Flag(f.Config, "isFilterable") || Flag(f.Config, "isSortable"));
        static string HeaderOf(AppPackageData app, string module) =>
            FieldsOf(app, module).Select(f => Target(app, f.Config, detailOnly: true)).FirstOrDefault(t => t is not null) ?? module;
        // 來源的欄位；symbol 是宣告的寫法（$parent. 是表頭的，其餘帶著模組）
        static PlanFieldView? Find(AppPackageData app, string code, string? module, string symbol)
        {
            var onHeader = symbol.StartsWith(PlanParent.Prefix, StringComparison.Ordinal);
            var found = (onHeader ? FieldsOf(app, HeaderOf(app, code)).Where(f => f.Code == symbol[PlanParent.Prefix.Length..]) : FieldsOf(app, code).Where(f => $"{module}.{f.Code}" == symbol)).ToList();
            return found.Count > 0 ? View(app, found[0]) : null;
        }

        foreach (var owner in packages)
        {
            foreach (var plan in owner.Plans ?? [])
            {
                var prefix = $"{owner.Manifest.Id} 的計畫 {plan.Code}";
                foreach (var s in plan.Supply.Concat(plan.Demand ?? []))
                {
                    if (Partner(s.Module) is not { } source) continue;
                    if (source.App.Modules.All(m => m.Code != source.Code)) { yield return $"{prefix} 引用了夥伴沒有的模組：{s.Module}"; continue; }
                    var fields = FieldsOf(source.App, source.Code).ToList();
                    var header = HeaderOf(source.App, source.Code);
                    foreach (var symbol in new[] { s.Subject, s.Qty }.Concat(s.Date ?? []).Concat((s.Origin ?? []).Select(o => o.Field)).OfType<string>().Where(x => x != PlanParent.Self))
                    {
                        var found = symbol.StartsWith(PlanParent.Prefix, StringComparison.Ordinal)
                            ? FieldsOf(source.App, header).Any(f => f.Code == symbol[PlanParent.Prefix.Length..])
                            : fields.Any(f => $"{s.Module}.{f.Code}" == symbol);
                        if (!found) yield return $"{prefix} 引用了夥伴沒有的欄位：{symbol}";
                    }
                    // 欄位在還不夠：用途、型別、指向的模組要和計畫自己的來源受同樣的檢查（D-116）
                    var wanted = Full(owner, plan.Subject.Module);
                    foreach (var (fault, symbol) in PlanSourceCheck.Faults(s, wanted, x => Find(source.App, source.Code, s.Module, x)))
                        yield return $"{prefix}：{symbol} " + fault switch
                        {
                            PlanSourceFault.SubjectTarget => $"不是指向 {wanted} 的參照",
                            PlanSourceFault.QtyNotNumber => "不是數字",
                            PlanSourceFault.QtyNotIndexed => "沒有開啟篩選或排序，不能加總",
                            PlanSourceFault.DateNotDate => "不是日期",
                            _ => "不是參照",
                        };
                    var status = source.App.Workflows.FirstOrDefault(w => w.Module == header)?.StatusField;
                    var options = FieldsOf(source.App, header).FirstOrDefault(f => f.Code == status).Options ?? [];
                    foreach (var state in (s.HeaderStates ?? []).Where(x => options.All(o => o.Code != x)))
                        yield return $"{prefix} 引用了 {s.Module} 沒有的狀態：{state}";
                }
                // 每個需求的來源記錄都要和帶值目標（自己的與夥伴替它加的產出）同一個模組
                var carried = (plan.Outputs ?? []).Select(o => (App: owner, Output: o))
                    .Concat(packages.SelectMany(x => x.Integrations.SelectMany(g => g.PlanOutputs ?? []).Where(o => o.Plan == $"{owner.Manifest.Id}/{plan.Code}").Select(o => (App: x, Output: o))))
                    .SelectMany(x => (x.Output.Set ?? []).Concat(x.Output.LineSet ?? []).Where(v => v.From == PlanValues.Origin).Select(v => (x.App, v.To)))
                    .Select(x => x.To.Split('.') is [var module, _] ? Find(x.App, module, module, x.To)?.Target : null).OfType<string>().Distinct().ToList();
                foreach (var s in plan.Demand ?? [])
                {
                    var (app, code) = Partner(s.Module) ?? (owner, s.Module ?? "");
                    foreach (var (symbol, target) in PlanSourceCheck.Origins(s, Full(app, HeaderOf(app, code)), x => Find(app, code, s.Module, x)))
                        foreach (var wanted in carried.Where(to => !PlanSourceCheck.SameOrigin(to, [target]))) yield return $"{prefix}：{symbol} 不是指向 {wanted} 的參照";
                }
                foreach (var code in plan.RunLog.Header.Counts?.Keys.ToList() ?? [])
                    if (Partner(code) is { } output && output.App.Integrations.SelectMany(g => g.PlanOutputs ?? []).All(o => o.Plan != $"{owner.Manifest.Id}/{plan.Code}" || o.Code != output.Code))
                        yield return $"{prefix} 的項數欄位引用了夥伴沒有的產出：{code}";
            }
            foreach (var g in owner.Integrations)
                foreach (var o in g.PlanOutputs ?? [])
                {
                    if (Partner(o.Plan) is not { } target) continue;
                    var prefix = $"{owner.Manifest.Id} 的整合 {g.Code} 的產出 {o.Code}";
                    if (target.App.Plans?.FirstOrDefault(p => p.Code == target.Code) is not { Kind: PlanKinds.Net } plan) { yield return $"{prefix} 引用了夥伴沒有的淨需求計畫：{o.Plan}"; continue; }
                    var to = (o.LineSet ?? []).Concat(o.Set ?? []).FirstOrDefault(s => s.From == PlanValues.Subject)?.To.Split('.');
                    var carried = to is [var module, var field] ? FieldsOf(owner, module).FirstOrDefault(f => f.Code == field).Config : default;
                    if (Target(owner, carried) is not { } subject || (subject.Contains('/') ? subject : $"{owner.Manifest.Id}/{subject}") != (plan.Subject.Module.Contains('/') ? plan.Subject.Module : $"{target.App.Manifest.Id}/{plan.Subject.Module}"))
                        yield return $"{prefix} 的對象和計畫 {o.Plan} 不同";
                    // 夥伴沒開、或條件不成立時沒有產出可用，結果要有話可說
                    if ((plan.Otherwise ?? []).All(x => x.When is not null)) yield return $"{prefix}：計畫 {o.Plan} 沒有保底的 otherwise";
                }
        }
    }

    /// <summary>
    /// 計畫的結果與說明只靠選項文字表達：內建套件四語都要有，缺一種就會退回別的語言。
    /// 只查內建：客戶可以改選項文字，匯出再匯入不能因此被拒。
    /// </summary>
    private static IEnumerable<string> PlanResultLabels(IReadOnlyList<AppPackageData> packages)
    {
        foreach (var owner in packages)
            foreach (var plan in owner.Plans ?? [])
                foreach (var name in new[] { plan.RunLog.Columns.Result, plan.RunLog.Columns.Notes })
                    foreach (var o in owner.Modules.SelectMany(m => m.Blocks.SelectMany(b => b.Fields).Where(f => $"{m.Code}.{f.Code}" == name)).SelectMany(f => f.Options))
                        if (AppPackageValidator.MissingLocales(o.Label) is { Count: > 0 } missing)
                            yield return $"{owner.Manifest.Id} 的計畫 {plan.Code} 的結果文字 {name}.{o.Code} 缺少語系 {string.Join("、", missing)}";
    }

    /// <summary>
    /// lockWhenReferenced 的清單項（s2g1 C-04）：執行時解析不到會默默略過（夥伴沒開），所以內建套件之間在這裡對帳——
    /// app 要在目錄裡，欄位要存在，而且是指向宣告模組的參照欄位。
    /// </summary>
    private static IEnumerable<string> LockReferences(IReadOnlyList<AppPackageData> packages)
    {
        var byId = packages.ToDictionary(p => p.Manifest.Id);
        foreach (var owner in packages)
            foreach (var module in owner.Modules)
                foreach (var field in module.Blocks.SelectMany(b => b.Fields))
                {
                    if (field.Config.ValueKind != JsonValueKind.Object || !field.Config.TryGetProperty("lockWhenReferenced", out var list)) continue;
                    // 物件形（s4p2 K-03）：引用者清單在 by
                    if (list.ValueKind == JsonValueKind.Object && list.TryGetProperty("by", out var by)) list = by;
                    if (list.ValueKind != JsonValueKind.Array) continue;
                    foreach (var text in list.EnumerateArray().Select(x => x.GetString()))
                        if (LockReference.Parse(text) is not { } item || !PointsAt(item, owner.Manifest.Id, module.Code))
                            yield return $"{owner.Manifest.Id}/{module.Code}.{field.Code}.config.lockWhenReferenced: 找不到 {text}";
                }

        bool PointsAt(LockReference item, string app, string module)
        {
            if (!byId.TryGetValue(item.App, out var partner)) return false;
            var parts = item.Field.Split('.');
            var found = partner.Modules.FirstOrDefault(m => m.Code == parts[0])?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Code == parts[1]);
            var config = found?.Config ?? partner.Integrations.SelectMany(g => g.Fields)
                .FirstOrDefault(f => f.Module == parts[0] && f.Code == parts[1])?.Config;
            if (config is not { ValueKind: JsonValueKind.Object } c || !c.TryGetProperty("refTarget", out var target)
                || target.ValueKind != JsonValueKind.Object || !target.TryGetProperty("key", out var key) || key.GetString() != module) return false;
            var targetApp = target.TryGetProperty("app", out var a) ? a.GetString() : item.App;
            return targetApp == app;
        }
    }

    private static (string App, string Key)? RefTargetOf(AppIntegrationField f) =>
        f.Config.ValueKind == JsonValueKind.Object && f.Config.TryGetProperty("refTarget", out var t) && t.ValueKind == JsonValueKind.Object
        && t.TryGetProperty("app", out var app) && app.ValueKind == JsonValueKind.String
        && t.TryGetProperty("key", out var key) && key.ValueKind == JsonValueKind.String
            ? (app.GetString()!, key.GetString()!)
            : null;

    private static IEnumerable<string> Symbols(AppIntegrationDecl integration)
    {
        foreach (var e in integration.Events)
            foreach (var effect in e.Effects)
            {
                if (effect.Target is not null) yield return effect.Target;
                // 明細樣板（s3c K-01）
                foreach (var line in (effect.Lines ?? []).Where(l => l is not null))
                {
                    if (line.Module is not null) yield return line.Module;
                    if (line.Each is not null) yield return line.Each;
                    foreach (var name in (line.SkipIfZero ?? []).Concat((line.EachWhere ?? []).Where(w => w is not null).SelectMany(w => new[] { w.Field, w.Via })).OfType<string>())
                        yield return name;
                }
                foreach (var set in effect.Set.Concat((effect.Lines ?? []).Where(l => l is not null).SelectMany(l => l.Set ?? [])).Where(s => s is not null))
                {
                    yield return set.To;
                    if (set.From is { } from) yield return from.Field;
                    // 取值鏈與查表（s3c K-02）
                    foreach (var src in set.Chain ?? [])
                    {
                        if (src?.From is { } chainFrom) yield return chainFrom.Field;
                        if (src?.Lookup is { } chainLookup) foreach (var s in LookupSymbols(chainLookup)) yield return s;
                    }
                    if (set.Lookup is { } lookup) foreach (var s in LookupSymbols(lookup)) yield return s;
                }
            }
    }

    private static IEnumerable<string> LookupSymbols(AppEventLookup lookup)
    {
        string?[] names = [lookup.Module, lookup.Value, lookup.Active,
            .. (lookup.Match ?? []).Where(m => m is not null).SelectMany(m => new[] { m.Field, m.From?.Field })];
        foreach (var name in names.OfType<string>()) yield return name;
    }

    private sealed record Node(string Key, string Source, string On, List<(string Module, bool Create, bool Update)> Writes);

    /// <summary>A 的某個效果寫入的模組正好是 B 的來源模組、且寫入的種類可能觸發 B 的觸發型態，就連一條邊（偏保守，不看 watch）。</summary>
    private static IEnumerable<string> EventCycles(IReadOnlyList<AppPackageData> packages)
    {
        var nodes = new List<Node>();
        foreach (var p in packages)
        {
            string Module(string code) => code.Contains('/') ? code : $"{p.Manifest.Id}/{code}";
            foreach (var e in p.Events.Concat(p.Integrations.SelectMany(i => i.Events)))
                nodes.Add(new Node($"{p.Manifest.Id}:{e.Code}", Module(e.Source), e.Trigger.On,
                    [.. e.Effects.Where(x => x.Target is not null).Select(x => (Module(x.Target!), x.Kind is "create" or "reverse", x.Kind != "create")),
                        // 明細樣板（s3c K-01）：建立的目標明細列也算建立
                        .. e.Effects.Where(x => x.Kind == "create").SelectMany(x => x.Lines ?? []).Where(l => l?.Module is not null)
                            .Select(l => (Module(l.Module), true, false))]));
        }
        bool Triggers((string Module, bool Create, bool Update) w, Node b) =>
            b.Source == w.Module && (b.On == "create" ? w.Create : w.Update);

        foreach (var start in nodes)
        {
            var path = new List<string> { start.Key };
            var dead = new HashSet<string>();
            if (Dfs(start) is { } cycle) { yield return $"內建套件的連動事件形成循環：{string.Join(" → ", cycle)}"; yield break; }

            List<string>? Dfs(Node node)
            {
                foreach (var next in nodes.Where(n => node.Writes.Any(w => Triggers(w, n))))
                {
                    if (next.Key == start.Key) return [.. path, start.Key];
                    if (path.Contains(next.Key) || dead.Contains(next.Key)) continue;
                    path.Add(next.Key);
                    if (Dfs(next) is { } found) return found;
                    path.RemoveAt(path.Count - 1);
                    dead.Add(next.Key);
                }
                return null;
            }
        }
    }
}
