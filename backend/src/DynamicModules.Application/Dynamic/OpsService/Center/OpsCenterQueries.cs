using System.Collections.Concurrent;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.OpsService.Center;

// 監控頁「維運中心」分頁的 API（O3 設計 §12.6、§13.1）：只給系統管理員。開關走既有的政策 API，不另開寫入口（鐵則 2 單一來源）。

public sealed record GetOpsCenterStatusRequest : IRequest<ServiceResult>, ISystemAdminRequest;
public sealed record ListOpsCenterSentRequest(long? BeforeId) : IRequest<ServiceResult>, ISystemAdminRequest;
public sealed record GetOpsCenterSentRequest(long Id) : IRequest<ServiceResult>, ISystemAdminRequest;
public sealed record CheckOpsCenterUpdateRequest : IRequest<ServiceResult>, ISystemAdminRequest;

/// <summary>最近一次送出（清單的一列，不含原文）。</summary>
public sealed record SentLogItem(long Id, DateTime SentUtc, string Kind, string Endpoint, int ItemCount, int? HttpStatus, string ResultCode,
    string? ResponseSummary, int? DurationMs)
{
    public static SentLogItem From(OpsCenterSentLog r) =>
        new(r.Id, r.SentUtc, r.Kind, r.Endpoint, r.ItemCount, r.HttpStatus, r.ResultCode, r.ResponseSummary, r.DurationMs);
}

public sealed record SentLogDetail(SentLogItem Item, string? PayloadJson);

public sealed record SentLogPage(IReadOnlyList<SentLogItem> Items, long? NextBeforeId);

/// <summary>
/// 匿名回報的狀態。<see cref="Consent"/>：<c>wizard</c>、<c>demo</c>、<c>waiting</c>（等待期中，<see cref="StartsAtUtc"/> 開始送；
/// 同意值讀不懂時也是這個，不送）、<c>noticed</c>（發過說明通知、等待期已過，照常送）、<c>notAsked</c>（還沒發說明通知）。
/// </summary>
public sealed record TelemetryStatus(bool Enabled, int IntervalMinutes, string Consent, DateTime? StartsAtUtc, string? InstallationId,
    DateTime? ReportedThroughUtc, DateTime? RetryAfterUtc, SentLogItem? LastSent);

/// <summary>新版本查詢的狀態；<see cref="IsDev"/> 時不比對（O3-AC27）。</summary>
public sealed record UpdateStatus(bool Enabled, string CurrentVersion, bool IsDev, LatestRelease? Latest, SentLogItem? LastCheck, int CheckCooldownSeconds);

/// <summary>
/// 雲端推送的狀態（o3c，§13.1）。<see cref="State"/>：<c>notConfigured</c>（部署設定不全）、<c>pending</c>（還沒推過）、<c>ok</c>、
/// <c>unreachable</c>（網路錯誤、逾時、429、503、其他伺服器錯誤）、<c>keyRejected</c>（金鑰無效或已撤銷、簽章不符）、
/// <c>clockSkew</c>（<see cref="ClockSkewSeconds"/>：本機比維運中心快幾秒）、<c>payloadRejected</c>（格式被拒，產品問題）。
/// 金鑰只顯示編號，不顯示金鑰。
/// </summary>
public sealed record PushStatus(bool Configured, string State, int IntervalMinutes, string? KeyId, DateTime? LastSuccessUtc,
    PushFailure? LastFailure, long? ClockSkewSeconds, SentLogItem? LastSent);

/// <summary>分頁狀態。<see cref="Configured"/>＝部署設定有維運中心網址（地端用）；<see cref="Push"/> 只有雲端版有。</summary>
public sealed record OpsCenterStatus(string Edition, bool Configured, string? Label, TelemetryStatus? Telemetry, UpdateStatus? Update,
    PushStatus? Push = null);

/// <summary>「立即檢查」的節流：同一管理員 <see cref="CooldownSeconds"/> 秒一次（技術限制，§17；只在本實例記憶體）。</summary>
public sealed class OpsCenterCheckThrottle(TimeProvider time)
{
    public const int CooldownSeconds = 60;
    private readonly ConcurrentDictionary<string, DateTime> last = new(StringComparer.Ordinal);

    /// <summary>可以檢查回 null 並記下時間；太快回剩幾秒。</summary>
    public int? TryEnter(string userId)
    {
        var now = time.GetUtcNow().UtcDateTime;
        while (true)
        {
            if (last.TryGetValue(userId, out var at))
            {
                var wait = CooldownSeconds - (now - at).TotalSeconds;
                if (wait > 0) return (int)Math.Ceiling(wait);
                if (last.TryUpdate(userId, now, at)) return null;
            }
            else if (last.TryAdd(userId, now)) return null;
        }
    }
}

public sealed class OpsCenterQueryHandlers(
    IOpsCenterClient client, IOpsEnvironment env, CachedSystemPolicy policy, ISystemSettingRepository settings, IOpsCenterSentLogRepository logs,
    TimeProvider time)
    : IRequestHandler<GetOpsCenterStatusRequest, ServiceResult>, IRequestHandler<ListOpsCenterSentRequest, ServiceResult>,
        IRequestHandler<GetOpsCenterSentRequest, ServiceResult>
{
    /// <summary>送出紀錄一頁幾筆（技術限制）。</summary>
    public const int PageSize = 50;

    public async Task<ServiceResult> Handle(GetOpsCenterStatusRequest request, CancellationToken ct) =>
        ServiceResult.Success(await OpsCenterStatusReader.ReadAsync(client, env, policy, settings, logs, time, ct));

    public async Task<ServiceResult> Handle(ListOpsCenterSentRequest request, CancellationToken ct)
    {
        var rows = await logs.ListAsync(request.BeforeId, PageSize + 1, ct);
        var page = rows.Take(PageSize).Select(SentLogItem.From).ToList();
        return ServiceResult.Success(new SentLogPage(page, rows.Count > PageSize ? page[^1].Id : null));
    }

    public async Task<ServiceResult> Handle(GetOpsCenterSentRequest request, CancellationToken ct) =>
        await logs.GetAsync(request.Id, ct) is { } row
            ? ServiceResult.Success(new SentLogDetail(SentLogItem.From(row), row.PayloadJson))
            : ServiceResult.NotFound(MessageRef.Of(MessageText.ResourceNotFound));
}

internal static class OpsCenterStatusReader
{
    public static async Task<OpsCenterStatus> ReadAsync(IOpsCenterClient client, IOpsEnvironment env, CachedSystemPolicy policy,
        ISystemSettingRepository settings, IOpsCenterSentLogRepository logs, TimeProvider time, CancellationToken ct)
    {
        if (env.Edition != PolicyDefinition.OnPremEdition)
            return new OpsCenterStatus(env.Edition, client.PublicConfigured, client.Label, null, null, await PushAsync(client, policy, settings, logs, ct));
        var consent = await settings.GetValueAsync(OpsCenterKeys.TelemetryConsent, ct);
        var starts = consent is null ? null : OpsCenterTelemetry.ConsentStartsAt(consent);
        var telemetry = new TelemetryStatus(
            await policy.BoolAsync(PolicyCatalog.OpsTelemetryEnabled, ct), await policy.IntAsync(PolicyCatalog.OpsTelemetryIntervalMinutes, ct),
            consent switch
            {
                null => "notAsked",
                OpsCenterKeys.ConsentWizard or OpsCenterKeys.ConsentDemo => consent,
                // 審查 S1：等待期過了就是照常送，不再顯示「某時間後開始」
                _ when starts is { } st && st != DateTime.MaxValue && time.GetUtcNow().UtcDateTime >= st => "noticed",
                _ => "waiting",
            },
            starts == DateTime.MaxValue ? null : starts,
            await settings.GetValueAsync(OpsCenterKeys.InstallationId, ct),
            TelemetryCursor.Parse(await settings.GetValueAsync(OpsCenterKeys.TelemetryReportedThrough, ct))?.Utc,
            OpsCenterTelemetry.ParseUtc(await settings.GetValueAsync(OpsCenterKeys.RetryAfter, ct)),
            await logs.LatestAsync(OpsCenterSentLog.KindTelemetry, ct) is { } t ? SentLogItem.From(t) : null);
        var isDev = !Domain.Ops.SemanticVersion.TryParse(env.Version, out _);
        var update = new UpdateStatus(
            await policy.BoolAsync(PolicyCatalog.OpsUpdateCheckEnabled, ct), env.Version, isDev,
            isDev ? null : LatestRelease.Parse(await settings.GetValueAsync(OpsCenterKeys.LatestRelease, ct)),
            await logs.LatestAsync(OpsCenterSentLog.KindUpdateCheck, ct) is { } u ? SentLogItem.From(u) : null,
            OpsCenterCheckThrottle.CooldownSeconds);
        return new OpsCenterStatus(env.Edition, client.PublicConfigured, client.Label, telemetry, update);
    }

    private static async Task<PushStatus> PushAsync(IOpsCenterClient client, CachedSystemPolicy policy, ISystemSettingRepository settings,
        IOpsCenterSentLogRepository logs, CancellationToken ct)
    {
        var result = await settings.GetValueAsync(OpsCenterKeys.LastPushResult, ct);
        var failure = PushFailure.Parse(await settings.GetValueAsync(OpsCenterKeys.LastPushFailure, ct));
        var state = !client.PushConfigured ? "notConfigured" : result switch
        {
            null => "pending",
            "accepted" or "unchanged" or "staleSnapshot" => "ok",
            "unknownKey" or "keyRevoked" or "badSignature" => "keyRejected",
            "clockSkew" => "clockSkew",
            "invalidPayload" => "payloadRejected",
            _ => "unreachable",
        };
        return new PushStatus(client.PushConfigured, state, await policy.IntAsync(PolicyCatalog.OpsCenterPushMinutes, ct),
            client.PushKeyId, OpsCenterTelemetry.ParseUtc(await settings.GetValueAsync(OpsCenterKeys.LastPushUtc, ct)), failure,
            state == "clockSkew" ? failure?.SkewSeconds : null,
            await logs.LatestAsync(OpsCenterSentLog.KindPush, ct) is { } p ? SentLogItem.From(p) : null);
    }
}

/// <summary>
/// 「立即檢查」（§12.6）：地端、有設定網址、開關開著；同一管理員 60 秒一次。查詢本身不在交易內，結果寫回時記稽核 <c>opsCenter.checkUpdate</c>。
/// 回傳更新後的分頁狀態。
/// </summary>
public sealed class CheckOpsCenterUpdateHandler(
    IOpsCenterClient client, IOpsEnvironment env, CachedSystemPolicy policy, ISystemSettingRepository settings, IOpsCenterSentLogRepository logs,
    OpsCenterTelemetry telemetry, OpsCenterCheckThrottle throttle, ICurrentUser user, TimeProvider time)
    : IRequestHandler<CheckOpsCenterUpdateRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(CheckOpsCenterUpdateRequest request, CancellationToken ct)
    {
        if (env.Edition != PolicyDefinition.OnPremEdition) return OpsCenterMessages.NotApplicable();
        if (!client.PublicConfigured) return OpsCenterMessages.NotConfigured();
        if (!await policy.BoolAsync(PolicyCatalog.OpsUpdateCheckEnabled, ct)) return OpsCenterMessages.UpdateCheckDisabled();
        if (throttle.TryEnter(user.UserId) is { } wait) return OpsCenterMessages.TooSoon(wait);
        await telemetry.CheckUpdateAsync(null, manual: true, ct);
        return ServiceResult.Success(await OpsCenterStatusReader.ReadAsync(client, env, policy, settings, logs, time, ct));
    }
}

/// <summary>錯誤代碼與訊息（四語在 <see cref="MessageText"/>）。</summary>
public static class OpsCenterMessages
{
    public const string NotConfiguredCode = "opsCenterNotConfigured", UpdateCheckDisabledCode = "opsCenterUpdateCheckDisabled",
        TooSoonCode = "opsCenterCheckTooSoon", NotApplicableCode = "opsCenterNotApplicable";

    public static ServiceResult NotConfigured() => ServiceResult.Conflict(MessageRef.Of(MessageText.OpsCenterNotConfigured), NotConfiguredCode);
    public static ServiceResult UpdateCheckDisabled() => ServiceResult.Conflict(MessageRef.Of(MessageText.OpsCenterUpdateCheckDisabled), UpdateCheckDisabledCode);
    public static ServiceResult NotApplicable() => ServiceResult.Conflict(MessageRef.Of(MessageText.OpsCenterNotApplicable), NotApplicableCode);
    public static ServiceResult TooSoon(int seconds) => ServiceResult.TooManyRequests(MessageRef.Of(MessageText.OpsCenterCheckTooSoon, seconds), TooSoonCode);
}
