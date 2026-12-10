using DynamicModules.Domain.Calendars;
using DynamicModules.Domain.Policies;

namespace DynamicModules.Domain.Formulas;

/// <summary>
/// 公式求值環境：今天、工作日曆快照（Application 載入後注入，HRM 設計 §6.3、T-05）、營運時區偏移（日期時間欄位換成牆上時間）。
/// </summary>
public sealed record FormulaEnv(DateOnly Today, WorkCalendar Calendar, TimeSpan BusinessOffset)
{
    /// <summary>沒有日曆的環境：日曆函數一律回空白；只給不碰日曆的呼叫端與既有測試用。</summary>
    public static FormulaEnv Plain(DateOnly today) => new(today, WorkCalendar.Empty, PolicyCatalog.FactoryBusinessOffset);
}

/// <summary>求值得到空白時的原因；畫面依它顯示說明（HRM 設計 §6.3「區間過長」）。</summary>
public static class FormulaIssues
{
    public const string RangeTooLong = "rangeTooLong";
}
