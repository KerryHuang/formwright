using DynamicModules.Application.Dynamic.OpsService;
using DynamicModules.Application.Dynamic.OpsService.Center;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.DemoService;

/// <summary>
/// Demo 站的維運中心種子（O3 設計 §13.4）：同意標記 <c>demo</c>（Demo 站視為已同意，不走等待期）、安裝識別碼，
/// 以及「最近送出內容」兩筆歷史——一筆 <c>accepted</c>、一筆 <c>rateLimited</c>（含 Retry-After），失敗分支一進分頁就看得到。
/// 只在 Demo 站（<c>Demo:LoginEnabled</c>）由 <see cref="Commands.GenerateDemoData.GenerateDemoDataHandler"/> 呼叫，而且部署標籤要是
/// <c>demo</c>（<c>OpsCenter:Label</c>，2026-12-08 domain-advisor 分流）：客戶安裝按「產生 Demo 資料」不寫同意標記，不能因此略過升級客戶的等待期。
/// </summary>
public sealed class DemoOpsCenter(
    ISystemSettingRepository settings, IOpsCenterSentLogRepository sentLog, IOpsEnvironment env, IDatabaseInfo database, IRuntimeFacts runtime,
    IOpsCenterClient client, IProductRouteCatalog routes, TimeProvider time)
{
    public async Task ApplyAsync(CancellationToken ct)
    {
        if (client.Label != "demo") return;
        var now = time.GetUtcNow().UtcDateTime;
        var installationId = await settings.GetValueAsync(OpsCenterKeys.InstallationId, ct) ?? Guid.NewGuid().ToString("D");
        await settings.SetAsync(OpsCenterKeys.InstallationId, installationId, ct);
        await settings.SetAsync(OpsCenterKeys.TelemetryConsent, OpsCenterKeys.ConsentDemo, ct);

        var product = new TelemetryPayload.Product(installationId, "demo", env.Version, env.Commit, database.Provider, runtime.Os, runtime.Container);
        var accepted = TelemetryPayload.Build(product, [Sample("a1b2c3d4e5f60718", IncidentSource.Server, now.AddDays(-1), "InvalidOperationException",
            "api/v3/dynamic/modules/{key}/records")], routes.IsProductRoute)!;
        var limited = TelemetryPayload.Build(product, [Sample("0f1e2d3c4b5a6978", IncidentSource.Client, now.AddHours(-3), "TypeError",
            "/dynamic/:moduleKey")], routes.IsProductRoute)!;
        sentLog.Add(new OpsCenterSentLog
        {
            SentUtc = now.AddDays(-1).AddMinutes(5), Kind = OpsCenterSentLog.KindTelemetry, Endpoint = OpsCenterTelemetry.TelemetryPath,
            PayloadJson = accepted.Json, ItemCount = accepted.Count, HttpStatus = 202, ResultCode = "accepted", ResponseSummary = "accepted=1",
            DurationMs = 180,
        });
        sentLog.Add(new OpsCenterSentLog
        {
            SentUtc = now.AddHours(-2), Kind = OpsCenterSentLog.KindTelemetry, Endpoint = OpsCenterTelemetry.TelemetryPath,
            PayloadJson = limited.Json, ItemCount = limited.Count, HttpStatus = 429, ResultCode = "rateLimited",
            ResponseSummary = "code=rateLimited retryAfter=60", DurationMs = 95,
        });
    }

    /// <summary>示範用的產品缺陷（只在記憶體組回報原文，不寫事件表）。</summary>
    private static OpsIncident Sample(string fingerprint, IncidentSource source, DateTime lastSeen, string name, string route) => new()
    {
        Fingerprint = fingerprint, FingerprintVersion = 1, Source = source, Category = IncidentCategory.Defect,
        TitleParamsJson = OpsService.Incidents.IncidentTitles.ToJson(source == IncidentSource.Server
            ? OpsService.Incidents.IncidentTitles.Server(name, route, null)
            : OpsService.Incidents.IncidentTitles.Client(name, route, null)),
        Route = route, OccurrenceCount = 2, FirstSeenUtc = lastSeen.AddHours(-1), LastSeenUtc = lastSeen,
        FirstVersion = "1.0.0", LastVersion = "1.0.0",
    };
}
