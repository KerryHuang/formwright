using System.Text.Json;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Views;
using static DynamicModules.Application.Dynamic.TemplateService.TemplateGraph;

namespace DynamicModules.Application.Dynamic.TemplateService;

// 檢視的顯示方式與看板設定（階段 5 設計 §6.6）：規則同檢視 CRUD 的 BoardRules，欄位用代號。
public static partial class TemplateValidator
{
    /// <summary>display 省略或 list 時不能帶 board；board 時 board 必填、columns 要空；calendar 等 v2 的值一律拒收。</summary>
    private static void ValidateViewDisplay(TemplateView v, string at, Dictionary<string, TemplateField> fields, List<string> errors)
    {
        var display = v.Display ?? ViewDisplay.List;
        if (display == ViewDisplay.List)
        {
            if (v.Board is not null) errors.Add($"{at}是清單檢視，不能帶 board");
            return;
        }
        if (display != ViewDisplay.Board) { errors.Add($"{at}的 display 只能是 list 或 board"); return; }
        if (v.Columns.Count > 0) errors.Add($"{at}是看板檢視，columns 要是空陣列");
        if (v.Board is not { } b) { errors.Add($"{at}是看板檢視，要有 board 設定"); return; }

        if (b.GroupBy is null || !fields.TryGetValue(b.GroupBy, out var g) || !CanGroupBy(g))
            errors.Add($"{at}的分欄欄位 {b.GroupBy} 要是參照欄位，或已開啟篩選或排序的單選、使用者欄位");
        var cards = b.CardFields ?? [];
        if (cards.Count > RecordBoardConfig.MaxCardFields) errors.Add($"{at}的卡片欄位最多 {RecordBoardConfig.MaxCardFields} 個");
        if (cards.Distinct(StringComparer.Ordinal).Count() != cards.Count) errors.Add($"{at}的卡片欄位不能重複");
        foreach (var c in cards.Where(c => c is null || !fields.TryGetValue(c, out var f) || f.Active == false))
            errors.Add($"{at}的卡片欄位 {c} 不存在");
        if (b.ColorBy is { } color && (!fields.TryGetValue(color, out var cf) || cf.Type != FieldType.Enum || cf.Active == false))
            errors.Add($"{at}的顏色欄位 {color} 要是單選欄位");
        if (b.ColumnOrder is { } order && !RecordBoardConfig.ColumnOrders.Contains(order))
            errors.Add($"{at}的 columnOrder 只能是 count 或 title");
    }

    /// <summary>
    /// 檢視篩選建立時用清單篩選解析（<c>ViewRules</c>，<c>ConditionUsage.ListFilter</c>）：欄位要開可篩選、型別要支援篩選（#566）。
    /// 規則與彙總條件用 <c>ConditionUsage.Rule</c>，不看這兩項，所以只有這裡檢查。欄位不存在的由 <see cref="ValidateCondition"/> 報。
    /// </summary>
    private static void ValidateViewFilterFields(
        JsonElement filter, Dictionary<string, TemplateField> fields, string at, List<string> errors)
    {
        if (filter.ValueKind != JsonValueKind.Object) return;
        foreach (var code in ConditionLeaves(filter).Select(LeafField).Distinct())
        {
            if (code is null || !fields.TryGetValue(code, out var f)) continue;
            if (!FieldTypeCapabilities.SupportsFilter(f.Type)) errors.Add($"{at}引用的欄位 {code} 型別不支援篩選");
            else if (!Flag(f.Config, "isFilterable")) errors.Add($"{at}引用的欄位 {code} 沒有開啟可篩選");
        }
    }

    /// <summary>同 BoardRules.CanGroupBy：分欄靠索引，單選、使用者要開篩選或排序，參照欄一律有索引。</summary>
    private static bool CanGroupBy(TemplateField f) =>
        f.Active != false && f.Type switch
        {
            FieldType.Reference => f.Config.ValueKind == JsonValueKind.Object && f.Config.TryGetProperty("refTarget", out _),
            FieldType.Enum or FieldType.User => Flag(f.Config, "isFilterable") || Flag(f.Config, "isSortable"),
            _ => false
        };

    private static bool Flag(JsonElement config, string name) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}
