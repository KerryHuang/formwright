using System.Text.Json;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.ConversionService;

/// <summary>
/// 一列的有效容許比例（s2f 設計 §8.2）：數量欄位宣告了 toleranceField 而且這一列有值就用它；空白退回轉換的允許超轉比例。
/// 轉換守衛、履約守衛、轉換剩餘量與轉換清單都只呼叫這裡，不各自讀。
/// </summary>
public static class TolerancePercent
{
    public static decimal? Of(Field qtyField, IReadOnlyDictionary<string, JsonElement?> lineValues, decimal? fallback) =>
        qtyField.Config.ToleranceFieldId is { } id && ConversionLedger.NumberOf(lineValues, $"f_{id}") is { } percent ? percent : fallback;

    /// <summary>
    /// 明細容許比例空白時的退回值（前端預覽用）：以 qtyField 為來源數量的轉換、與 fulfills 指向「max 是 qtyField 的履約欄位」的轉換，
    /// 取最大的允許超轉比例；都沒有是 0。
    /// </summary>
    public static decimal FallbackOf(IEnumerable<Conversion> conversions, Module lineModule, Field qtyField)
    {
        var fulfilled = lineModule.Blocks.SelectMany(b => b.Fields)
            .Where(f => f.Config.TraceTotal?.MaxFieldId == qtyField.Id).Select(f => f.Id).ToHashSet();
        return conversions.Select(c => c.Definition.Lines)
            .Where(l => l is not null && (l.SourceModuleKey == lineModule.Key && l.Quantity.From == qtyField.Id
                                          || l.FulfillsFieldId is { } fid && fulfilled.Contains(fid)))
            .Select(l => l!.TolerancePercent ?? 0).DefaultIfEmpty(0).Max();
    }
}
