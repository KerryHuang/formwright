using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.OpsService.Scheduling;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Repositories.Dynamic;
using Microsoft.Extensions.DependencyInjection;

namespace DynamicModules.Application.Dynamic.DataFeedService;

/// <summary>
/// 背景工作 datafeeds（tx1a §7.1）：每個檢查週期（政策 dataFeed.checkMinutes，出廠 15 分鐘）看每個已宣告的來源，
/// 目標模組的 dataFeed.enabled 開著、營運時區已過 dataFeed.runHour、今天還沒排程跑過的就執行一次（成敗都算跑過，隔天再跑；
/// 連續失敗次數因此以天計）。關閉的應用程式在執行器裡記「略過」。
/// </summary>
public sealed class DataFeedJob : IScheduledJob
{
    public const string JobKey = "datafeeds";

    public string Key => JobKey;

    public PolicyDefinition Interval => PolicyCatalog.DataFeedCheckMinutes;

    public async Task<JobOutcome> RunAsync(JobRunContext context, CancellationToken ct)
    {
        var services = context.Services;
        var time = services.GetRequiredService<IBusinessTime>();
        var policies = services.GetRequiredService<IPolicyReader>();
        var runs = services.GetRequiredService<IDataFeedRunRepository>();
        var runner = services.GetRequiredService<DataFeedRunner>();
        var failed = 0;
        var ran = 0;
        foreach (var feed in await DeclaredFeed.ListAsync(services.GetRequiredService<IAppRepository>(), ct))
        {
            ct.ThrowIfCancellationRequested();
            if (feed.TargetModuleId is not { } moduleId) continue;
            if (!await policies.BoolAsync(PolicyCatalog.DataFeedEnabled, moduleId, ct)) continue;
            if (time.Now.Hour < await policies.IntAsync(PolicyCatalog.DataFeedRunHour, moduleId, ct)) continue;
            if (await runs.GetAsync(feed.Key, ct) is { LastRunDate: { } last } && last >= time.Today) continue;
            // 別的執行（立即執行）正持有這個來源的執行鎖：這一輪不跑、不記今天已跑，下一輪再看
            if (await runner.RunAsync(feed, scheduled: true, context.Fence, ct) is not { } run) continue;
            ran++;
            if (run.Result == DataFeedRun.Failed) failed++;
        }
        return failed == 0 ? new JobOutcome(ScheduledJobStatus.Succeeded)
            : new JobOutcome(ScheduledJobStatus.PartiallyFailed, $"{failed}/{ran} 個外部資料來源失敗");
    }
}
