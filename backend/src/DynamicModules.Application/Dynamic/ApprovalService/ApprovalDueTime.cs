using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Application.Dynamic.WorkCalendarService;
using DynamicModules.Domain.Policies;

namespace DynamicModules.Application.Dynamic.ApprovalService;

/// <summary>
/// 關卡期限（HRM 設計 §6.4、H-03）：依模組的政策 approval.dueBasis 決定 dueHours 是日曆時數還是預設班別的工作時數。
/// 工作時數算不出來（沒有預設班別、班別沒有任何工作時段）時退回日曆時數，期限不會變成沒有。
/// </summary>
public sealed class ApprovalDueTime(IPolicyReader policies, WorkCalendarLoader calendars)
{
    public const string Calendar = "calendar", WorkHours = "workHours";

    public async Task<DateTime> ComputeAsync(long moduleId, DateTime start, int dueHours, CancellationToken ct)
    {
        var hours = TimeSpan.FromHours(dueHours);
        if (await policies.ChoiceAsync(PolicyCatalog.ApprovalDueBasis, moduleId, ct) != WorkHours) return start + hours;
        var calendar = await calendars.LoadAsync(ct);
        return calendar.Default is { } schedule && calendar.AddWorkTime(start, hours, schedule) is { } due ? due : start + hours;
    }
}
