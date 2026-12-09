using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.OpsService.Incidents;
using DynamicModules.Application.Dynamic.OpsService.Scheduling;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Ops;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DynamicModules.Application.Dynamic.OpsService.Center;

/// <summary>
/// 排程工作 <c>ops.telemetry</c>（O3 設計 §7.3、§8.2、§12.2）：地端版每一輪先查新版本、再送匿名回報。
/// 雲端版照註冊（排程器表要有一列，換版別不必補列），一輪直接結束。
/// </summary>
public sealed class OpsCenterTelemetryJob : IScheduledJob
{
    public const string JobKey = "ops.telemetry";

    public string Key => JobKey;

    public PolicyDefinition Interval => PolicyCatalog.OpsTelemetryIntervalMinutes;

    public async Task<JobOutcome> RunAsync(JobRunContext context, CancellationToken ct)
    {
        if (context.Services.GetRequiredService<IOpsEnvironment>().Edition != PolicyDefinition.OnPremEdition)
            return new JobOutcome(ScheduledJobStatus.Succeeded);
        await context.Services.GetRequiredService<OpsCenterTelemetry>().RunRoundAsync(context.Fence, ct);
        return new JobOutcome(ScheduledJobStatus.Succeeded);
    }
}

/// <summary>一次新版本查詢的結果（「立即檢查」回給畫面）。</summary>
public sealed record UpdateCheckOutcome(string ResultCode, LatestRelease? Latest);

/// <summary>比目前新的最新版本（存在 <c>opsCenter.latestRelease</c>）；<see cref="Security"/>＝比目前新的版本裡有沒有安全修正。</summary>
public sealed record LatestRelease(string Version, string PublishedUtc, string? NotesUrl, bool Security, DateTime CheckedUtc)
{
    public static LatestRelease? Parse(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<LatestRelease>(json, Web);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public string ToJson() => JsonSerializer.Serialize(this, Web);

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
}

/// <summary>
/// 送出流程（每一步的寫入各自一個交易，HTTP 不在交易內；先寫原文再送，§7.3 第 3 步）。
/// </summary>
public sealed class OpsCenterTelemetry(
    IOpsCenterClient client, IOpsEnvironment env, IDatabaseInfo database, IRuntimeFacts runtime, CachedSystemPolicy policy,
    ISystemSettingRepository settings, IOpsIncidentRepository incidents, ISender sender, IIncidentInbox inbox, TimeProvider time,
    IProductRouteCatalog routes, ILogger<OpsCenterTelemetry> logger)
{
    /// <summary>
    /// 不匿名回報的事件（審查建議 r2）：回報機制自己開的「回報被拒收／不合格未送」事件本機照常記，但不送；
    /// 否則維運中心持續拒收時，每輪只剩這件事件被送出又被拒。處理者標示也不把它算成「已匿名回報」。
    /// </summary>
    public static readonly IReadOnlyCollection<string> NotReported = [IncidentTitles.TelemetryRejected];

    /// <summary>
    /// 沒經過精靈的安裝，從發出說明通知到第一份回報要等幾小時（O3-U2 主控裁決；寫死，交付說明列出待使用者確認）。
    /// </summary>
    public const int ConsentWaitHours = 24;

    public const string ReleasesPath = "/v1/releases", TelemetryPath = "/v1/telemetry";

    public async Task RunRoundAsync(Func<JobLeaseFence?> fence, CancellationToken ct)
    {
        if (!client.PublicConfigured) return;
        if (await policy.BoolAsync(PolicyCatalog.OpsUpdateCheckEnabled, ct)) await CheckUpdateAsync(fence(), manual: false, ct);
        if (await policy.BoolAsync(PolicyCatalog.OpsTelemetryEnabled, ct)) await ReportAsync(fence, ct);
    }

    /// <summary>查版本清單（不帶任何參數，§8.2）、比對、記 <c>opsCenter.latestRelease</c>，有新版本時通知一次。</summary>
    public async Task<UpdateCheckOutcome> CheckUpdateAsync(JobLeaseFence? fence, bool manual, CancellationToken ct)
    {
        var logId = (long)Lease(await sender.Send(new BeginCenterSendRequest(fence, OpsCenterSentLog.KindUpdateCheck, ReleasesPath, null, 0), ct)).Data!;
        var reply = await client.GetReleasesAsync(ct);
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        UpdateNotice? notice = null;
        LatestRelease? latest = null;
        string code;
        string? summary;
        if (reply.Status == 200 && ParseReleases(reply.Body) is { } releases)
        {
            code = "accepted";
            if (!SemanticVersion.TryParse(env.Version, out var current))
            {
                // 開發版（沒注入版本）不比對、不寫新版本、不通知（O3-AC27）
                summary = "dev";
            }
            else
            {
                var newer = releases.Where(r => SemanticVersion.TryParse(r.Version, out var v) && v.CompareTo(current) > 0)
                    .OrderByDescending(r => { SemanticVersion.TryParse(r.Version, out var v); return v; }).ToList();
                if (newer.Count == 0)
                {
                    values[OpsCenterKeys.LatestRelease] = null;
                    summary = "upToDate";
                }
                else
                {
                    var top = newer[0];
                    latest = new LatestRelease(top.Version, top.PublishedUtc, top.NotesUrl, newer.Any(r => r.Security), time.GetUtcNow().UtcDateTime);
                    values[OpsCenterKeys.LatestRelease] = latest.ToJson();
                    notice = new UpdateNotice(latest.Version, latest.Security);
                    summary = $"latest={latest.Version} security={(latest.Security ? "true" : "false")}";
                }
            }
        }
        else
        {
            code = reply.Status == 200 ? "invalidPayload" : ResultCodeOf(reply);
            summary = Summary(reply);
            latest = LatestRelease.Parse(await settings.GetValueAsync(OpsCenterKeys.LatestRelease, ct));
        }
        var finish = new FinishCenterSendRequest(fence, logId, reply.Status, code, summary, reply.DurationMs, values, notice);
        Lease(manual ? await sender.Send(new FinishManualCheckRequest(finish), ct) : await sender.Send(finish, ct));
        return new UpdateCheckOutcome(code, latest);
    }

    /// <summary>匿名回報（§7.3 第 2–4 步）：同意等待期、Retry-After、水位之後的產品缺陷，沒有就不送。</summary>
    public async Task ReportAsync(Func<JobLeaseFence?> fence, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var consent = await settings.GetValueAsync(OpsCenterKeys.TelemetryConsent, ct);
        if (consent is null)
        {
            Lease(await sender.Send(new SendTelemetryConsentNoticeRequest(fence(), ConsentWaitHours), ct));
            return;
        }
        if (ConsentStartsAt(consent) is { } starts && now < starts) return;
        if (ParseUtc(await settings.GetValueAsync(OpsCenterKeys.RetryAfter, ct)) is { } retry && now < retry) return;

        var watermark = TelemetryCursor.Parse(await settings.GetValueAsync(OpsCenterKeys.TelemetryReportedThrough, ct));
        var candidates = await incidents.ListTelemetryCandidatesAsync(watermark?.Utc, watermark?.Id ?? 0, NotReported, TelemetryPayload.MaxItems, ct);
        if (candidates.Count == 0) return;
        var installationId = (string)Lease(await sender.Send(new EnsureInstallationIdRequest(fence()), ct)).Data!;
        var built = TelemetryPayload.Build(new TelemetryPayload.Product(installationId, client.Label, env.Version, env.Commit, database.Provider,
            runtime.Os, runtime.Container), candidates, routes.IsProductRoute);
        if (built is null || OpsCenterSchemas.FirstError(OpsCenterSchemas.Telemetry, built.Json) is { } localError && LocalReject(localError))
        {
            // 組不出合格的一份（不該發生）：不送、水位照推進（不每輪重試同一批）、開產品缺陷事件
            var through = built?.Through ?? TelemetryCursor.Of(candidates[^1]);
            Lease(await sender.Send(new SaveCenterSettingsRequest(fence(),
                new Dictionary<string, string?> { [OpsCenterKeys.TelemetryReportedThrough] = through.Format() }), ct));
            return;
        }

        var logId = (long)Lease(await sender.Send(new BeginCenterSendRequest(fence(), OpsCenterSentLog.KindTelemetry, TelemetryPath, built.Json,
            built.Count), ct)).Data!;
        var reply = await client.PostTelemetryAsync(built.Json, ct);
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        var code = reply.Status switch
        {
            202 => "accepted",
            _ => ResultCodeOf(reply),
        };
        switch (reply.Status)
        {
            case 202:
                values[OpsCenterKeys.TelemetryReportedThrough] = built.Through.Format();
                values[OpsCenterKeys.RetryAfter] = null;
                break;
            case 400:
                // 不推進也不重試同一批會每輪重送同一份壞資料：水位照推進，開產品缺陷事件（§7.3 回應表）
                values[OpsCenterKeys.TelemetryReportedThrough] = built.Through.Format();
                var path = BodyField(reply.Body, "path");
                logger.LogError("匿名回報被維運中心拒收（400），欄位 {Path}", path);
                Rejected(400, path);
                break;
            case 429 or 503 when reply.RetryAfter is { } wait:
                values[OpsCenterKeys.RetryAfter] = Iso(time.GetUtcNow().UtcDateTime + wait);
                break;
        }
        Lease(await sender.Send(new FinishCenterSendRequest(fence(), logId, reply.Status, code, Summary(reply), reply.DurationMs, values, null), ct));
    }

    /// <summary>本機 schema 驗證不合格：記 Error log、開事件；回 true 讓呼叫端不送。</summary>
    private bool LocalReject(string path)
    {
        logger.LogError("匿名回報組裝結果不合契約，沒有送出，欄位 {Path}", path);
        Rejected(null, path);
        return true;
    }

    /// <summary>產品缺陷事件 <c>ops.title.telemetryRejected</c>（§12.8）：參數只有 HTTP 狀態與契約的欄位路徑（不含值）。</summary>
    private void Rejected(int? status, string? path)
    {
        var p = new Dictionary<string, object>(StringComparer.Ordinal);
        if (status is { } s) p["status"] = (long)s;
        if (path is not null && System.Text.RegularExpressions.Regex.IsMatch(path, "^(/[A-Za-z0-9_]{1,50}){0,6}$")) p["path"] = path;
        inbox.Post(new IncidentSignal
        {
            Fingerprint = ErrorFingerprint.ForInfra("server", IncidentTitles.TelemetryRejected), Source = IncidentSource.Server,
            Category = IncidentCategory.Defect, Severity = IncidentSeverity.Warning, Code = "telemetryRejected",
            TitleKey = IncidentTitles.TelemetryRejected, TitleParams = p, OccurredUtc = time.GetUtcNow().UtcDateTime, Version = env.Version,
        });
    }

    /// <summary>同意狀態的開始送出時間：<c>wizard</c>、<c>demo</c> 立即；通知時間＋等待期；其他值視同剛通知（不送，fail closed）。</summary>
    public static DateTime? ConsentStartsAt(string consent) => consent switch
    {
        OpsCenterKeys.ConsentWizard or OpsCenterKeys.ConsentDemo => null,
        _ when ParseUtc(consent) is { } noticed => noticed.AddHours(ConsentWaitHours),
        _ => DateTime.MaxValue,
    };

    internal static DateTime? ParseUtc(string? text) =>
        DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var v)
            ? DateTime.SpecifyKind(v, DateTimeKind.Utc) : null;

    internal static string Iso(DateTime utc) => DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture);

    private sealed record ReleaseItem(string Version, string PublishedUtc, bool Security, string? NotesUrl);

    /// <summary>回應照 releases 契約驗過才用；不合格回 null（當成查詢失敗，不寫新版本）。</summary>
    private static List<ReleaseItem>? ParseReleases(string? body)
    {
        if (body is null) return null;
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }
        if (OpsCenterSchemas.FirstError(OpsCenterSchemas.Releases, node) is not null) return null;
        return node!["releases"]!.AsArray().Select(r => new ReleaseItem(
            r!["version"]!.GetValue<string>(), r["publishedUtc"]!.GetValue<string>(), r["security"]!.GetValue<bool>(),
            r["notesUrl"]?.GetValue<string>())).ToList();
    }

    private static readonly HashSet<string> KnownCodes = new(StringComparer.Ordinal)
    {
        "rateLimited", "quotaExceeded", "invalidPayload", "unknownKey", "keyRevoked", "badSignature", "clockSkew",
    };

    /// <summary>沒有回應時是 networkError／timeout；有回應時取回應的代碼（只收已知代碼），其他一律 serverError。</summary>
    internal static string ResultCodeOf(OpsCenterReply reply) =>
        reply.Status is null ? reply.Failure ?? OpsCenterReply.NetworkError
        : BodyField(reply.Body, "code") is { } c && KnownCodes.Contains(c) ? c
        : reply.Status switch { 429 => "rateLimited", 400 => "invalidPayload", _ => "serverError" };

    internal static string? Summary(OpsCenterReply reply)
    {
        var parts = new List<string>();
        if (BodyField(reply.Body, "code") is { } c && c.Length <= 50) parts.Add($"code={c}");
        if (BodyField(reply.Body, "path") is { } p && p.Length <= 200) parts.Add($"path={p}");
        if (BodyField(reply.Body, "accepted") is { } a) parts.Add($"accepted={a}");
        if (reply.RetryAfter is { } w) parts.Add($"retryAfter={(long)w.TotalSeconds}");
        return parts.Count == 0 ? null : string.Join(" ", parts);
    }

    /// <summary>回應 body 的頂層欄位（字串或數字）；不是 JSON 物件回 null。</summary>
    internal static string? BodyField(string? body, string name)
    {
        if (string.IsNullOrEmpty(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(name, out var v)
                ? v.ValueKind switch { JsonValueKind.String => v.GetString(), JsonValueKind.Number => v.GetRawText(), _ => null }
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ServiceResult Lease(ServiceResult r) =>
        r.IsSuccess ? r
        : r.Code == JobLeaseFence.LostCode ? throw new JobLeaseLostException(OpsCenterTelemetryJob.JobKey)
        : throw new InvalidOperationException($"維運中心寫入失敗：{r.Code}");
}
