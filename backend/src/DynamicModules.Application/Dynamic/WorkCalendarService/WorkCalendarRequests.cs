using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Audit;
using DynamicModules.Application.Common.Security;
using DynamicModules.Domain.ValueObjects;
using MediatR;

namespace DynamicModules.Application.Dynamic.WorkCalendarService;

// 核心工作日曆（HRM 設計 §6.2）：登入者都可讀（公式與畫面要用）；維護限系統管理員。
// hr1a 加「組織管理」系統權限（§7.3）後，這幾個寫入請求改成「系統管理員或組織管理」，只要換掉 IOrganizationAdminRequest 這一處判斷。

public sealed record WorkBreakInput(string Start, string End);

public sealed record WorkScheduleInput(
    string Code, I18nText Name, string Start, string End, IReadOnlyList<WorkBreakInput> Breaks, IReadOnlyList<string> WeekPattern,
    bool IsDefault, bool Active, int SortOrder);

public sealed record WorkScheduleResponse(
    long Id, string Code, I18nText Name, string Start, string End, IReadOnlyList<WorkBreakInput> Breaks, IReadOnlyList<string> WeekPattern,
    bool IsDefault, bool Active, int SortOrder, decimal DailyHours);

public sealed record CalendarDayResponse(string Date, string Kind, I18nText Name);

/// <summary>MaxBreaks 是休息時段上限（技術限制），畫面從這裡讀，不另存一份；Today 是營運時區的今天、WeekStart 是政策 calendar.weekStart，月曆不自己算。</summary>
public sealed record WorkCalendarResponse(
    IReadOnlyList<WorkScheduleResponse> Schedules, IReadOnlyList<CalendarDayResponse> Days, int MaxBreaks, string Today, string WeekStart);

/// <summary>from、to 為 null 表示不限。</summary>
public record GetWorkCalendarRequest(DateOnly? From, DateOnly? To) : IRequest<ServiceResult>;

public record CreateWorkScheduleRequest(WorkScheduleInput Input) : IRequest<ServiceResult>, ITransactionalRequest, IOrganizationAdminRequest, IAuditedRequest
{
    public AuditAction Audit => AuditAction.For("workCalendar.scheduleCreate", AuditTargets.WorkSchedule, Input?.Code);
}

public record UpdateWorkScheduleRequest(long Id, WorkScheduleInput Input) : IRequest<ServiceResult>, ITransactionalRequest, IOrganizationAdminRequest, IAuditedRequest
{
    public AuditAction Audit => AuditAction.For("workCalendar.scheduleUpdate", AuditTargets.WorkSchedule, Id);
}

public record DeleteWorkScheduleRequest(long Id) : IRequest<ServiceResult>, ITransactionalRequest, IOrganizationAdminRequest, IAuditedRequest
{
    public AuditAction Audit => AuditAction.For("workCalendar.scheduleDelete", AuditTargets.WorkSchedule, Id);
}

/// <summary>設定一天的例外：Kind 為 null 或空白表示移除（照班別）。</summary>
public record SetCalendarDayRequest(DateOnly Date, string? Kind, I18nText? Name)
    : IRequest<ServiceResult>, ITransactionalRequest, IOrganizationAdminRequest, IAuditedRequest
{
    public AuditAction Audit => AuditAction.For("workCalendar.daySet", AuditTargets.WorkCalendar, Date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
}

/// <summary>匯入預覽：不寫入，列出新增、覆蓋、移除與錯誤列。</summary>
public record PreviewCalendarImportRequest(byte[] Content) : IRequest<ServiceResult>, IOrganizationAdminRequest;

/// <summary>匯入確認：重新解析同一個檔案，只寫入正確的列；Fingerprint 是預覽回傳的指紋，和交易內重算的不同就拒絕。</summary>
public record ImportCalendarRequest(byte[] Content, string? Fingerprint) : IRequest<ServiceResult>, ITransactionalRequest, IOrganizationAdminRequest, IAuditedRequest
{
    public AuditAction Audit => AuditAction.For("workCalendar.import", AuditTargets.WorkCalendar, null);
}
