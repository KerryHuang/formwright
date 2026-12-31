using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Formulas;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.AppService.Integrations;

/// <summary>
/// 欄位設定裡引用的欄位 id（#575、#598）：公式只看 <c>{id}</c>（<see cref="FormulaReferences"/>），其他只看存欄位 id 的屬性。
/// 長度、小數位數、公式裡的常數、選項 id 剛好等於某個欄位 id 時不是引用。事件用 <see cref="EventService.EffectReferences"/>。
/// </summary>
public static class WiredFieldIds
{
    public static HashSet<long> Of(FieldConfig config)
    {
        var ids = new HashSet<long>();
        Map(JsonSerializer.SerializeToNode(config), "", id => { ids.Add(id); return id; });
        return ids;
    }

    /// <summary>引用換成 0 之後的樣子（比較引用以外的內容），與依序出現的引用。</summary>
    public static (string Shape, List<long> Ids) Split(string property, JsonNode? value)
    {
        var ids = new List<long>();
        return (Map(value, property, id => { ids.Add(id); return 0; })?.ToJsonString() ?? "", ids);
    }

    /// <summary>存欄位 id 的屬性：設定的 …FieldId(s)、帶值對照的 From／To、逐層參照的 Via，與條件的 field／fieldRef。</summary>
    private static bool HoldsFieldId(string property) =>
        property.EndsWith("FieldId", StringComparison.Ordinal) || property.EndsWith("FieldIds", StringComparison.Ordinal)
        || property is "From" or "To" or "Via" or "field" or "fieldRef";

    private static JsonNode? Map(JsonNode? node, string property, Func<long, long> map)
    {
        switch (node)
        {
            case JsonObject o:
                return new JsonObject(o.Select(p => KeyValuePair.Create(p.Key, Map(p.Value, p.Key, map))));
            case JsonArray a:
                return new JsonArray(a.Select(x => Map(x, property, map)).ToArray());
            case JsonValue v when HoldsFieldId(property) && v.TryGetValue<long>(out var id) && id > 0:   // 0 是「記錄本身」，不是欄位
                return JsonValue.Create(map(id));
            case JsonValue v when property == nameof(FieldConfig.Formula) && v.TryGetValue<string>(out var text):
                string Id(long id) => map(id).ToString(CultureInfo.InvariantCulture);
                return JsonValue.Create(FormulaReferences.Replace(text, t => FormulaReferences.ParentIdOf(t) is { } parent ? FormulaReferences.ParentPrefix + Id(parent)
                    : FormulaReferences.IsId(t) ? Id(long.Parse(t, CultureInfo.InvariantCulture)) : null));
            default:
                return node?.DeepClone();
        }
    }
}
