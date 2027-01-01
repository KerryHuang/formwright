using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.ConversionService;

/// <summary>
/// 來源明細列還能轉多少的共用判定：已轉量（帳本）加 fulfills 佔量、上限含允許超轉。
/// 轉換執行、記錄的轉換狀況、轉換視窗要補的欄位（inputs）、挑選清單的 remainingOnly 都走這裡，判定只有一份。
/// </summary>
public static class ConversionRemaining
{
    /// <summary>每個來源明細列已轉量（含 fulfills 佔量，s2e §4.5）；fulfills 依賴失效時回 Broken（呼叫端 fail closed）。</summary>
    public static async Task<(Dictionary<long, decimal> Converted, TraceService.TraceBroken? Broken)> ConvertedAsync(
        ConversionLedger ledger, TraceService.FulfillsOffset fulfills, Conversion conversion, Module target, Module targetLine,
        long sourceId, IReadOnlyCollection<long> lineIds, CancellationToken ct)
    {
        var converted = await ledger.ConvertedAsync(conversion, target, targetLine, sourceId, ct);
        return await WithOffsetsAsync(converted, fulfills, conversion, lineIds, ct);
    }

    private static async Task<(Dictionary<long, decimal> Converted, TraceService.TraceBroken? Broken)> WithOffsetsAsync(
        Dictionary<long, decimal> converted, TraceService.FulfillsOffset fulfills, Conversion conversion, IReadOnlyCollection<long> lineIds, CancellationToken ct)
    {
        var (offsets, broken) = await fulfills.CurrentAsync(conversion, lineIds, ct);
        if (broken is not null) return (converted, broken);
        foreach (var (id, qty) in offsets ?? []) converted[id] = converted.GetValueOrDefault(id) + qty;
        return (converted, null);
    }

    /// <summary>
    /// 挑選清單「已無可轉量的列不列出」（#531）：<paramref name="conversions"/> 是以該挑選欄位當追溯欄位的明細轉換，回傳全部轉換都沒有可轉量
    /// （上限 − 已轉 ≤ 0，和轉換同一份計算）的來源列。判斷不了時回空集合（不過濾）：佔量的任一來源讀者看不到
    /// （<see cref="ConversionSourcesVisibility"/>；否則「哪幾列不見了」透露隱藏值或別人的單據）、轉換的模組或欄位找不到、fulfills 依賴失效。
    /// 只影響清單，存檔檢查照舊。
    /// </summary>
    public static async Task<HashSet<long>> ExhaustedAsync(
        ConversionLedger ledger, TraceService.FulfillsOffset fulfills, ConversionSourcesVisibility visibility, IModuleRepository modules,
        IReadOnlyList<Conversion> conversions, Module targetLine, Module sourceLine, EffectivePermissions sourcePerms,
        IReadOnlyDictionary<long, IReadOnlyDictionary<string, JsonElement?>> lines, CancellationToken ct)
    {
        var exhausted = lines.Keys.ToHashSet();
        foreach (var conversion in conversions)
        {
            var cfg = conversion.Definition.Lines!;
            if (sourceLine.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == cfg.Quantity.From && f.Status == FieldStatus.Active) is not { } qtyField
                || !sourcePerms.CanSee(qtyField) || !TolerancePercent.VisibleTo(qtyField, sourceLine, sourcePerms)
                || await modules.GetByIdAsync(conversion.TargetModuleId, includeChildren: true, ct) is not { } target
                || !await visibility.AllVisibleAsync(conversion, targetLine, sourceLine, sourcePerms, ct)) return [];
            var ids = lines.Keys.ToList();
            var (converted, broken) = await WithOffsetsAsync(
                await ledger.ConvertedForLinesAsync(conversion, target, targetLine, ids, ct), fulfills, conversion, ids, ct);
            if (broken is not null) return [];
            exhausted.RemoveWhere(id => Limit(qtyField, lines[id], cfg) - converted.GetValueOrDefault(id) > 0);
        }
        return conversions.Count == 0 ? [] : exhausted;
    }

    /// <summary>一列可轉的上限（含允許超轉，超轉容許設計 D-02）；可轉量 ＝ 上限 − 已轉。</summary>
    public static decimal Limit(Field qtyField, IReadOnlyDictionary<string, JsonElement?> lineValues, ConversionLines cfg) =>
        ConversionTolerance.Limit(ConversionLedger.NumberOf(lineValues, qtyField.Key) ?? 0, TolerancePercent.Of(qtyField, lineValues, cfg.TolerancePercent));
}
