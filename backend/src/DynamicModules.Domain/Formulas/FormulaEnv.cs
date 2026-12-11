using System.Text.Json;
using DynamicModules.Domain.Calendars;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Policies;

namespace DynamicModules.Domain.Formulas;

/// <summary>
/// 公式求值環境：今天、工作日曆快照（Application 載入後注入，HRM 設計 §6.3、T-05）、營運時區偏移（日期時間欄位換成牆上時間）。
/// </summary>
public sealed record FormulaEnv(DateOnly Today, WorkCalendar Calendar, TimeSpan BusinessOffset)
{
    /// <summary>
    /// 明細公式的表頭（s3c K-03）：表頭模組與這次存檔後的表頭值。null 時引用表頭的公式不重算、保留原值
    /// （呼叫端沒有表頭在手，表頭也沒改）。
    /// </summary>
    public FormulaParent? Parent { get; init; }

    /// <summary>沒有日曆的環境：日曆函數一律回空白；只給不碰日曆的呼叫端與既有測試用。</summary>
    public static FormulaEnv Plain(DateOnly today) => new(today, WorkCalendar.Empty, PolicyCatalog.FactoryBusinessOffset);
}

/// <summary>明細公式求值用的表頭：模組（解析 <c>{$parent.id}</c>）與值（欄位鍵 → 值）。</summary>
public sealed record FormulaParent(Module Module, IReadOnlyDictionary<string, JsonElement?> Values);

/// <summary>求值得到空白時的原因；畫面依它顯示說明（HRM 設計 §6.3「區間過長」）。</summary>
public static class FormulaIssues
{
    public const string RangeTooLong = "rangeTooLong";
}
