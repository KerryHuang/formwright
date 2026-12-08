using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Audit;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.OpsService.Scheduling;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;
using Microsoft.Extensions.Logging;

namespace DynamicModules.Application.Dynamic.OpsService.Center;

// 維運中心送出流程的寫入（O3 設計 §7.3、§8.2、§8.3）：每一步各自一個交易（ITransactionalRequest），HTTP 呼叫不在交易內。
// 排程工作帶租約檢查（Fence）；「立即檢查」由管理員觸發，Fence 是 null。

/// <summary>先寫原文（結果 <c>sending</c>）再送；回傳新列的 Id（long）。</summary>
public sealed record BeginCenterSendRequest(JobLeaseFence? Fence, string Kind, string Endpoint, string? Payload, int ItemCount)
    : IRequest<ServiceResult>, ITransactionalRequest;

/// <summary>新版本的站內通知（每個版本只發一次，記 <c>opsCenter.notifiedVersion</c>）。</summary>
public sealed record UpdateNotice(string Version, bool Security);

/// <summary>
/// 送完寫回結果，並在同一交易更新設定（值 null＝刪掉這個鍵）與發新版本通知。
/// </summary>
public sealed record FinishCenterSendRequest(JobLeaseFence? Fence, long LogId, int? HttpStatus, string ResultCode, string? Summary, int? DurationMs,
    IReadOnlyDictionary<string, string?> Settings, UpdateNotice? Notice) : IRequest<ServiceResult>, ITransactionalRequest;

/// <summary>同 <see cref="FinishCenterSendRequest"/>，但由管理員「立即檢查」觸發：記稽核 <c>opsCenter.checkUpdate</c>（§12.6）。</summary>
public sealed record FinishManualCheckRequest(FinishCenterSendRequest Inner) : IRequest<ServiceResult>, ITransactionalRequest, IAuditedRequest
{
    public AuditAction Audit => new("opsCenter.checkUpdate", AuditTargets.Job, OpsCenterTelemetryJob.JobKey);
}

/// <summary>只更新設定（例：本機驗證不合格時推進水位）。</summary>
public sealed record SaveCenterSettingsRequest(JobLeaseFence? Fence, IReadOnlyDictionary<string, string?> Settings)
    : IRequest<ServiceResult>, ITransactionalRequest;

/// <summary>安裝識別碼（§7.2）：第一次要送回報時產生隨機 UUID v4（小寫），不從硬體或網路推導；回傳識別碼。</summary>
public sealed record EnsureInstallationIdRequest(JobLeaseFence? Fence) : IRequest<ServiceResult>, ITransactionalRequest;

/// <summary>
/// 升級上來（沒經過精靈）的安裝第一次要送回報前：通知 <c>ops.alertRecipients</c>「N 小時後開始送出」，同意狀態記下通知時間（§7.1、O3-U2）。
/// 已有同意狀態時什麼都不做。
/// </summary>
public sealed record SendTelemetryConsentNoticeRequest(JobLeaseFence? Fence, int WaitHours) : IRequest<ServiceResult>, ITransactionalRequest;

public sealed class OpsCenterWriteHandlers(
    IScheduledJobRepository jobs, IOpsCenterSentLogRepository logs, ISystemSettingRepository settings, IUnitOfWork uow,
    OpsCenterNotifier notifier, TimeProvider time)
    : IRequestHandler<BeginCenterSendRequest, ServiceResult>, IRequestHandler<FinishCenterSendRequest, ServiceResult>,
        IRequestHandler<FinishManualCheckRequest, ServiceResult>, IRequestHandler<SaveCenterSettingsRequest, ServiceResult>,
        IRequestHandler<EnsureInstallationIdRequest, ServiceResult>, IRequestHandler<SendTelemetryConsentNoticeRequest, ServiceResult>
{
    private async Task<bool> LeaseLostAsync(JobLeaseFence? fence, CancellationToken ct) =>
        fence is not null && !await jobs.HoldsLeaseAsync(fence.JobKey, fence.Owner, fence.NowUtc, ct);

    private static ServiceResult Lost() => ServiceResult.Conflict(null, JobLeaseFence.LostCode);

    public async Task<ServiceResult> Handle(BeginCenterSendRequest r, CancellationToken ct)
    {
        if (await LeaseLostAsync(r.Fence, ct)) return Lost();
        var row = new OpsCenterSentLog
        {
            SentUtc = time.GetUtcNow().UtcDateTime, Kind = r.Kind, Endpoint = r.Endpoint, PayloadJson = r.Payload, ItemCount = r.ItemCount,
            ResultCode = OpsCenterSentLog.Sending,
        };
        logs.Add(row);
        await uow.CommitAsync(ct);
        return ServiceResult.Success(row.Id);
    }

    public Task<ServiceResult> Handle(FinishManualCheckRequest r, CancellationToken ct) => Handle(r.Inner, ct);

    public async Task<ServiceResult> Handle(FinishCenterSendRequest r, CancellationToken ct)
    {
        if (await LeaseLostAsync(r.Fence, ct)) return Lost();
        var row = await logs.GetTrackedAsync(r.LogId, ct);
        if (row is not null)
        {
            row.HttpStatus = r.HttpStatus;
            row.ResultCode = Cut(r.ResultCode, OpsCenterSentLog.ResultCodeMax)!;
            row.ResponseSummary = Cut(r.Summary, OpsCenterSentLog.ResponseSummaryMax);
            row.DurationMs = r.DurationMs;
        }
        var values = r.Settings;
        var notice = r.Notice;
        if (values.ContainsKey(OpsCenterKeys.LatestRelease) || notice is not null)
        {
            // 審查 M7：排程與「立即檢查」可能並行，回應亂序時以較晚送出的查詢（送出紀錄 Id 較大）為準，舊結果不覆蓋、不通知
            var seq = long.TryParse(await settings.GetValueAsync(OpsCenterKeys.LatestReleaseSeq, ct), NumberStyles.None, CultureInfo.InvariantCulture,
                out var s) ? s : 0;
            if (r.LogId < seq)
            {
                values = values.Where(kv => kv.Key != OpsCenterKeys.LatestRelease).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
                notice = null;
            }
            else
            {
                await settings.SetAsync(OpsCenterKeys.LatestReleaseSeq, r.LogId.ToString(CultureInfo.InvariantCulture), ct);
            }
        }
        await ApplyAsync(values, ct);
        if (notice is { } n && IsNewer(n.Version, await settings.GetValueAsync(OpsCenterKeys.NotifiedVersion, ct)))
        {
            await notifier.NotifyAsync(NotificationKinds.OpsUpdateAvailable, OpsCenterNotices.UpdateTitle,
                new Dictionary<string, object> { ["version"] = n.Version, ["security"] = n.Security ? "true" : "false" }, ct);
            await settings.SetAsync(OpsCenterKeys.NotifiedVersion, n.Version, ct);
        }
        await uow.CommitAsync(ct);
        return ServiceResult.Success();
    }

    public async Task<ServiceResult> Handle(SaveCenterSettingsRequest r, CancellationToken ct)
    {
        if (await LeaseLostAsync(r.Fence, ct)) return Lost();
        await ApplyAsync(r.Settings, ct);
        await uow.CommitAsync(ct);
        return ServiceResult.Success();
    }

    public async Task<ServiceResult> Handle(EnsureInstallationIdRequest r, CancellationToken ct)
    {
        if (await LeaseLostAsync(r.Fence, ct)) return Lost();
        if (await settings.GetValueAsync(OpsCenterKeys.InstallationId, ct) is { Length: > 0 } existing) return ServiceResult.Success(existing);
        // Guid.NewGuid 是 v4（隨機）；小寫、含連字號，與契約的格式相同
        var id = Guid.NewGuid().ToString("D");
        await settings.SetAsync(OpsCenterKeys.InstallationId, id, ct);
        await uow.CommitAsync(ct);
        return ServiceResult.Success(id);
    }

    public async Task<ServiceResult> Handle(SendTelemetryConsentNoticeRequest r, CancellationToken ct)
    {
        if (await LeaseLostAsync(r.Fence, ct)) return Lost();
        if (await settings.GetValueAsync(OpsCenterKeys.TelemetryConsent, ct) is not null) return ServiceResult.Success();
        await notifier.NotifyAsync(NotificationKinds.OpsTelemetryNotice, OpsCenterNotices.ConsentTitle,
            new Dictionary<string, object> { ["hours"] = (long)r.WaitHours }, ct);
        await settings.SetAsync(OpsCenterKeys.TelemetryConsent, time.GetUtcNow().UtcDateTime.ToString("O", CultureInfo.InvariantCulture), ct);
        await uow.CommitAsync(ct);
        return ServiceResult.Success();
    }

    private async Task ApplyAsync(IReadOnlyDictionary<string, string?> values, CancellationToken ct)
    {
        foreach (var (key, value) in values)
        {
            if (value is null) await settings.RemoveAsync(key, ct);
            else await settings.SetAsync(key, value, ct);
        }
    }

    private static string? Cut(string? s, int max) => s is null || s.Length <= max ? s : s[..max];

    /// <summary>版本比已通知的最高版本新（沒通知過、或舊值讀不懂時也算新）。</summary>
    private static bool IsNewer(string version, string? notified) =>
        Domain.Ops.SemanticVersion.TryParse(version, out var v)
        && (!Domain.Ops.SemanticVersion.TryParse(notified, out var last) || v.CompareTo(last) > 0);
}

/// <summary>
/// 維運中心的站內通知（新版本、回報等待期說明）：收件人照 <c>ops.alertRecipients</c>，解析為空時改送全部啟用中的系統管理員
/// （與維運事件通知同一個安全網）。DataJson 帶標題代碼與參數，鈴鐺依讀者語系組字；快照用系統預設語系。
/// </summary>
public sealed class OpsCenterNotifier(
    INotificationRepository notifications, IPermissionRepository permissions, IPolicyReader policies, RecipientResolver recipients,
    IBusinessTime time, LocaleRegistry registry, Common.Localization.IMessageCatalog messages, ILogger<OpsCenterNotifier> logger)
{
    public async Task NotifyAsync(string kind, string titleKey, IReadOnlyDictionary<string, object> titleParams, CancellationToken ct)
    {
        var to = await recipients.ResolveAsync(await policies.ListAsync(PolicyCatalog.OpsAlertRecipients, null, ct), ct);
        if (to.Count == 0)
        {
            logger.LogWarning("維運中心通知對象政策 ops.alertRecipients 解析為空，改通知全部系統管理員（{Kind}）", kind);
            to = (await permissions.ListUsersAsync(ct)).Where(u => u.IsActive && u.IsSystemAdmin).Select(u => u.UserId).ToList();
        }
        var data = JsonSerializer.Serialize(new Dictionary<string, object?> { ["titleKey"] = titleKey, ["params"] = titleParams });
        var def = await policies.ChoiceAsync(PolicyCatalog.LocaleDefault, null, ct);
        var snapshot = Incidents.IncidentTitles.Snapshot(messages, registry.ContextFor(def, def), titleKey, titleParams);
        foreach (var userId in to.Distinct(StringComparer.Ordinal))
            notifications.Add(new Notification
            {
                UserId = userId, Kind = kind, TitleSnapshot = snapshot, Link = OpsCenterNotices.Link, SourceType = OpsCenterNotices.SourceType,
                DataJson = data, CreatedTime = time.Now,
            });
    }
}
