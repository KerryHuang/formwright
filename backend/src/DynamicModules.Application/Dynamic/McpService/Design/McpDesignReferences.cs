using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DynamicModules.Application.Dynamic.RuleService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.Rules;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.McpService.Design;

/// <summary>
/// 設計設定引用的欄位 id（mcp3 設計 §7.3 (2)；安全，寫死）。只看「新建或變更了的設定」：欄位設定逐個頂層屬性比對，變了的屬性才收它引用的欄位；
/// 規則、檢視、報表比對既有的版本。收的範圍從寬（從嚴擋）：設定裡名稱以 <c>fieldId</c>／<c>fieldIds</c> 結尾的值、帶值與衍生對應的
/// <c>from</c>／<c>to</c>、條件的 <c>field</c>／<c>fieldRef</c>、<c>via</c> 陣列，加上公式文字的 <c>{id}</c>。
/// </summary>
public static partial class McpDesignReferences
{
    private static readonly JsonSerializerOptions Json = McpDesignArgs.Strict;

    /// <summary>
    /// 欄位設定裡變了的頂層屬性（新增欄位時 <paramref name="old"/> 是 null，全部都算）→ 屬性名稱與它引用的欄位；沒有引用的屬性不列。
    /// </summary>
    public static IReadOnlyList<(string Property, HashSet<long> FieldIds)> ChangedConfigRefs(FieldConfig? old, FieldConfig next)
    {
        var before = old is null ? new JsonObject() : JsonSerializer.SerializeToNode(old, Json)!.AsObject();
        var after = JsonSerializer.SerializeToNode(next, Json)!.AsObject();
        var result = new List<(string, HashSet<long>)>();
        foreach (var (name, value) in after.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (value is null || JsonNode.DeepEquals(value, before[name])) continue;
            var ids = new HashSet<long>();
            if (name == "formula") ids.UnionWith(FormulaRefs(value.GetValue<string>()));
            else Collect(value, name, ids);
            if (ids.Count > 0) result.Add((name, ids));
        }
        return result;
    }

    /// <summary>
    /// 規則引用的欄位：條件（含 fieldRef）與目標照規則引擎的實際作用範圍展開（codex 審查 R4）：<c>field:</c> 是那個欄位，
    /// <c>block:</c> 是區塊內所有欄位，<c>*</c> 是模組所有欄位。從嚴：停用的欄位也算（它隨時可能重新啟用）。
    /// </summary>
    public static HashSet<long> RuleRefs(RuleInput rule, Module module)
    {
        var ids = RuleReferences.ConditionFieldIdsOf(rule.Condition);
        foreach (var t in rule.Targets ?? [])
        {
            if (!RuleTarget.TryParse(t, out var target)) continue;
            switch (target)
            {
                case FieldTarget f: ids.Add(f.FieldId); break;
                case BlockTarget b: ids.UnionWith(module.Blocks.Where(x => x.Id == b.BlockId).SelectMany(x => x.Fields).Select(f => f.Id)); break;
                case RecordTarget: ids.UnionWith(module.Blocks.SelectMany(x => x.Fields).Select(f => f.Id)); break;
            }
        }
        return ids;
    }

    /// <summary>和既有某條規則（種類、條件、目標）完全相同：沒有變更引用，不檢查。</summary>
    public static bool SameAsExisting(RuleInput rule, IEnumerable<Rule> existing) =>
        existing.Any(r => r.Kind == rule.Kind && r.Condition.GetRawText() == rule.Condition.GetRawText()
            && r.Targets.SequenceEqual(rule.Targets ?? [], StringComparer.Ordinal));

    /// <summary>標題欄位與標題樣板引用的欄位。</summary>
    public static HashSet<long> TitleRefs(long? titleFieldId, string? template)
    {
        var ids = TitleTemplate.FieldIds(template).ToHashSet();
        if (titleFieldId is { } id) ids.Add(id);
        return ids;
    }

    /// <summary>檢視篩選條件引用的欄位。</summary>
    public static HashSet<long> FilterRefs(JsonElement? filter) =>
        filter is { ValueKind: JsonValueKind.Object } f ? RuleReferences.ConditionFieldIdsOf(f) : [];

    /// <summary>報表定義引用的欄位（欄位參照、經由欄位、明細連結欄位、條件）。</summary>
    public static HashSet<long> ReportRefs(JsonNode? definition)
    {
        var ids = new HashSet<long>();
        if (definition is not null) Collect(definition, "", ids);
        return ids;
    }

    private static IEnumerable<long> FormulaRefs(string? formula) =>
        FormulaRef().Matches(formula ?? "").Select(m => long.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));

    private static void Collect(JsonNode node, string name, HashSet<long> ids)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var (key, value) in o)
                    if (value is not null) Collect(value, key, ids);
                break;
            case JsonArray arr:
                var idArray = IsIdArrayName(name);
                foreach (var item in arr)
                {
                    if (item is null) continue;
                    if (idArray && item is JsonValue v && v.TryGetValue<long>(out var id)) ids.Add(id);
                    else Collect(item, name, ids);
                }
                break;
            case JsonValue value when IsIdName(name) && value.TryGetValue<long>(out var single):
                ids.Add(single);
                break;
        }
    }

    private static bool IsIdName(string name) =>
        name.EndsWith("fieldId", StringComparison.OrdinalIgnoreCase) || name is "from" or "to" or "field" or "fieldRef";

    private static bool IsIdArrayName(string name) =>
        name.EndsWith("fieldIds", StringComparison.OrdinalIgnoreCase) || name == "via";

    [GeneratedRegex(@"\{(\d+)\}")]
    private static partial Regex FormulaRef();
}

/// <summary>
/// 欄位是不是 AI 看不到的（mcp3 設計 §7.3 (2)、T-14）：依欄位所在模組算 <see cref="McpDesignAiMask"/>（標了「不提供給 AI」與依賴它的計算欄位），
/// 同一次請求內每個模組只算一次。找不到的欄位 id 不算看不到（引用本身由設計器 handler 驗證並拒絕）。
/// </summary>
public sealed class McpAiVisibility(IModuleRepository modules, McpDesignAiMask mask)
{
    private readonly Dictionary<long, IReadOnlySet<long>> _masks = new();

    public async Task<bool> AnyHiddenAsync(IEnumerable<long> fieldIds, CancellationToken ct)
    {
        foreach (var id in fieldIds.Distinct().Order())
        {
            if (await modules.GetByFieldIdAsync(id, ct) is not { } module) continue;
            if (!_masks.TryGetValue(module.Id, out var hidden)) _masks[module.Id] = hidden = await mask.ComputeAsync(module, ct);
            if (hidden.Contains(id)) return true;
        }
        return false;
    }
}
