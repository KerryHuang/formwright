using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Domain.Entities.Dynamic;

/// <summary>
/// 工作時段（班別，HRM 設計 §6.1）。Code 全站唯一、建立後不能改（公式以代號引用班別）；End ≤ Start 是跨午夜班；
/// WeekPattern 依週一到週日七個（work、rest、off）；IsDefault 最多一筆，由程式維持。出廠的預設班別是種子資料，可改不可刪。
/// </summary>
public class WorkSchedule : AuditableEntity
{
    public long Id { get; set; }
    public string Code { get; set; } = "";
    public I18nText NameI18n { get; set; } = new();
    public TimeOnly Start { get; set; }
    public TimeOnly End { get; set; }
    public List<WorkScheduleBreak> Breaks { get; set; } = [];
    public List<string> WeekPattern { get; set; } = [];
    public bool IsDefault { get; set; }
    public bool Active { get; set; } = true;
    public int SortOrder { get; set; }
}

/// <summary>休息時段，<c>HH:mm</c>。</summary>
public class WorkScheduleBreak
{
    public string Start { get; set; } = "";
    public string End { get; set; } = "";
}

/// <summary>日曆例外日（全公司共用，HRM 設計 §6.1）：Kind 是 holiday（放假）或 workday（補班，照班別時段上班）；一天一筆。</summary>
public class WorkCalendarDay : AuditableEntity
{
    public DateOnly Date { get; set; }
    public string Kind { get; set; } = "";
    public I18nText NameI18n { get; set; } = new();
}
