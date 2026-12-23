using System.Text.Json;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using static DynamicModules.Application.Dynamic.TemplateService.TemplateGraph;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 19（s2g1 C-01）：查表 config.lookup 與帶值鏈的查表層。形狀在這裡檢查一次，引用的欄位是否存在、型別是否相符在引用層。
public static partial class AppPackageValidator
{
    private static readonly string[] LookupKeys =
        ["module", "match", "date", "value", "candidates", "baseline", "activeField", "except", "asSystem"];

    private static void LookupShape(string at, JsonElement v, bool allowActiveOnly, List<string> errors)
    {
        if (v.ValueKind != JsonValueKind.Object) { errors.Add($"{at} 要是物件"); return; }
        if (allowActiveOnly && IsActiveOnlyLookup(v)) return;
        foreach (var p in v.EnumerateObject().Where(x => !LookupKeys.Contains(x.Name))) errors.Add($"{at} 不認得 \"{p.Name}\"");
        if (ConfigString(v, "module") is null) errors.Add($"{at}.module 必填");
        if (ConfigArray(v, "match") is not { } match || match.GetArrayLength() == 0
            || !match.EnumerateArray().All(m => m.ValueKind == JsonValueKind.Object && ConfigString(m, "field") is not null
                && (ConfigString(m, "eq") is not null ^ m.TryGetProperty("const", out _))
                && m.EnumerateObject().All(x => x.Name is "field" or "eq" or "const")))
            errors.Add($"{at}.match 至少一項，每項是 {{ field, eq }} 或 {{ field, const }}");
        if (v.TryGetProperty("date", out var date)
            && (date.ValueKind != JsonValueKind.Object || ConfigString(date, "field") is null || ConfigString(date, "onOrBefore") is null))
            errors.Add($"{at}.date 要寫 {{ field, onOrBefore }}");
        var hasValue = ConfigString(v, "value") is not null;
        var hasCandidates = ConfigString(v, "candidates") is not null;
        if (!hasValue && !hasCandidates) errors.Add($"{at}: 查表至少要設定取值或候選其中一項");
        var except = v.TryGetProperty("except", out var e) && e.ValueKind == JsonValueKind.True;
        var hasBaseline = v.TryGetProperty("baseline", out var baseline);
        if (except && (!hasCandidates || hasValue || hasBaseline)) errors.Add($"{at}: 查表排除模式只能搭配候選，且不能同時設定基準");
        if (hasBaseline && (baseline.ValueKind != JsonValueKind.Object || ConfigString(baseline, "field") is null
                || hasValue && (!baseline.TryGetProperty("value", out _) || ConfigString(baseline, "on") is null)))
            errors.Add($"{at}.baseline 要寫 {{ ref?, field }}，取值模式另要 value 與 on");
        // 基準的取值會直接填進欄位：只收單一值，或多選欄位的文字清單
        else if (hasBaseline && baseline.TryGetProperty("value", out var fallback)
                 && (fallback.ValueKind == JsonValueKind.Object
                     || fallback.ValueKind == JsonValueKind.Array && fallback.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String)))
            errors.Add($"{at}.baseline.value 要是單一值或文字清單，清單裡不能有 null");
    }

    private static void ScaleFromShape(string at, FieldType type, JsonElement v, List<string> errors)
    {
        if (v.ValueKind != JsonValueKind.Object || ConfigString(v, "field") is null
            || v.EnumerateObject().Any(x => x.Name is not ("field" or "via" or "reject")))
        {
            errors.Add($"{at} 要寫 {{ field, via?, reject? }}");
            return;
        }
        if (v.TryGetProperty("via", out var via)
            && (via.ValueKind != JsonValueKind.Array || via.GetArrayLength() is < 1 or > 2
                || via.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String)))
            errors.Add($"{at}: 位數來源「{ConfigString(v, "field")}」必須是整數欄位，經參照最多兩層");
        if (type is not (FieldType.Decimal or FieldType.Currency or FieldType.Percent or FieldType.Formula or FieldType.Rollup))
            errors.Add($"{at} 只能用在數值、公式與彙總欄位");
        if (v.TryGetProperty("reject", out var reject) && (reject.ValueKind is not (JsonValueKind.True or JsonValueKind.False) || type != FieldType.Formula))
            errors.Add($"{at}.reject 只收在公式欄位");
        if (type == FieldType.Rollup && (v.TryGetProperty("via", out _) || ConfigString(v, "field")!.StartsWith('$')))
            errors.Add($"{at}: 彙總欄位的位數來源只能是本筆欄位");
    }

    private static void Format19FieldReferences(AppPackageData p, Dictionary<string, TemplateField> fields, MasterScope scope,
        Func<string?, string, (bool Ok, TemplateField? Def, string? Error)> targetField, List<string> errors)
    {
        if (p.FormatVersion < UnitFormatVersion) return;
        var modules = p.Modules.Select(m => m.Code).ToHashSet(StringComparer.Ordinal);
        // 參照欄位指向的模組：本套件代號或「app/模組」。owner 是定義該欄位的模組（主檔裡的參照沒寫 app 時指同一個主檔）
        string? TargetOf(TemplateField? f, string? owner)
        {
            if (f is not { Type: FieldType.Reference } || ConfigObject(f.Config, "refTarget") is not { } rt || ConfigString(rt, "kind") != "module") return null;
            var key = ConfigString(rt, "key");
            if (ConfigString(rt, "app") is { } app) return $"{app}/{key}";
            return owner?.IndexOf('/') is int slash && slash > 0 ? $"{owner[..slash]}/{key}" : key;
        }

        foreach (var m in p.Modules)
        {
            var detail = m.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => ConfigString(f.Config, "relation") == "detail");
            var parent = TargetOf(detail, m.Code);
            CheckLookupCycle(m.Code, m.Blocks.SelectMany(b => b.Fields));
            foreach (var f in m.Blocks.SelectMany(b => b.Fields))
            {
                var tables = new List<JsonElement>();
                if (ConfigObject(f.Config, "lookup") is { } own) tables.Add(own);
                if (ConfigArray(f.Config, "defaultChain") is { } chain)
                    foreach (var link in chain.EnumerateArray().Where(l => l.ValueKind == JsonValueKind.Object))
                        if (ConfigObject(link, "lookup") is { } table) tables.Add(table);
                foreach (var table in tables) Check($"{m.Code}.{f.Code}.lookup", m.Code, parent, f, table);
                if (ConfigArray(f.Config, "derive") is { } derive && TargetOf(f, m.Code) is { } traced)
                    foreach (var map in derive.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object))
                    {
                        // from 是追溯列模組的欄位、to 是本模組的欄位
                        var (from, to) = (ConfigString(map, "from"), ConfigString(map, "to"));
                        if (from is null || !from.StartsWith(traced + ".", StringComparison.Ordinal)
                            || modules.Contains(traced) && !fields.ContainsKey(from))
                            errors.Add($"{m.Code}.{f.Code}.derive.from: 要是 {traced} 的欄位");
                        if (to is null || !to.StartsWith(m.Code + ".", StringComparison.Ordinal) || !fields.ContainsKey(to))
                            errors.Add($"{m.Code}.{f.Code}.derive.to: 要是 {m.Code} 的欄位");
                    }
                if (ConfigString(f.Config, "perUnitOf") is { } unit && !IsRatio(fields.GetValueOrDefault(Qualify(m.Code, unit))))
                    errors.Add($"{m.Code}.{f.Code}.perUnitOf: {unit} 必須是同模組、以查表取值且設定基準欄位的數字欄位");
                if (ConfigObject(f.Config, "scaleFrom") is { } scale) CheckScale($"{m.Code}.{f.Code}.scaleFrom", m.Code, parent, scale);
            }
        }

        // 貢獻到可擴充主檔的欄位（#502）：依目標主檔分組，同一個主檔上貢獻的取值查表欄位不能互相繞成循環
        foreach (var group in p.Contributions.Where(c => c?.Master is not null && c.Module is not null).GroupBy(c => $"{c.Master}/{c.Module}"))
            CheckLookupCycle(group.Key, group.SelectMany(c => c.Fields.Where(f => f is not null)));

        // 取值查表的相依（本模組欄位）不能繞成循環（#502）：執行時依相依排序求值，規則同 FieldRules.CheckLookupCycle
        void CheckLookupCycle(string owner, IEnumerable<TemplateField> fieldsOfOwner)
        {
            var codes = fieldsOfOwner
                .Where(f => ConfigObject(f.Config, "lookup") is { } l && ConfigString(l, "value") is not null).ToList();
            var deps = codes.Select((f, i) =>
            {
                var l = ConfigObject(f.Config, "lookup")!.Value;
                var reads = (ConfigArray(l, "match")?.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object).Select(x => ConfigString(x, "eq")) ?? [])
                    .Append(ConfigObject(l, "date") is { } d ? ConfigString(d, "onOrBefore") : null);
                if (ConfigObject(l, "baseline") is { } b) reads = reads.Append(ConfigString(b, "on")).Append(ConfigString(b, "ref") ?? ConfigString(b, "field"));
                return (IReadOnlyCollection<int>)reads
                    .Where(r => r is not null && r != LookupMatchItem.Self && !r.StartsWith("$parent.", StringComparison.Ordinal))
                    .Select(r => codes.FindIndex(c => c.Code == r)).Where(j => j >= 0 && j != i).Distinct().ToList();
            }).ToList();
            if (LookupOrder.SortByDeps(deps) is null)
                errors.Add($"{owner}: 取值查表的欄位（{string.Join("、", codes.Select(c => c.Code))}）互相相依，形成循環，無法決定帶值順序");
        }

        // 每單位價格（C-03）的依據：查表取值而且有基準欄位
        static bool IsRatio(TemplateField? f) =>
            f is { Type: FieldType.Decimal or FieldType.Currency or FieldType.Percent or FieldType.Integer }
            && ConfigObject(f.Config, "lookup") is { } lookup && ConfigString(lookup, "value") is not null
            && ConfigObject(lookup, "baseline") is { } baseline && ConfigString(baseline, "on") is not null;

        // 位數來源（C-02）：整數欄位；經參照最多兩層，讀到的欄位要鎖定（或帶值鎖定的快照）。主檔定義沒有 config 時交給開啟時的欄位驗證
        void CheckScale(string at, string module, string? parent, JsonElement scale)
        {
            if (ConfigString(scale, "field") is not { } name) return;
            void Bad() => errors.Add($"{at}: 位數來源「{name}」必須是整數欄位，經參照最多兩層");
            if (ConfigArray(scale, "via") is not { } via)
            {
                var own = name.StartsWith("$parent.", StringComparison.Ordinal)
                    ? parent is null ? null : fields.GetValueOrDefault(Qualify(parent, name["$parent.".Length..]))
                    : fields.GetValueOrDefault(Qualify(module, name));
                if (own?.Type != FieldType.Integer) Bad();
                return;
            }
            var holder = module;
            var index = 0;
            foreach (var hop in via.EnumerateArray())
            {
                if (hop.ValueKind != JsonValueKind.String) return;
                // 格式 22：第一層可以是 $parent.<表頭參照>（從表頭的參照出發，例：分配列依明細品項的庫存單位取位數）
                var first = hop.GetString()!;
                var onParent = index == 0 && first.StartsWith("$parent.", StringComparison.Ordinal);
                if (onParent && (p.FormatVersion < SubLineFormatVersion || parent is null)) { Bad(); return; }
                if (onParent) holder = parent!;
                var (found, def, _) = index == 0
                    ? (true, fields.GetValueOrDefault(onParent ? Qualify(parent!, first["$parent.".Length..]) : Qualify(module, first)), null)
                    : targetField(hop.GetString(), holder);
                if (!found) { Bad(); return; }
                if (def is null) return;
                if (TargetOf(def, holder) is not { } next) { Bad(); return; }
                holder = next;
                index++;
            }
            var (ok, target, _) = targetField(name, holder);
            if (!ok || target is not null && target.Type != FieldType.Integer) { Bad(); return; }
            if (target is null || target.Config.ValueKind != JsonValueKind.Object || !target.Config.EnumerateObject().Any()) return;
            if (!target.Config.TryGetProperty("lockWhenReferenced", out _) && !IsLockedSnapshot(holder, name))
                errors.Add($"{at}: 位數來源「{name}」經參照讀取，必須宣告被引用後鎖定，或是帶值鎖定的快照");
        }

        bool IsLockedSnapshot(string holder, string qualified) =>
            p.Modules.FirstOrDefault(x => x.Code == holder)?.Blocks.SelectMany(b => b.Fields).Any(f =>
                ConfigObject(f.Config, "fill") is { } fill && ConfigString(fill, "mode") == "lock"
                && ConfigArray(fill, "map") is { } map
                && map.EnumerateArray().Any(e => ConfigString(e, "to") == qualified[(qualified.LastIndexOf('.') + 1)..])) == true;

        void Check(string at, string module, string? parent, TemplateField field, JsonElement lookup)
        {
            void BadMatch(string? name) => errors.Add($"{at}: 查表條件「{name}」的兩邊必須是同型別的欄位，參照要指向同一個模組");
            // 啟用欄位在本欄位指向的目標模組上
            void CheckActive(string name)
            {
                var (ok, def, _) = TargetOf(field, module) is { } target ? targetField(name, target) : (false, null, null);
                if (!ok || def is not null && def.Type != FieldType.Boolean) BadMatch(name);
            }
            var source = ConfigString(lookup, "module");
            if (source is null)
            {
                if (IsActiveOnlyLookup(lookup)) CheckActive(ConfigString(lookup, "activeField")!);
                return;
            }
            var external = source.IndexOf('/') is var slash && slash > 0;
            if (external ? !scope.Declares(source[..slash]) : !modules.Contains(source))
            {
                errors.Add($"{at}: 查表模組「{source}」不存在或未啟用");
                return;
            }
            // 本模組或 $parent 表頭的欄位；主檔定義未知時 Def 是 null
            TemplateField? Own(string? name)
            {
                if (name is null) return null;
                if (!name.StartsWith("$parent.", StringComparison.Ordinal)) return fields.GetValueOrDefault(Qualify(module, name));
                return parent is null ? null : fields.GetValueOrDefault(Qualify(parent, name["$parent.".Length..]));
            }
            (bool Ok, TemplateField? Def) At(string? name)
            {
                var (ok, def, _) = targetField(name, source);
                return (ok, def);
            }
            bool Same(TemplateField? left, TemplateField right) =>
                left is null || left.Type == right.Type && (right.Type != FieldType.Reference || TargetOf(left, source) == TargetOf(right, module));

            foreach (var item in ConfigArray(lookup, "match")?.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.Object) ?? [])
            {
                var name = ConfigString(item, "field");
                var (ok, def) = At(name);
                var eq = ConfigString(item, "eq");
                var matched = ok && eq switch
                {
                    null => true,
                    LookupMatchItem.Self => def is null || TargetOf(def, source) == module,
                    _ => Own(eq) is { } right && Same(def, right)
                };
                // 格式 37：下拉常數寫選項代號，要是那個欄位的選項
                if (matched && def is { Type: FieldType.Enum } && item.TryGetProperty("const", out var constant)
                    && (constant.ValueKind != JsonValueKind.String || def.Options?.Any(o => o.Code == constant.GetString()) != true))
                    matched = false;
                if (!matched) BadMatch(name);
            }
            if (ConfigObject(lookup, "date") is { } date)
            {
                var (ok, def) = At(ConfigString(date, "field"));
                if (!ok || def is not null && def.Type != FieldType.Date || Own(ConfigString(date, "onOrBefore"))?.Type != FieldType.Date)
                    BadMatch(ConfigString(date, "field"));
            }
            if (ConfigString(lookup, "activeField") is { } active) CheckActive(active);
            if (ConfigString(lookup, "value") == LookupConfig.SelfValue)
            {
                // 格式 37（C-01 擴充）：取查到的那一筆本身，本欄位要是指向查表模組的參照
                if (field.Type != FieldType.Reference || TargetOf(field, module) != source)
                    errors.Add($"{at}: 查表取值欄位「{LookupConfig.SelfValue}」的型別和本欄位不同");
            }
            else if (ConfigString(lookup, "value") is { } value)
            {
                var (ok, def) = At(value);
                if (!ok || !Same(def, field)) errors.Add($"{at}: 查表取值欄位「{value}」的型別和本欄位不同");
            }
            var candidate = ConfigString(lookup, "candidates") is { } candidates ? At(candidates) : default;
            if (ConfigString(lookup, "candidates") is { } listed
                && (!candidate.Ok || field.Type != FieldType.Reference
                    || candidate.Def is { } c1 && (c1.Type != FieldType.Reference || TargetOf(c1, source) != TargetOf(field, module))))
                errors.Add($"{at}: 查表候選「{listed}」必須是參照本欄位目標模組的參照欄位");
            if (ConfigObject(lookup, "baseline") is { } baseline && ConfigString(baseline, "field") is { } baseName)
            {
                var ok = ConfigString(baseline, "on") is not { } on || Own(on) is not null;
                TemplateField? baseDef = null;
                var baseOwner = module;
                if (ConfigString(baseline, "ref") is { } refName)
                {
                    if (TargetOf(Own(refName), module) is not { } target) ok = false;
                    else
                    {
                        var (found, def, _) = targetField(baseName, target);
                        ok &= found;
                        baseDef = def;
                        baseOwner = target;
                    }
                }
                else ok &= (baseDef = Own(baseName)) is not null;
                if (ok && candidate.Def is { } c && baseDef is not null)
                    ok = c.Type == baseDef.Type && (c.Type != FieldType.Reference || TargetOf(c, source) == TargetOf(baseDef, baseOwner));
                if (!ok) errors.Add($"{at}: 查表基準「{baseName}」必須是本模組欄位或本模組參照欄位指向的欄位，且型別和候選相同");
            }
        }
    }
}
