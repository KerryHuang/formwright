using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.ConversionService;

/// <summary>
/// 來源明細列還能轉多少的共用判定：已轉量（帳本）加 fulfills 佔量、上限含允許超轉。
/// 轉換執行、記錄的轉換狀況、轉換視窗要補的欄位（inputs）都走這裡，判定只有一份。
/// </summary>
public static class ConversionRemaining
{
    /// <summary>每個來源明細列已轉量（含 fulfills 佔量，s2e §4.5）；fulfills 依賴失效時回 Broken（呼叫端 fail closed）。</summary>
    public static async Task<(Dictionary<long, decimal> Converted, MessageRef? Broken)> ConvertedAsync(
        ConversionLedger ledger, TraceService.FulfillsOffset fulfills, Conversion conversion, Module target, Module targetLine,
        long sourceId, IReadOnlyCollection<long> lineIds, CancellationToken ct)
    {
        var converted = await ledger.ConvertedAsync(conversion, target, targetLine, sourceId, ct);
        var (offsets, broken) = await fulfills.CurrentAsync(conversion, lineIds, ct);
        if (broken is not null) return (converted, broken);
        foreach (var (id, qty) in offsets ?? []) converted[id] = converted.GetValueOrDefault(id) + qty;
        return (converted, null);
    }

    /// <summary>一列可轉的上限（含允許超轉，超轉容許設計 D-02）；可轉量 ＝ 上限 − 已轉。</summary>
    public static decimal Limit(Field qtyField, IReadOnlyDictionary<string, JsonElement?> lineValues, ConversionLines cfg) =>
        ConversionTolerance.Limit(ConversionLedger.NumberOf(lineValues, qtyField.Key) ?? 0, TolerancePercent.Of(qtyField, lineValues, cfg.TolerancePercent));
}
