using System.Text.Json;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;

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
    /// 讀者看不看得到這個數量欄位的明細容許比例欄位（#525）：沒有宣告 toleranceField 算看得到；宣告了但欄位不在明細模組或讀者看不到時 false。
    /// 看不到時上限與比例都是由隱藏值算出：可以轉、照真實上限檢查，但對讀者不回比例與上限（vg1 設計 §7.2）。
    /// </summary>
    public static bool VisibleTo(Field qtyField, Module lineModule, Common.Security.EffectivePermissions perms) =>
        qtyField.Config.ToleranceFieldId is not { } id
        || lineModule.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == id) is { Status: FieldStatus.Active } field && perms.CanSee(field);

    /// <summary>
    /// 由數量與有效容許比例推得的數字（上限、比例）的原料欄位，給 <see cref="Common.Visibility.VisibleRecord.Disclose"/> 用。
    /// 宣告了比例欄位但模組裡找不到時，以它的 Id 佔位：讀者一定看不到，結果就是隱藏。
    /// </summary>
    public static Field[] DependsOn(Field qtyField, Module lineModule) =>
        qtyField.Config.ToleranceFieldId is not { } id ? [qtyField]
            : [qtyField, lineModule.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == id) ?? new Field { Id = id }];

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
