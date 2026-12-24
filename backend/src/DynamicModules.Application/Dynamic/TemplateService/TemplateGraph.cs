using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.TemplateService;

/// <summary>
/// 範本內欄位的依賴、鎖定與計算順序；欄位一律用限定名 &lt;模組代號&gt;.&lt;欄位代號&gt;。
/// 只收解析得到的引用；引用不存在由 TemplateValidator 回報。
/// </summary>
public sealed partial class TemplateGraph
{
    private readonly Dictionary<string, List<string>> _dependsOn;
    private readonly HashSet<string> _locked;
    private readonly List<string> _computedOrder;

    private TemplateGraph(Dictionary<string, List<string>> dependsOn, HashSet<string> locked, List<string> computedOrder, bool hasCycle)
    {
        _dependsOn = dependsOn;
        _locked = locked;
        _computedOrder = computedOrder;
        HasCycle = hasCycle;
    }

    /// <summary>計算欄位（formula、rollup）之間有循環依賴；循環上的欄位不會出現在 ComputedOrder。</summary>
    public bool HasCycle { get; }

    /// <summary>公式引用的欄位；彙總的來源參照、彙總對象與條件欄位；parentDefaultField 的表頭欄位。依首次出現排序。</summary>
    public IReadOnlyList<string> DependsOn(string qualifiedField) =>
        _dependsOn.TryGetValue(qualifiedField, out var deps) ? deps : [];

    /// <summary>不能在「從範本建立」時取消勾選：各模組的標題欄位、relation = detail 的參照欄位。</summary>
    public bool IsLocked(string qualifiedField) => _locked.Contains(qualifiedField);

    /// <summary>計算欄位依依賴拓撲排序（被依賴者在前），同層照宣告順序。</summary>
    public IReadOnlyList<string> ComputedOrder() => _computedOrder;

    public static TemplateGraph Build(TemplatePackage package)
    {
        var fields = AllFields(package);
        var parents = TemplateInstantiator.DetailParentsOf(package);
        var dependsOn = new Dictionary<string, List<string>>();
        var locked = new HashSet<string>();

        foreach (var module in package.Modules)
        {
            if (module.TitleField is not null) locked.Add(Qualify(module.Code, module.TitleField));
            foreach (var code in Domain.Modules.TitleTemplate.Tokens(module.TitleTemplate)) locked.Add(Qualify(module.Code, code));
            // 資料範圍依據的欄位不能排除：排除了主體就落回建立者，範圍跟套件宣告的不同
            foreach (var code in new[] { module.Subject?.Person, module.Subject?.Department }.OfType<string>()) locked.Add(Qualify(module.Code, code));
            foreach (var field in module.Blocks.SelectMany(b => b.Fields))
            {
                var name = Qualify(module.Code, field.Code);
                if (IsDetailReference(field)) locked.Add(name);
                // 參照目標狀態守衛的狀態欄位不能取消勾選（取消會讓守衛失效，放寬控管）
                foreach (var (guard, _) in RefGuardsOf(field.Config))
                    if (ConfigString(guard, "field") is { } guardField) locked.Add(guardField);
                var deps = new List<string>();
                void Add(string q) { if (fields.ContainsKey(q) && !deps.Contains(q)) deps.Add(q); }

                if (FormulaOf(field) is { } formula)
                {
                    foreach (var code in FormulaCodes(formula)) Add(Qualify(module.Code, code));
                    // 明細公式引用表頭（s3c K-03）：表頭欄位先建
                    if (parents.TryGetValue(module.Code, out var parentCode))
                        foreach (var code in ParentFormulaCodes(formula)) Add(Qualify(parentCode, code));
                }

                if (RollupOf(field) is { } rollup)
                {
                    var source = ConfigString(rollup, "sourceField");
                    if (source is not null) Add(source);
                    if (ConfigString(rollup, "aggregateField") is { } aggregate) Add(aggregate);
                    if (SplitQualified(source) is { } src && ConfigObject(rollup, "condition") is { } condition)
                        foreach (var leaf in ConditionLeaves(condition))
                        {
                            if (LeafField(leaf) is { } f) Add(Qualify(src.Module, f));
                            if (LeafFieldRef(leaf) is { } r) Add(Qualify(src.Module, r));
                        }
                }

                if (ConfigString(field.Config, "parentDefaultField") is { } parent) Add(parent);
                // 容許比例欄位與帶值鏈（s2f §8）：同模組的比例欄位、鏈上的本模組參照與來源欄位（$parent 的表頭欄位由明細的 detail 參照帶著）
                if (ConfigString(field.Config, "toleranceField") is { } tolerance) Add(Qualify(module.Code, tolerance));
                if (ConfigString(field.Config, "perUnitOf") is { } unit) Add(Qualify(module.Code, unit));
                if (ConfigObject(field.Config, "fromUser") is { } fromUser && ConfigString(fromUser, "field") is { } basis) Add(Qualify(module.Code, basis));
                if (ConfigArray(field.Config, "derive") is { } derive)
                    foreach (var map in derive.EnumerateArray().Where(x => x.ValueKind == System.Text.Json.JsonValueKind.Object))
                    {
                        if (ConfigString(map, "from") is { } from) Add(from);
                        if (ConfigString(map, "to") is { } to) Add(to);
                    }
                if (ConfigArray(field.Config, "defaultChain") is { } chain)
                    foreach (var link in chain.EnumerateArray().Where(l => l.ValueKind == System.Text.Json.JsonValueKind.Object))
                    {
                        if (ConfigString(link, "ref") is { } chainRef && !chainRef.StartsWith("$parent.", StringComparison.Ordinal)) Add(Qualify(module.Code, chainRef));
                        if (ConfigString(link, "field") is { } chainField) Add(chainField);
                        if (ConfigObject(link, "lookup") is { } chainTable)
                            foreach (var linked in LookupReferences(module.Code, chainTable)) Add(linked);
                    }
                if (ConfigObject(field.Config, "lookup") is { } table)
                    foreach (var referenced in LookupReferences(module.Code, table).Where(n => n != Qualify(module.Code, field.Code))) Add(referenced);
                if (ConfigObject(field.Config, "scaleFrom") is { } scale && ConfigString(scale, "field") is { } scaleField)
                {
                    if (ConfigArray(scale, "via") is { } via)
                    {
                        var hops = via.EnumerateArray().Where(v => v.ValueKind == System.Text.Json.JsonValueKind.String).Select(v => v.GetString()!).ToList();
                        for (var i = 0; i < hops.Count; i++) Add(i == 0 ? Qualify(module.Code, hops[i]) : hops[i]);
                        Add(scaleField);
                    }
                    else if (!scaleField.StartsWith('$')) Add(Qualify(module.Code, scaleField));
                }
                if (ConfigObject(field.Config, "parentFilter") is { } filter)
                {
                    if (ConfigString(filter, "sourceField") is { } filterSource) Add(filterSource);
                    if (ConfigString(filter, "targetField") is { } filterTarget) Add(filterTarget);
                }
                if (!dependsOn.ContainsKey(name)) dependsOn[name] = deps;
            }
        }

        var (order, hasCycle) = TopologicalOrder(fields, dependsOn);
        return new TemplateGraph(dependsOn, locked, order, hasCycle);
    }

    private static (List<string>, bool) TopologicalOrder(
        Dictionary<string, TemplateField> fields, Dictionary<string, List<string>> dependsOn)
    {
        var computed = fields.Where(kv => kv.Value.Type is FieldType.Formula or FieldType.Rollup).Select(kv => kv.Key).ToList();
        var computedSet = computed.ToHashSet();
        var pending = computed.ToDictionary(c => c, c => DependsOnOf(c).Count(computedSet.Contains));
        var order = new List<string>();
        var progress = true;
        while (progress)
        {
            progress = false;
            foreach (var name in computed)
            {
                if (pending[name] != 0) continue;
                order.Add(name);
                pending[name] = -1;
                foreach (var other in computed)
                    if (pending[other] > 0) pending[other] -= DependsOnOf(other).Count(d => d == name);
                progress = true;
                break; // 每次從頭找，讓同層維持宣告順序
            }
        }
        return (order, order.Count != computed.Count);

        List<string> DependsOnOf(string name) => dependsOn.GetValueOrDefault(name) ?? [];
    }

    /// <summary>查表設定引用到的欄位限定名；$parent 的表頭欄位由明細的 detail 參照帶著，不列。</summary>
    private static IEnumerable<string> LookupReferences(string module, System.Text.Json.JsonElement lookup)
    {
        string? Own(string? code) => code is null || code.StartsWith('$') ? null : Qualify(module, code);
        // value "$id"（s4p2 C-01）取查到的記錄本身，不是欄位引用
        var value = ConfigString(lookup, "value");
        var names = new List<string?> { value == Domain.ValueObjects.LookupConfig.SelfValue ? null : value, ConfigString(lookup, "candidates"), ConfigString(lookup, "activeField") };
        if (ConfigArray(lookup, "match") is { } match)
            foreach (var item in match.EnumerateArray().Where(i => i.ValueKind == System.Text.Json.JsonValueKind.Object))
                names.AddRange([ConfigString(item, "field"), Own(ConfigString(item, "eq"))]);
        if (ConfigObject(lookup, "date") is { } date) names.AddRange([ConfigString(date, "field"), Own(ConfigString(date, "onOrBefore"))]);
        if (ConfigObject(lookup, "baseline") is { } baseline)
        {
            var refCode = ConfigString(baseline, "ref");
            names.AddRange([Own(refCode), refCode is null ? Own(ConfigString(baseline, "field")) : ConfigString(baseline, "field"), Own(ConfigString(baseline, "on"))]);
        }
        return names.OfType<string>();
    }

    internal static string Qualify(string? module, string? field) => $"{module}.{field}";

    internal static (string Module, string Field)? SplitQualified(string? qualified)
    {
        var dot = qualified?.IndexOf('.') ?? -1;
        return dot <= 0 || dot == qualified!.Length - 1 ? null : (qualified[..dot], qualified[(dot + 1)..]);
    }

    /// <summary>限定名對欄位；代號重複時以第一個為準（重複由 TemplateValidator 回報）。</summary>
    internal static Dictionary<string, TemplateField> AllFields(TemplatePackage package)
    {
        var fields = new Dictionary<string, TemplateField>();
        foreach (var module in package.Modules)
            foreach (var field in module.Blocks.SelectMany(b => b.Fields))
                fields.TryAdd(Qualify(module.Code, field.Code), field);
        return fields;
    }

    internal static bool IsDetailReference(TemplateField field) =>
        field.Type == FieldType.Reference && RelationOf(field.Config) == ReferenceRelation.Detail;

    /// <summary>追溯參照：明細追溯（pb1 設計 D-17，config.relation = lineTrace）或表頭追溯（s3c K-04，headerTrace）。</summary>
    internal static bool IsLineTraceReference(TemplateField field) =>
        field.Type == FieldType.Reference && ReferenceRelations.IsTrace(RelationOf(field.Config));

    /// <summary>config.relation 照安裝時反序列化的同一套解析（不分大小寫，<see cref="ReferenceRelationConverter.TryParse"/>）；沒有或解析不了回 null。</summary>
    internal static ReferenceRelation? RelationOf(JsonElement config) =>
        ReferenceRelationConverter.TryParse(ConfigString(config, "relation"), out var r) ? r : null;

    // 範本裡「引用」的唯一定義：TemplateValidator、TemplateInstantiator 都用這裡的，不各自判斷。

    /// <summary>下拉欄位值裡的 opt_&lt;選項代號&gt;（只對 enum、multienum 的值才算選項引用）。</summary>
    [GeneratedRegex(@"^opt_([a-z][a-z0-9_-]*)$")]
    internal static partial Regex OptionReference();

    /// <summary>公式引用的同模組欄位代號；<c>$parent.x</c>（表頭欄位，s3c K-03）另由 <see cref="ParentFormulaCodes"/> 取。</summary>
    internal static IEnumerable<string> FormulaCodes(string formula) =>
        Domain.Formulas.FormulaReferences.Tokens(formula).Where(t => !Domain.Formulas.FormulaReferences.IsParent(t));

    /// <summary>公式以 <c>{$parent.x}</c> 引用的表頭欄位代號 x（s3c K-03）。</summary>
    internal static IEnumerable<string> ParentFormulaCodes(string formula) =>
        Domain.Formulas.FormulaReferences.Tokens(formula).Where(Domain.Formulas.FormulaReferences.IsParent)
            .Select(t => t[Domain.Formulas.FormulaReferences.ParentPrefix.Length..]);

    /// <summary>只有公式欄位的 formula 是引用；其他型別帶 formula 由 TemplateValidator 擋下。</summary>
    internal static string? FormulaOf(TemplateField field) =>
        field.Type == FieldType.Formula ? ConfigString(field.Config, "formula") : null;

    /// <summary>只有彙總欄位的 rollup 是引用；其他型別帶 rollup 由 TemplateValidator 擋下。</summary>
    internal static JsonElement? RollupOf(TemplateField field) =>
        field.Type == FieldType.Rollup ? ConfigObject(field.Config, "rollup") : null;

    internal static bool IsOptionField(TemplateField field) => field.Type is FieldType.Enum or FieldType.MultiEnum;

    internal static string? ConfigString(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    /// <summary>欄位 config 的 refGuard：物件是一個條件，陣列是全部成立的多個條件（格式 23）；Suffix 是錯誤訊息用的 [i]。不是物件的陣列項不回傳（形狀由套件驗證報錯）。</summary>
    public static IEnumerable<(JsonElement Guard, string Suffix)> RefGuardsOf(JsonElement config) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty("refGuard", out var guard) ? RefGuardConditions(guard) : [];

    public static IEnumerable<(JsonElement Guard, string Suffix)> RefGuardConditions(JsonElement guard)
    {
        if (guard.ValueKind == JsonValueKind.Object) yield return (guard, "");
        else if (guard.ValueKind == JsonValueKind.Array)
        {
            var i = 0;
            foreach (var item in guard.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object) yield return (item, $"[{i}]");
                i++;
            }
        }
    }

    internal static JsonElement? ConfigObject(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object
            ? v
            : null;

    internal static JsonElement? ConfigArray(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v
            : null;

    /// <summary>遞迴走 all／any 群組，回傳所有葉節點（非群組的物件）。</summary>
    internal static IEnumerable<JsonElement> ConditionLeaves(JsonElement condition)
    {
        if (condition.ValueKind != JsonValueKind.Object) yield break;
        var props = condition.EnumerateObject().ToList();
        if (props.Count == 1 && props[0].Name is "all" or "any")
        {
            if (props[0].Value.ValueKind != JsonValueKind.Array) yield break;
            foreach (var child in props[0].Value.EnumerateArray())
                foreach (var leaf in ConditionLeaves(child)) yield return leaf;
            yield break;
        }
        yield return condition;
    }

    internal static string? LeafField(JsonElement leaf) => ConfigString(leaf, "field");

    /// <summary>條件裡沒有寫模組的 field、fieldRef 補成 <paramref name="module"/> 的限定名，其餘原樣；驗證與開啟時的換算共用。</summary>
    internal static JsonElement QualifyCondition(JsonElement condition, string module)
    {
        JsonNode? Walk(JsonNode? node) => node switch
        {
            JsonArray array => new JsonArray(array.Select(Walk).ToArray()),
            JsonObject obj => new JsonObject(obj.Select(p => KeyValuePair.Create(p.Key,
                p.Key is "field" or "fieldRef" && p.Value is JsonValue v && v.TryGetValue<string>(out var name) && !name.Contains('.')
                    ? JsonValue.Create(Qualify(module, name)) : Walk(p.Value)))),
            _ => node?.DeepClone()
        };
        return JsonSerializer.SerializeToElement(Walk(JsonNode.Parse(condition.GetRawText())));
    }

    internal static string? LeafFieldRef(JsonElement leaf) =>
        ConfigObject(leaf, "value") is { } value ? ConfigString(value, "fieldRef") : null;
}
