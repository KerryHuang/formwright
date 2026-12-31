namespace DynamicModules.Domain.Plans;

/// <summary>核心認得的結果代碼（s4p 設計 §8.1）：畫面文字由套件把代碼對到自己的選項，核心只管代碼。</summary>
public static class PlanResults
{
    public const string Suggested = "suggested", NotNeeded = "notNeeded", Incomplete = "incomplete", NoUnit = "noUnit";
    /// <summary>說明代碼（不是結果，可以同時有好幾個）。</summary>
    public const string UnitInactive = "unitInactive", UnitScale = "unitScale";
    /// <summary>淨需求計畫才有的說明：要展開但沒有生效版本、缺料但需求都沒有日期、需求日已過、上層沒展開所以可能少算。</summary>
    public const string NoStructure = "noStructure", NoDate = "noDate", Overdue = "overdue", UpstreamIncomplete = "upstreamIncomplete";

    /// <summary>低於門檻補到門檻的計畫用得到的核心代碼；套件的 results 缺任何一個就整份拒絕。</summary>
    public static readonly IReadOnlyList<string> Outcomes = [Suggested, NotNeeded, Incomplete, NoUnit];
    public static readonly IReadOnlyList<string> Notes = [UnitInactive, UnitScale];
    /// <summary>淨需求計畫用得到的說明代碼。</summary>
    public static readonly IReadOnlyList<string> NetNotes = [UnitInactive, UnitScale, NoStructure, NoDate, Overdue, UpstreamIncomplete];
}

/// <summary>產出的數量：Quantity 是產出單位的數量；UseBase 表示改用基準單位；Note 是改用的原因。</summary>
public sealed record PlanQuantity(decimal Quantity, bool UseBase, string? Note);

/// <summary>計畫執行的計算（s4p 設計 §8.1、§8.4、§9.2），純函式。</summary>
public static class PlanMath
{
    /// <summary>數字欄位能精確存下來（有效數字在平台上限內）；加總過的數量可能超過。</summary>
    public static bool IsStorable(decimal value) => FieldTypes.Handlers.HandlerHelpers.IsExact(value);

    /// <summary>基準單位的建議量：有批量（大於 0）時是批量的最小整數倍，使供給加上它不低於門檻；沒有批量就補到剛好。供給已達門檻回 0。</summary>
    public static decimal Suggest(decimal threshold, decimal? lot, decimal supply)
    {
        var gap = threshold - supply;
        if (gap <= 0) return 0;
        return lot is { } size and > 0 ? decimal.Ceiling(gap / size) * size : gap;
    }

    /// <summary>無條件進位到指定小數位。</summary>
    public static decimal RoundUp(decimal value, int decimals)
    {
        var factor = 1m;
        for (var i = 0; i < decimals; i++) factor *= 10m;
        return decimal.Ceiling(value * factor) / factor;
    }

    /// <summary>
    /// 換成產出單位（§8.4）：<paramref name="ratio"/> 是一個產出單位等於幾個基準單位；null 表示產出單位停用或查不到，改用基準單位。
    /// 產出單位進位後換回基準單位、小數位超過基準單位允許的，也改用基準單位，而且拿原本的建議量重算，不拿換算過的數量再進位。
    /// </summary>
    public static PlanQuantity InUnit(decimal suggested, decimal? ratio, int unitDecimals, int baseDecimals)
    {
        if (ratio is not { } r || r <= 0) return new(RoundUp(suggested, baseDecimals), true, PlanResults.UnitInactive);
        var quantity = RoundUp(suggested / r, unitDecimals);
        var back = quantity * r;
        return RoundUp(back, baseDecimals) == back ? new(quantity, false, null) : new(RoundUp(suggested, baseDecimals), true, PlanResults.UnitScale);
    }

    /// <summary>
    /// 處理結果的判斷順序（§8.1）：資料不完整 → 不缺 → 沒有任何產出條件成立（<paramref name="otherwise"/>）→ 基準單位停用 → 已建議。
    /// </summary>
    public static string Decide(bool incomplete, bool needed, bool hasOutput, string? otherwise, bool baseUnitUsable) =>
        incomplete ? PlanResults.Incomplete
        : !needed ? PlanResults.NotNeeded
        : !hasOutput ? otherwise ?? throw new InvalidOperationException("沒有產出條件成立，計畫也沒有保底的結果")
        : !baseUnitUsable ? PlanResults.NoUnit
        : PlanResults.Suggested;
}
