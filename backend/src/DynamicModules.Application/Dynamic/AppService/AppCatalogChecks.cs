using System.Text.Json;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.AppService;

/// <summary>
/// 內建套件的目錄層靜態檢查（整合設計 §3.3、§8.1）：套件彼此對帳整合引用的夥伴欄位，
/// 並把所有內建事件（含整合事件）放進同一張模組層級的圖找循環。匯入的套件夥伴未知，只能在安裝時擋。
/// </summary>
public static class AppCatalogChecks
{
    public static List<string> Run(IReadOnlyList<AppPackageData> packages) => [.. PartnerSymbols(packages), .. EventCycles(packages), .. LockReferences(packages), .. PlanBalances(packages), .. PlanResultLabels(packages)];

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
