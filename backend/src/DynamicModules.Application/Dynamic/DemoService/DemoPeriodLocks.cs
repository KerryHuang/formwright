using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Dynamic.DemoService.Scenarios;
using DynamicModules.Application.Dynamic.PeriodLockService;

namespace DynamicModules.Application.Dynamic.DemoService;

/// <summary>
/// 庫存月結與會計期間的 Demo 初始鎖定（s3b2，s3b 設計 §14；會計 s3c 設計 §15）：所有單據產生完之後，由營運主管（兼庫存主管與會計主管）
/// 把兩個鎖定組都鎖到今天往前兩個月的月底，歷程留「Demo 初始鎖定」。排在最後，因為鎖定後那個月以前的單據都不能再寫入；沒開的應用程式不鎖。
/// </summary>
public static class DemoPeriodLocks
{
    public const string Manager = "ops01", Code = "stockClose", AccountingCode = "acc-period", Reason = "Demo 初始鎖定";

    /// <summary>鎖定日：今天往前兩個月的月底（例：今天 12/5 → 10/31）。</summary>
    public static DateOnly InitialThrough(DateOnly today)
    {
        var month = today.AddMonths(-2);
        return new DateOnly(month.Year, month.Month, DateTime.DaysInMonth(month.Year, month.Month));
    }

    public static async Task<ServiceResult?> ApplyAsync(DemoContext demo, CancellationToken ct)
    {
        if (demo.Inventory is not null && await LockAsync(demo, Code, "庫存月結", ct) is { } stock) return stock;
        if (demo.Accounting is not null && await LockAsync(demo, AccountingCode, "會計期間", ct) is { } accounting) return accounting;
        return null;
    }

    private static async Task<ServiceResult?> LockAsync(DemoContext demo, string code, string label, CancellationToken ct)
    {
        ServiceResult Failed(ServiceResult r) => DemoPeriodLocks.Failed(label, r);
        demo.BeginStep?.Invoke();
        using var _ = ActingScope.Begin(Manager, demo.Today.ToDateTime(new TimeOnly(9, 0)));
        var list = await demo.Sender.Send(new ListPeriodLocksRequest(), ct);
        if (!list.IsSuccess) return Failed(list);
        var group = ((PeriodLockListResponse)list.Data!).Groups.SingleOrDefault(g => g.Code == code);
        if (group is null) return ServiceResult.NotFound(MessageRef.Literal($"找不到鎖定組 {code}"));
        // 先預覽：鎖定被未完成的單據擋下時，鎖定指令的失敗會連外層的產生交易一起回滾，看不到原因
        var through = InitialThrough(demo.Today);
        var preview = await demo.Sender.Send(new PreviewPeriodLockRequest(code, through), ct);
        if (!preview.IsSuccess) return Failed(preview);
        if (((PeriodLockPreviewResponse)preview.Data!) is { Blocked: true } blocked)
            return Failed(ServiceResult.Invalid("through", MessageRef.Literal(
                $"{through:yyyy-MM-dd} 以前還有未完成的單據：{string.Join("、", blocked.Members.Where(m => m.Open > 0).Select(m => $"{m.ModuleName.Resolve("zh-TW")} {m.Open} 筆"))}")));
        var locked = await demo.Sender.Send(new SetPeriodLockThroughRequest(code, through, Reason, group.RowVersion), ct);
        return locked.IsSuccess ? null : Failed(locked);
    }

    private static ServiceResult Failed(string label, ServiceResult r) => ServiceResult.Invalid(new Dictionary<string, string[]>
    {
        ["demo"] = [$"{label}初始鎖定：{r.Message ?? string.Join("；", r.Errors.SelectMany(e => e.Value.Select(v => $"{e.Key}: {v}")))}"]
    });
}
