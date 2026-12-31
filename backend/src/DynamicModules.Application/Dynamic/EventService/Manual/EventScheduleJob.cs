using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.OpsService.Scheduling;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DynamicModules.Application.Dynamic.EventService.Manual;

/// <summary>
/// 排程觸發（s2g4 C-10，設計 §9.4、§13.3）：每個檢查週期看每個啟用中、觸發是 schedule 的自動動作——營運時區今天還沒跑、
/// 而且已過了它的 at，就對來源模組裡狀態在 from 的記錄依序執行（orderBy 遞增、再依進入目前狀態的時間、再依 Id），
/// 每筆一個 DI scope、一個交易（交易內確認仍持有租約）；一筆失敗記 log 後繼續下一筆。執行結果記在執行紀錄表，同一天不再跑。
/// </summary>
public sealed class EventScheduleJob(IServiceScopeFactory scopes, ILogger<EventScheduleJob> logger) : IScheduledJob
{
    public string Key => "event.schedule";

    public PolicyDefinition Interval => PolicyCatalog.EventScheduleCheckMinutes;

    public async Task<JobOutcome> RunAsync(JobRunContext context, CancellationToken ct)
    {
        var services = context.Services;
        var time = services.GetRequiredService<IBusinessTime>();
        var runs = services.GetRequiredService<IEventScheduleRunRepository>();
        var due = new List<ModuleEvent>();
        foreach (var ev in (await services.GetRequiredService<IEventRepository>().ListAsync(ct))
                     .Where(e => e.Active && e.Definition.Trigger.On == EventTrigger.ScheduleOn).OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            if (!EventSchedule.TryParseAt(ev.Definition.Trigger.At, out var at)) continue;
            if (TimeOnly.FromDateTime(time.Now) < at) continue;
            if (await runs.GetAsync(ev.Key, ct) is { } last && last.LastRunDate >= time.Today) continue;
            due.Add(ev);
        }
        var failedEvents = 0;
        var planner = services.GetRequiredService<RecordActionPlanner>();
        foreach (var ev in due)
        {
            ct.ThrowIfCancellationRequested();
            // 整合不可信或受阻（#578）：一筆都不挑，記下原因，其他自動動作照跑
            if (await planner.RejectAsync(ev, ct) is { } rejected)
            {
                failedEvents++;
                var reason = rejected.Resolve(services.GetRequiredService<IMessageCatalog>(), services.GetRequiredService<RequestLocale>().SystemDefault);
                logger.LogWarning("排程自動動作 {EventKey} 沒有執行：{Reason}", ev.Key, reason);
                await SaveRunAsync(ev, 0, 0, EventScheduleRun.FailedResult, reason);
                continue;
            }
            var (processed, failed, error) = await RunEventAsync(context, ev, ct);
            if (failed > 0) failedEvents++;
            await SaveRunAsync(ev, processed, failed,
                failed == 0 ? EventScheduleRun.Succeeded : failed == processed ? EventScheduleRun.FailedResult : EventScheduleRun.PartiallyFailed, error);
        }
        return failedEvents == 0 ? new JobOutcome(ScheduledJobStatus.Succeeded)
            : new JobOutcome(ScheduledJobStatus.PartiallyFailed, $"{failedEvents}/{due.Count} 個排程自動動作有失敗");

        Task SaveRunAsync(ModuleEvent ev, int processed, int failed, string result, string? error) => runs.SaveAsync(new EventScheduleRun
        {
            EventKey = ev.Key, LastRunDate = time.Today, LastRunUtc = DateTime.UtcNow, Processed = processed, Failed = failed, Result = result,
            LastError = error is { Length: > ScheduledJob.LastErrorMax } e ? e[..ScheduledJob.LastErrorMax] : error,
        }, ct);
    }

    private async Task<(int Processed, int Failed, string? Error)> RunEventAsync(JobRunContext context, ModuleEvent ev, CancellationToken ct)
    {
        var ids = await OrderedTargetsAsync(context.Services, ev, ct);
        var failed = 0;
        string? error = null;
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                // 訊息只進執行紀錄：這個 scope 宣告成排程的內部執行，被擋時帶完整原因（vg1 T-03）
                using var internalRun = scope.ServiceProvider.GetRequiredService<Common.Visibility.ScheduledRun>().Enter();
                var result = await scope.ServiceProvider.GetRequiredService<ISender>().Send(new RunScheduledEventRequest(id, ev.Key, context.Fence()), ct);
                if (result.IsSuccess) continue;
                if (result is { IsConflict: true, Code: JobLeaseFence.LostCode }) throw new JobLeaseLostException(Key);
                failed++;
                // 400 的原因在欄位錯誤裡、Message 是 null，兩邊都要記
                var reason = result.Message ?? string.Join("；", result.Errors.SelectMany(e => e.Value));
                error ??= $"記錄 {id}：{reason}";
                logger.LogWarning("排程自動動作 {EventKey} 對記錄 {RecordId} 失敗：{Message}", ev.Key, id, reason);
            }
            catch (Exception e) when (e is not JobLeaseLostException && !ct.IsCancellationRequested)
            {
                failed++;
                error ??= $"記錄 {id}：{JobRunner.Summary(e)}";
                logger.LogWarning(e, "排程自動動作 {EventKey} 對記錄 {RecordId} 失敗", ev.Key, id);
            }
        }
        return (ids.Count, failed, error);
    }

    /// <summary>來源模組裡狀態在 from 的記錄（沒有 from 時是不在取消類狀態的記錄）、when 成立（審查 B2），依 orderBy、進入目前狀態的時間、Id 排序。</summary>
    private static async Task<List<long>> OrderedTargetsAsync(IServiceProvider services, ModuleEvent ev, CancellationToken ct)
    {
        var module = await services.GetRequiredService<IModuleRepository>().GetByIdAsync(ev.SourceModuleId, includeChildren: true, ct);
        if (module is null || !module.IsWritable()) return [];
        var records = services.GetRequiredService<IRecordRepository>();
        var when = services.GetRequiredService<EventWhen>();
        var matched = new List<Record>();
        var after = 0L;
        while (true)
        {
            var batch = await records.ListBatchByModuleAsync(module.Id, after, 200, ct);
            if (batch.Count == 0) break;
            after = batch[^1].Id;
            foreach (var r in batch.Where(r => !r.DeleteFlag && RecordActionPlanner.StateAllows(ev, r, module)))
                if (await when.HoldsAsync(ev.Definition, module, RecordValueProcessor.Parse(r.ValuesJson), ct)) matched.Add(r);
        }
        var entered = module.Workflow is { } wf
            ? await services.GetRequiredService<IRecordHistoryRepository>().LastChangedAsync(matched.Select(r => r.Id).ToList(), wf.StatusFieldId, ct)
            : [];
        var orderBy = ev.Definition.Trigger.OrderBy ?? [];
        var keyed = matched.Select(r =>
        {
            var values = RecordValueProcessor.Parse(r.ValuesJson);
            return (r.Id, Keys: orderBy.Select(f => SortKey(values.GetValueOrDefault($"f_{f}"))).ToList(),
                Entered: entered.TryGetValue(r.Id, out var t) ? t : r.CreatedTime);
        }).ToList();
        keyed.Sort((a, b) =>
        {
            for (var i = 0; i < orderBy.Count; i++)
                if (Compare(a.Keys[i], b.Keys[i]) is var c && c != 0) return c;
            return a.Entered.CompareTo(b.Entered) is var e && e != 0 ? e : a.Id.CompareTo(b.Id);
        });
        return keyed.Select(k => k.Id).ToList();
    }

    /// <summary>排序鍵：數字比數值、其他比字串（日期是 yyyy-MM-dd，字串順序即時間順序）；空值排最後。</summary>
    private static object? SortKey(JsonElement? v) => v switch
    {
        { ValueKind: JsonValueKind.Number } n => n.GetDecimal(),
        { ValueKind: JsonValueKind.String } s => s.GetString(),
        { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } or null => null,
        { } other => other.GetRawText(),
    };

    private static int Compare(object? a, object? b) => (a, b) switch
    {
        (null, null) => 0,
        (null, _) => 1,
        (_, null) => -1,
        (decimal x, decimal y) => x.CompareTo(y),
        _ => string.CompareOrdinal(Convert.ToString(a, CultureInfo.InvariantCulture), Convert.ToString(b, CultureInfo.InvariantCulture)),
    };
}

/// <summary>排程觸發對一筆記錄執行一次（寫入請求：守衛、事件連鎖、履約、檢查照常跑）。交易內先確認仍持有租約。</summary>
public record RunScheduledEventRequest(long Id, string Event, JobLeaseFence Fence) : IRequest<ServiceResult>, IRecordWriteRequest;

public class RunScheduledEventHandler(
    IEventRepository events, EffectApplier applier, IRecordRepository records, IModuleRepository modules, IScheduledJobRepository jobs, IUnitOfWork uow,
    RecordActionPlanner planner)
    : IRequestHandler<RunScheduledEventRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(RunScheduledEventRequest request, CancellationToken ct)
    {
        var fence = request.Fence;
        if (!await jobs.HoldsLeaseAsync(fence.JobKey, fence.Owner, fence.NowUtc, ct))
            return ServiceResult.Conflict("排程工作的租約已失效", JobLeaseFence.LostCode);
        // 執行前重讀：排程開始後記錄可能已轉狀態、改了條件欄位、事件可能已停用（狀態與 when 在交易內重驗，審查 B2）
        if (await events.GetByKeyAsync(request.Event, ct) is not { Active: true } ev || ev.Definition.Trigger.On != EventTrigger.ScheduleOn) return ServiceResult.Success(null);
        if (await records.GetAsync(request.Id, ct) is not { DeleteFlag: false } record || record.ModuleId != ev.SourceModuleId) return ServiceResult.Success(null);
        if (await modules.GetByIdAsync(record.ModuleId, includeChildren: true, ct) is not { } module || !module.IsWritable()
            || !await planner.AllowsAsync(ev, record, module, ct)) return ServiceResult.Success(null);
        if (await planner.RejectAsync(ev, ct) is { } damaged) return ServiceResult.Conflict(damaged);
        var run = new EffectRun(ev, module, record.Id, record.OwnerUserId, RecordValueProcessor.Parse(record.ValuesJson), 1);
        if (await applier.ApplyAsync(run, ct) is { } failure) return failure;
        await uow.CommitAsync(ct);
        return ServiceResult.Success(null);
    }
}
