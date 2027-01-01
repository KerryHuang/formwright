using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.OpsService.Scheduling;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DynamicModules.Application.Dynamic.PlanService;

/// <summary>
/// 計畫的每天排程（s4p 設計 §8.5、K-07）：每個檢查週期看每個開著的計畫，營運時區今天還沒跑、而且已過設定時間就跑，所以關機錯過會在當天補跑一次。
/// 每個計畫先代入執行身分、再開新的 DI scope（scope 內的服務會快取前一個身分的權限），一個計畫一個交易；成功與失敗都算今天跑過，
/// 行程中斷或租約失效不算。
/// </summary>
public sealed class PlanScheduleJob(IServiceScopeFactory scopes, IDatabaseErrors errors, ILogger<PlanScheduleJob> logger) : IScheduledJob
{
    public string Key => "plan.schedule";

    public PolicyDefinition Interval => PolicyCatalog.EventScheduleCheckMinutes;

    public async Task<JobOutcome> RunAsync(JobRunContext context, CancellationToken ct)
    {
        var services = context.Services;
        // 這次的營運日與判定時刻在這裡固定：跨過午夜才做完，記的仍是判定到期的那一天，隔天的排程照跑
        var now = services.GetRequiredService<IBusinessTime>().Now;
        var due = new PlanDue(DateOnly.FromDateTime(now), TimeOnly.FromDateTime(now));
        var declared = (await services.GetRequiredService<PlanCatalog>().DeclaredAsync(ct)).Where(p => p.App.Status == AppStatus.Open).ToDictionary(p => p.Key, StringComparer.Ordinal);
        var all = await services.GetRequiredService<IAppRepository>().ListAsync(ct);
        var (ran, failed) = (0, 0);
        foreach (var setting in (await services.GetRequiredService<IPlanRepository>().ListSettingsAsync(ct)).Where(s => s.Active).OrderBy(s => s.PlanKey, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            if (!declared.TryGetValue(setting.PlanKey, out var plan) || setting.RunAsUserId is not { } runAs) continue;
            if (!due.IsDue(setting, plan.Decl)) continue;
            if (PlanFingerprint.Of(plan.App, plan.Decl, all) != setting.Fingerprint)
            {
                if (!await CloseAsync(context, setting.PlanKey, plan.App.Id, ct)) { ran++; failed++; }
                continue;
            }
            ran++;
            if (!await RunPlanAsync(context, new PlanDueRun(setting.PlanKey, runAs, setting.Fingerprint!, due), plan.Decl.Name, ct)) failed++;
        }
        return failed == 0 ? new JobOutcome(ScheduledJobStatus.Succeeded) : new JobOutcome(ScheduledJobStatus.PartiallyFailed, $"{failed}/{ran} 個排程計畫失敗");
    }

    /// <summary>範圍改變過的計畫不跑、關掉排程。關不掉算失敗、下一輪再關，不能中斷後面的計畫；租約失效與取消照樣往外丟。</summary>
    private async Task<bool> CloseAsync(JobRunContext context, string planKey, long appId, CancellationToken ct)
    {
        try
        {
            var closed = await SendAsync(new ClosePlanScheduleRequest(appId, context.Fence()), ct);
            if (!closed.IsSuccess) logger.LogError("計畫 {PlanKey} 範圍已改變，排程關不掉：{Code}", planKey, closed.Code);
            return closed.IsSuccess;
        }
        catch (Exception e) when (e is not JobLeaseLostException && !ct.IsCancellationRequested)
        {
            logger.LogError(e, "計畫 {PlanKey} 範圍已改變，排程關不掉", planKey);
            return false;
        }
    }

    private async Task<bool> RunPlanAsync(JobRunContext context, PlanDueRun run, I18nText name, CancellationToken ct)
    {
        using var _ = ActingScope.Begin(run.RunAsUserId);
        MessageRef reason;
        try
        {
            var result = await SendAsync(new RunScheduledPlanRequest(run, context.Fence()), ct);
            if (result.IsSuccess) return true;
            // 細節只進伺服器 log；紀錄與通知只寫允許清單內的訊息
            logger.LogWarning("排程計畫 {PlanKey} 失敗：{Code}", run.PlanKey, result.Code);
            reason = PlanFailureReason.Of(result);
        }
        catch (Exception e) when (e is not JobLeaseLostException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(e, "排程計畫 {PlanKey} 失敗", run.PlanKey);
            reason = MessageRef.Of(errors.IsBusyOrConflict(e) ? MessageText.PlanBusy : MessageText.PlanUnexpected);
        }
        // 紀錄模組自己寫不進去時（例：管理員加了必填欄位），至少記下今天跑過並通知，不然每個週期都會重跑
        if (!await RecordFailureAsync(true)) await RecordFailureAsync(false);
        return false;

        // 記失敗也可能拋例外（例：資料庫暫時不能用）：不能讓它中斷後面的計畫；租約失效與取消照樣往外丟
        async Task<bool> RecordFailureAsync(bool writeRecord)
        {
            try
            {
                var recorded = await SendAsync(new RecordPlanFailureRequest(run, name, reason, writeRecord, context.Fence()), ct);
                if (!recorded.IsSuccess) logger.LogError("排程計畫 {PlanKey} 的失敗{What}寫不進去：{Code}", run.PlanKey, writeRecord ? "紀錄" : "通知", recorded.Code);
                return recorded.IsSuccess;
            }
            catch (Exception e) when (e is not JobLeaseLostException && !ct.IsCancellationRequested)
            {
                logger.LogError(e, "排程計畫 {PlanKey} 的失敗{What}寫不進去", run.PlanKey, writeRecord ? "紀錄" : "通知");
                return false;
            }
        }
    }

    private async Task<ServiceResult> SendAsync(IRequest<ServiceResult> request, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<ISender>().Send(request, ct);
        return result is { IsConflict: true, Code: JobLeaseFence.LostCode } ? throw new JobLeaseLostException(Key) : result;
    }
}

/// <summary>判定到期的營運日與時刻；整次執行都用它，不重讀今天。</summary>
public sealed record PlanDue(DateOnly Date, TimeOnly At)
{
    public bool IsDue(PlanSetting setting, AppService.Data.AppPlan decl) =>
        setting.Active && (setting.LastRunDate is not { } last || last < Date) && PlanTime.Effective(setting, decl) is { } at && at <= At;
}

/// <summary>一次到期的執行：哪個計畫、以誰的身分、開啟當時的指紋。</summary>
public sealed record PlanDueRun(string PlanKey, string RunAsUserId, string Fingerprint, PlanDue Due);

/// <summary>失敗原因的允許清單（s4p 設計 §8.2 第 7 點）：參數只有名稱、固定動作與兩個整數；其他結果可能帶記錄的值，一律寫成「未預期的錯誤」。</summary>
public static class PlanFailureReason
{
    private static readonly HashSet<string> Allowed =
    [
        MessageText.PlanForbidden, MessageText.PlanUnavailable, MessageText.PlanIndexIncomplete, MessageText.PlanAmountOverflow, MessageText.PlanSourceOutdated,
        MessageText.PlanRunAsInactive, MessageText.PlanTooManyWrites, MessageText.PlanPartnerOutdated,
    ];

    public static MessageRef Of(ServiceResult result) =>
        result.Code is { } code && Allowed.Contains(code) && result.MessageKey == code ? result.MessageSource!
        : result is { Code: MessageText.PlanOutputRejected, Params: PlanRejectedOutput rejected } ? MessageRef.Of(MessageText.PlanOutputRejected, rejected.Module)
        : MessageRef.Of(MessageText.PlanUnexpected);
}

/// <summary>關掉範圍改變過的排程（不靠升版流程記得去關）。交易內確認仍持有租約。</summary>
public sealed record ClosePlanScheduleRequest(long AppId, JobLeaseFence Fence) : IRequest<ServiceResult>, ITransactionalRequest;

/// <summary>排程執行一個計畫：交易內重驗後，以目前身分（已代入執行身分）新增執行紀錄；紀錄、產出與排程日期同一個交易提交。</summary>
public sealed record RunScheduledPlanRequest(PlanDueRun Run, JobLeaseFence Fence) : IRequest<ServiceResult>, IRecordWriteRequest;

/// <summary>排程失敗：回滾後另開的交易，把失敗紀錄（系統身分，D-59）、排程日期與通知一起提交。</summary>
public sealed record RecordPlanFailureRequest(PlanDueRun Run, I18nText PlanName, MessageRef Reason, bool WriteRecord, JobLeaseFence Fence)
    : IRequest<ServiceResult>, IRecordWriteRequest;

/// <summary>
/// Demo 產生資料專用：以目前身分真的試一次，把被擋的原因照排程失敗寫成紀錄與通知（沒有排程工作的租約可驗，所以另開一個請求）。
/// 不接任何 API；試成功表示示範的前提不成立，回失敗。
/// </summary>
public sealed record RehearsePlanFailureRequest(string PlanKey) : IRequest<ServiceResult>, IRecordWriteRequest;

public sealed class PlanScheduleHandlers(
    IScheduledJobRepository jobs, IPlanRepository plans, IAppRepository apps, PlanCatalog catalog, PlanInstaller installer, PlanRunner runner, PlanRunState state,
    PlanNotifier notifier, IAccountRepository accounts, IRequestHandler<CreateRecordRequest, ServiceResult> create, IUnitOfWork uow, ICurrentUser user, IBusinessTime time)
    : IRequestHandler<ClosePlanScheduleRequest, ServiceResult>, IRequestHandler<RunScheduledPlanRequest, ServiceResult>,
        IRequestHandler<RecordPlanFailureRequest, ServiceResult>, IRequestHandler<RehearsePlanFailureRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(ClosePlanScheduleRequest request, CancellationToken ct)
    {
        if (await LostAsync(request.Fence, ct) is { } lost) return lost;
        await installer.CloseChangedAsync(request.AppId, ct);
        return ServiceResult.Success();
    }

    public async Task<ServiceResult> Handle(RunScheduledPlanRequest request, CancellationToken ct)
    {
        if (await LostAsync(request.Fence, ct) is { } lost) return lost;
        var run = request.Run;
        // 判定到期之後可能有人關掉、改時間、換執行身分，或升版改了內容：不成立就略過，不算失敗
        var found = (await catalog.DeclaredAsync(ct)).FirstOrDefault(p => p.Key == run.PlanKey);
        if (found.Decl is not { } decl || found.App.Status != AppStatus.Open || await plans.GetSettingAsync(run.PlanKey, ct) is not { } setting
            || !run.Due.IsDue(setting, decl) || setting.RunAsUserId != run.RunAsUserId
            || setting.Fingerprint != run.Fingerprint || PlanFingerprint.Of(found.App, decl, await apps.ListAsync(ct)) != run.Fingerprint) return ServiceResult.Success();
        // 停用的帳號明確檢查，不靠權限算出來剛好是空的
        if (await accounts.GetAsync(run.RunAsUserId, ct) is not { IsActive: true })
            return ServiceResult.Conflict(MessageRef.Of(MessageText.PlanRunAsInactive, await NameAsync(run.RunAsUserId, ct)), MessageText.PlanRunAsInactive);
        var resolved = await catalog.FindAsync(run.PlanKey, ct);
        if (resolved.Plan is not { } plan) return PlanMessages.Unavailable(resolved.Broken ?? found.App.NameI18n);
        state.ScheduledDate = run.Due.Date;
        var created = await create.Handle(new CreateRecordRequest(plan.Log.Header.Key, new Dictionary<string, System.Text.Json.JsonElement?>()), ct);
        if (!created.IsSuccess) return created;
        (setting.LastRunDate, setting.LastResult) = (run.Due.Date, PlanSetting.Succeeded);
        await uow.CommitAsync(ct);
        return ServiceResult.Success();
    }

    public async Task<ServiceResult> Handle(RecordPlanFailureRequest request, CancellationToken ct)
    {
        if (await LostAsync(request.Fence, ct) is { } lost) return lost;
        return await RecordAsync(request.Run, request.PlanName, request.Reason, request.WriteRecord, ct);
    }

    public async Task<ServiceResult> Handle(RehearsePlanFailureRequest request, CancellationToken ct)
    {
        var found = (await catalog.DeclaredAsync(ct)).FirstOrDefault(p => p.Key == request.PlanKey);
        if (found.Decl is not { } decl || (await catalog.FindAsync(request.PlanKey, ct)).Plan is not { } plan) return ServiceResult.NotFound(MessageRef.Of(MessageText.PlanNotFound));
        var attempt = await create.Handle(new CreateRecordRequest(plan.Log.Header.Key, new Dictionary<string, System.Text.Json.JsonElement?>()), ct);
        if (attempt.IsSuccess) return ServiceResult.Conflict(MessageRef.Literal("示範的排程應該失敗，卻執行成功了"));
        var due = new PlanDue(DateOnly.FromDateTime(time.Now), TimeOnly.FromDateTime(time.Now));
        return await RecordAsync(new PlanDueRun(request.PlanKey, user.UserId, "", due), decl.Name, PlanFailureReason.Of(attempt), writeRecord: true, ct);
    }

    private async Task<ServiceResult> RecordAsync(PlanDueRun run, I18nText planName, MessageRef reason, bool writeRecord, CancellationToken ct)
    {
        if (await plans.GetSettingAsync(run.PlanKey, ct) is not { } setting || setting.LastRunDate >= run.Due.Date) return ServiceResult.Success();
        // 計畫解析不了時紀錄欄位也對不出來：只記日期並通知
        var plan = writeRecord ? (await catalog.FindAsync(run.PlanKey, ct)).Plan : null;
        long? runId = null;
        if (plan is not null)
        {
            var (id, failure) = await runner.WriteFailureAsync(plan, reason, run.Due.Date, ct);
            if (failure is not null) return failure;
            runId = id;
        }
        (setting.LastRunDate, setting.LastResult) = (run.Due.Date, PlanSetting.Failed);
        await notifier.FailedAsync(planName, reason, run.RunAsUserId, plan?.Log.Header, runId, ct);
        await uow.CommitAsync(ct);
        return ServiceResult.Success();
    }

    private async Task<ServiceResult?> LostAsync(JobLeaseFence fence, CancellationToken ct) =>
        await jobs.HoldsLeaseAsync(fence.JobKey, fence.Owner, fence.NowUtc, ct) ? null : ServiceResult.Conflict("排程工作的租約已失效", JobLeaseFence.LostCode);

    private async Task<string> NameAsync(string userId, CancellationToken ct) => (await accounts.GetAsync(userId, ct))?.DisplayName ?? userId;
}
