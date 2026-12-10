using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Dynamic.DemoService.Scenarios;
using DynamicModules.Application.Dynamic.PeriodLockService;

namespace DynamicModules.Application.Dynamic.DemoService;

/// <summary>
/// 庫存月結的 Demo 初始鎖定（s3b2，s3b 設計 §14）：所有單據產生完之後，由庫存主管把庫存月結鎖到今天往前兩個月的月底，歷程留「Demo 初始鎖定」。
/// 排在最後，因為鎖定後那個月以前的單據都不能再寫入；沒開庫存時不做事。
/// </summary>
public static class DemoPeriodLocks
{
    public const string Manager = "ops01", Code = "stockClose", Reason = "Demo 初始鎖定";

    /// <summary>鎖定日：今天往前兩個月的月底（例：今天 12/5 → 10/31）。</summary>
    public static DateOnly InitialThrough(DateOnly today)
    {
        var month = today.AddMonths(-2);
        return new DateOnly(month.Year, month.Month, DateTime.DaysInMonth(month.Year, month.Month));
    }

    public static async Task<ServiceResult?> ApplyAsync(DemoContext demo, CancellationToken ct)
    {
        if (demo.Inventory is null) return null;
        demo.BeginStep?.Invoke();
        using var _ = ActingScope.Begin(Manager, demo.Today.ToDateTime(new TimeOnly(9, 0)));
        var list = await demo.Sender.Send(new ListPeriodLocksRequest(), ct);
        if (!list.IsSuccess) return Failed(list);
        var group = ((PeriodLockListResponse)list.Data!).Groups.SingleOrDefault(g => g.Code == Code);
        if (group is null) return ServiceResult.NotFound(MessageRef.Literal($"找不到鎖定組 {Code}"));
        // 先預覽：鎖定被未完成的單據擋下時，鎖定指令的失敗會連外層的產生交易一起回滾，看不到原因
        var through = InitialThrough(demo.Today);
        var preview = await demo.Sender.Send(new PreviewPeriodLockRequest(Code, through), ct);
        if (!preview.IsSuccess) return Failed(preview);
        if (((PeriodLockPreviewResponse)preview.Data!) is { Blocked: true } blocked)
            return Failed(ServiceResult.Invalid("through", MessageRef.Literal(
                $"{through:yyyy-MM-dd} 以前還有未完成的單據：{string.Join("、", blocked.Members.Where(m => m.Open > 0).Select(m => $"{m.ModuleName.Resolve("zh-TW")} {m.Open} 筆"))}")));
        var locked = await demo.Sender.Send(new SetPeriodLockThroughRequest(Code, through, Reason, group.RowVersion), ct);
        return locked.IsSuccess ? null : Failed(locked);
    }

    private static ServiceResult Failed(ServiceResult r) => ServiceResult.Invalid(new Dictionary<string, string[]>
    {
        ["demo"] = [$"庫存月結初始鎖定：{r.Message ?? string.Join("；", r.Errors.SelectMany(e => e.Value.Select(v => $"{e.Key}: {v}")))}"]
    });
}
