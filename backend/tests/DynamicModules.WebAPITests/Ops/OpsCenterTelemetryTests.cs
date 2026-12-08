using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.OpsService.Center;
using DynamicModules.Application.Dynamic.OpsService.Incidents;
using DynamicModules.Application.Dynamic.OpsService.Scheduling;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Ops;
using DynamicModules.Domain.Policies;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Ops.OpsCenterKit;
using static DynamicModules.WebAPITests.Ops.OpsIncidentKit;
using static DynamicModules.WebAPITests.Ops.SchedulerTestKit;

namespace DynamicModules.WebAPITests.Ops;

/// <summary>
/// 地端匿名回報與新版本通知（O3 設計 §7、§8、§12；O3-AC20、21、24、26、27、29、30、31、35、36）：
/// 維運中心 client 用替身，排程工作 <c>ops.telemetry</c> 的一輪直接呼叫（排程器整合另有一案）。雙跑集。
/// </summary>
[Trait("Category", "Postgres")]
public class OpsCenterTelemetryTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 1, 0, 0, TimeSpan.Zero);
    private const string PolicyBase = "/api/v3/dynamic/system/policies";

    private readonly FakeOpsCenterClient _client = new();
    private readonly FakeOpsEnvironment _env = new("1.2.0");
    private readonly TestApp _app;

    public OpsCenterTelemetryTests()
    {
        _app = new TestApp().WithOpsCenter(_client, _env);
        _app.CreateClient();
        SetTime(_app, T0);
    }

    public void Dispose() => _app.Dispose();

    private DateTime Now => _app.Time.GetUtcNow().UtcDateTime;

    private async Task Consent(string value) =>
        (await Send(_app, new SaveCenterSettingsRequest(null, new Dictionary<string, string?> { [OpsCenterKeys.TelemetryConsent] = value })))
            .IsSuccess.Should().BeTrue();

    private async Task<Dictionary<string, string>> Settings()
    {
        await using var scope = _app.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<DynamicDbContext>().Set<SystemSetting>().AsNoTracking()
            .ToDictionaryAsync(s => s.Key, s => s.Value);
    }

    private async Task<List<OpsCenterSentLog>> SentLogs()
    {
        await using var scope = _app.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<DynamicDbContext>().Set<OpsCenterSentLog>().AsNoTracking()
            .OrderBy(l => l.Id).ToListAsync();
    }

    private async Task<List<Notification>> Notices(string kind)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<DynamicDbContext>().Set<Notification>().AsNoTracking()
            .Where(n => n.Kind == kind).OrderBy(n => n.Id).ToListAsync();
    }

    private async Task PutPolicy(string code, object? value)
    {
        var res = await _app.AsUser().PutAsJsonAsync($"{PolicyBase}/{code}", new { value });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    private static IncidentSignal Signal(string name, IncidentSource source, IncidentCategory category, DateTime at) => new()
    {
        Fingerprint = ErrorFingerprint.ForInfra("o3b-test", name), Source = source, Category = category, Severity = IncidentSeverity.Warning,
        Code = name,
        TitleKey = source == IncidentSource.Client ? IncidentTitles.ClientError : IncidentTitles.ServerError,
        TitleParams = source == IncidentSource.Client
            ? IncidentTitles.Client("TypeError", "/m/{key}", "secret_module")
            : IncidentTitles.Server("System.InvalidOperationException", "/api/x", "secret_module"),
        OccurredUtc = at, Version = "1.2.0", Frames = ["DynamicModules.App.Foo.Handle"],
    };

    private Task Seed(string name, IncidentSource source = IncidentSource.Server, IncidentCategory category = IncidentCategory.Defect,
        DateTime? at = null) => Record(_app, Signal(name, source, category, at ?? Now));

    private static readonly System.Text.RegularExpressions.Regex Uuid4 =
        new("^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$");

    /// <summary>O3-AC20：只送伺服器與前端的產品缺陷、只有白名單欄位、先寫 sending 再送、分頁看到的原文和送出的一字不差。</summary>
    [Fact]
    public async Task Report_OnlyProductDefects_Whitelist_RawLogged_AC20()
    {
        await Consent(OpsCenterKeys.ConsentWizard);
        await Seed("server500");
        await Seed("clientError", IncidentSource.Client);
        await Seed("configRule", IncidentSource.Config, IncidentCategory.Config);
        await Seed("diskLow", IncidentSource.Health, IncidentCategory.Infra);
        string? statusWhilePosting = null;
        _client.Telemetry = json =>
        {
            statusWhilePosting = SentLogs().GetAwaiter().GetResult().Last().ResultCode;
            return FakeOpsCenterClient.Reply(202, """{"accepted":2}""");
        };

        await RunRound(_app);

        _client.Posted.Should().ContainSingle();
        statusWhilePosting.Should().Be(OpsCenterSentLog.Sending, "送出前紀錄已寫");
        var body = JsonNode.Parse(_client.Posted[0])!;
        var items = body["items"]!.AsArray();
        items.Select(i => i!["source"]!.GetValue<string>()).Should().BeEquivalentTo("server", "client");
        foreach (var item in items)
        {
            item!.AsObject().Select(p => p.Key).Should().NotContain(["normalizedMessage", "moduleKey", "ruleKind", "requestId"]);
            item["lastSeenHour"]!.GetValue<string>().Should().EndWith(":00:00Z");
        }
        _client.Posted[0].Should().NotContain("secret_module");
        var installationId = body["installationId"]!.GetValue<string>();
        installationId.Should().MatchRegex(Uuid4.ToString());
        var settings = await Settings();
        installationId.Should().NotBe(settings.GetValueOrDefault(SystemSetting.InstanceId));
        settings[OpsCenterKeys.InstallationId].Should().Be(installationId);
        settings.Should().ContainKey(OpsCenterKeys.TelemetryReportedThrough);

        var logs = await SentLogs();
        logs.Select(l => l.Kind).Should().Equal(OpsCenterSentLog.KindUpdateCheck, OpsCenterSentLog.KindTelemetry);
        var sent = logs[1];
        sent.ResultCode.Should().Be("accepted");
        sent.ItemCount.Should().Be(2);
        sent.HttpStatus.Should().Be(202);
        sent.PayloadJson.Should().Be(_client.Posted[0]);

        var page = await _app.AsUser().GetFromJsonAsync<JsonElement>($"{CenterBase}/sent");
        page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetInt64()).Should().Equal(sent.Id, logs[0].Id);
        page.GetProperty("items")[0].TryGetProperty("payloadJson", out _).Should().BeFalse("清單不含原文");
        var detail = await _app.AsUser().GetFromJsonAsync<JsonElement>($"{CenterBase}/sent/{sent.Id}");
        detail.GetProperty("payloadJson").GetString().Should().Be(_client.Posted[0], "一字不差");

        // 下一輪：水位之後沒有新的就不送；同一件再發生才再送
        await RunRound(_app);
        _client.Posted.Should().HaveCount(1);
        _app.Time.Advance(TimeSpan.FromMinutes(5));
        await Seed("server500");
        await RunRound(_app);
        _client.Posted.Should().HaveCount(2);
        JsonNode.Parse(_client.Posted[1])!["items"]!.AsArray().Should().ContainSingle();
    }

    /// <summary>O3-AC21：關掉回報、只留新版本 → 沒有 POST，紀錄只有一筆 updateCheck。</summary>
    [Fact]
    public async Task TelemetryOff_UpdateOnly_AC21()
    {
        await Consent(OpsCenterKeys.ConsentWizard);
        await Seed("server500");
        await PutPolicy("ops.telemetryEnabled", false);

        await RunRound(_app);

        _client.Posted.Should().BeEmpty();
        _client.ReleaseCalls.Should().Be(1);
        (await SentLogs()).Select(l => l.Kind).Should().Equal(OpsCenterSentLog.KindUpdateCheck);
    }

    /// <summary>兩個開關都關：什麼都不送。網址沒設：什麼都不送。</summary>
    [Fact]
    public async Task BothOff_Or_NotConfigured_NothingSent()
    {
        await Consent(OpsCenterKeys.ConsentWizard);
        await Seed("server500");
        await PutPolicy("ops.telemetryEnabled", false);
        await PutPolicy("ops.updateCheckEnabled", false);
        await RunRound(_app);
        _client.ReleaseCalls.Should().Be(0);

        await PutPolicy("ops.telemetryEnabled", null);
        await PutPolicy("ops.updateCheckEnabled", null);
        _client.PublicConfigured = false;
        await RunRound(_app);
        _client.ReleaseCalls.Should().Be(0);
        _client.Posted.Should().BeEmpty();
        (await SentLogs()).Should().BeEmpty();
    }

    /// <summary>O3-AC24（產品端）：503 帶 Retry-After → 記下時間，之前的輪次不送回報、新版本照查；過了再送。</summary>
    [Fact]
    public async Task RetryAfter_SkipsReportsUntilThen_AC24()
    {
        await Consent(OpsCenterKeys.ConsentWizard);
        await Seed("server500");
        _client.Telemetry = _ => FakeOpsCenterClient.Reply(503, """{"code":"quotaExceeded"}""", TimeSpan.FromHours(2));

        await RunRound(_app);
        _client.Posted.Should().HaveCount(1);
        (await SentLogs()).Last().ResultCode.Should().Be("quotaExceeded");
        var settings = await Settings();
        settings.Should().ContainKey(OpsCenterKeys.RetryAfter);
        settings.Should().NotContainKey(OpsCenterKeys.TelemetryReportedThrough, "沒收下，水位不動");

        _client.Telemetry = _ => FakeOpsCenterClient.Reply(202, """{"accepted":1}""");
        _app.Time.Advance(TimeSpan.FromHours(1));
        await RunRound(_app);
        _client.Posted.Should().HaveCount(1, "Retry-After 之前不送");
        _client.ReleaseCalls.Should().Be(2, "新版本照查");

        _app.Time.Advance(TimeSpan.FromHours(1.5));
        await RunRound(_app);
        _client.Posted.Should().HaveCount(2);
        (await Settings()).Should().NotContainKey(OpsCenterKeys.RetryAfter);
    }

    /// <summary>400 拒收：水位照推進（不每輪重送同一份）、開產品缺陷事件，參數只有狀態與欄位路徑。</summary>
    [Fact]
    public async Task Rejected400_AdvancesWatermark_OpensIncident()
    {
        await Consent(OpsCenterKeys.ConsentWizard);
        await Seed("server500");
        _client.Telemetry = _ => FakeOpsCenterClient.Reply(400, """{"code":"invalidPayload","path":"/items/0/route"}""");

        await RunRound(_app);
        await IncidentInboxDrainFlush();

        (await Settings()).Should().ContainKey(OpsCenterKeys.TelemetryReportedThrough);
        var incident = (await Incidents(_app)).Single(i => i.TitleKey == IncidentTitles.TelemetryRejected);
        incident.Category.Should().Be(IncidentCategory.Defect);
        incident.TitleParamsJson.Should().Contain("/items/0/route").And.Contain("400");
        _client.Posted.Should().HaveCount(1);
        // 審查建議（r2）：被拒的那一批不重送；「回報被拒」事件本機留著，但不再被匿名回報（否則持續 400 時每輪都送一份自己製造的事件）
        _app.Time.Advance(TimeSpan.FromHours(7));
        await RunRound(_app);
        await IncidentInboxDrainFlush();
        _app.Time.Advance(TimeSpan.FromHours(7));
        await RunRound(_app);
        _client.Posted.Should().HaveCount(1);
        (await Incidents(_app)).Should().ContainSingle(i => i.TitleKey == IncidentTitles.TelemetryRejected);
    }

    private async Task IncidentInboxDrainFlush()
    {
        await using var scope = _app.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IncidentInboxDrain>().FlushAsync(CancellationToken.None);
    }

    /// <summary>O3-AC26：新版本只通知一次；總覽帶最新版本與安全修正。</summary>
    [Fact]
    public async Task NewRelease_NotifiedOnce_OverviewShowsIt_AC26()
    {
        _client.Releases = () => FakeOpsCenterClient.Reply(200, FakeOpsCenterClient.ReleasesJson(("1.2.1", false), ("1.3.0", true), ("1.1.0", true)));
        await RunRound(_app);
        await RunRound(_app);

        var latest = LatestRelease.Parse((await Settings())[OpsCenterKeys.LatestRelease])!;
        latest.Version.Should().Be("1.3.0");
        latest.Security.Should().BeTrue();
        var notices = await Notices(NotificationKinds.OpsUpdateAvailable);
        notices.Should().NotBeEmpty();
        notices.Select(n => n.UserId).Should().OnlyHaveUniqueItems("第二輪不再發");
        notices[0].DataJson.Should().Contain("1.3.0");
        notices[0].Link.Should().Be(OpsCenterNotices.Link);

        var overview = await _app.AsUser().GetFromJsonAsync<JsonElement>("/api/v3/dynamic/system/ops/overview");
        overview.GetProperty("latestRelease").GetProperty("version").GetString().Should().Be("1.3.0");
        overview.GetProperty("latestRelease").GetProperty("security").GetBoolean().Should().BeTrue();

        // 升到最新版後移除提示
        _env.Version = "1.3.0";
        await RunRound(_app);
        (await Settings()).Should().NotContainKey(OpsCenterKeys.LatestRelease);
    }

    /// <summary>只有安全修正在舊版本：不算含安全修正（只看比目前新的版本）。</summary>
    [Fact]
    public async Task SecurityOnlyInOlderRelease_NotFlagged()
    {
        _client.Releases = () => FakeOpsCenterClient.Reply(200, FakeOpsCenterClient.ReleasesJson(("1.2.1", false), ("1.1.0", true)));
        await RunRound(_app);
        LatestRelease.Parse((await Settings())[OpsCenterKeys.LatestRelease])!.Security.Should().BeFalse();
    }

    /// <summary>版本清單不合契約：當查詢失敗，不寫新版本。</summary>
    [Fact]
    public async Task InvalidReleases_NotApplied()
    {
        _client.Releases = () => FakeOpsCenterClient.Reply(200, """{"schema":"fw.releases.v1","releases":[{"version":"9.9.9"}]}""");
        await RunRound(_app);
        (await Settings()).Should().NotContainKey(OpsCenterKeys.LatestRelease);
        (await SentLogs()).Single().ResultCode.Should().Be("invalidPayload");
    }

    /// <summary>O3-AC27：開發版仍查版本清單（一筆紀錄），但不寫新版本、不通知；分頁狀態 isDev。</summary>
    [Fact]
    public async Task DevVersion_ChecksButDoesNotCompare_AC27()
    {
        _env.Version = "dev";
        _client.Releases = () => FakeOpsCenterClient.Reply(200, FakeOpsCenterClient.ReleasesJson(("1.3.0", true)));
        await RunRound(_app);

        _client.ReleaseCalls.Should().Be(1);
        (await SentLogs()).Should().ContainSingle(l => l.Kind == OpsCenterSentLog.KindUpdateCheck && l.ResultCode == "accepted");
        (await Settings()).Should().NotContainKey(OpsCenterKeys.LatestRelease);
        (await Notices(NotificationKinds.OpsUpdateAvailable)).Should().BeEmpty();
        var status = await _app.AsUser().GetFromJsonAsync<JsonElement>(CenterBase);
        status.GetProperty("update").GetProperty("isDev").GetBoolean().Should().BeTrue();
    }

    /// <summary>O3-AC29：精靈沒問過的安裝 → 先通知管理員，24 小時內不送（新版本照查），過了才送。</summary>
    [Fact]
    public async Task NotAsked_NoticeThenWait24h_AC29()
    {
        await Seed("server500");
        await RunRound(_app);
        var notices = await Notices(NotificationKinds.OpsTelemetryNotice);
        notices.Should().NotBeEmpty();
        notices[0].DataJson.Should().Contain("24");
        _client.Posted.Should().BeEmpty();
        var status = await _app.AsUser().GetFromJsonAsync<JsonElement>(CenterBase);
        status.GetProperty("telemetry").GetProperty("consent").GetString().Should().Be("waiting");

        _app.Time.Advance(TimeSpan.FromHours(23));
        await RunRound(_app);
        _client.Posted.Should().BeEmpty();
        _client.ReleaseCalls.Should().Be(2);
        (await Notices(NotificationKinds.OpsTelemetryNotice)).Should().HaveCount(notices.Count, "說明只發一次");

        _app.Time.Advance(TimeSpan.FromHours(2));
        await RunRound(_app);
        _client.Posted.Should().ContainSingle();
    }

    /// <summary>同意值讀不懂：fail closed，不送。</summary>
    [Fact]
    public async Task UnreadableConsent_NotSent()
    {
        await Consent("garbage");
        await Seed("server500");
        _app.Time.Advance(TimeSpan.FromDays(30));
        await RunRound(_app);
        _client.Posted.Should().BeEmpty();
    }

    /// <summary>O3-AC30：雲端版看不到三項地端政策、PUT 地端政策 409；地端 PUT 雲端政策 409；都沒寫入、沒稽核。</summary>
    [Fact]
    public async Task PoliciesByEdition_AC30()
    {
        var put = await _app.AsUser().PutAsJsonAsync($"{PolicyBase}/ops.centerPushMinutes", new { value = 5 });
        put.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await put.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString().Should().Be("policyNotApplicable");
        var onPrem = await _app.AsUser().GetFromJsonAsync<JsonElement>(PolicyBase);
        onPrem.EnumerateArray().Select(p => p.GetProperty("code").GetString()).Should()
            .Contain(["ops.telemetryEnabled", "ops.updateCheckEnabled", "ops.telemetryIntervalMinutes", "ops.centerSentLogRetentionDays"])
            .And.NotContain("ops.centerPushMinutes");

        _env.Edition = "Cloud";
        var cloud = await _app.AsUser().GetFromJsonAsync<JsonElement>(PolicyBase);
        cloud.EnumerateArray().Select(p => p.GetProperty("code").GetString()).Should()
            .Contain(["ops.centerPushMinutes", "ops.centerSentLogRetentionDays"])
            .And.NotContain(["ops.telemetryEnabled", "ops.updateCheckEnabled", "ops.telemetryIntervalMinutes"]);
        put = await _app.AsUser().PutAsJsonAsync($"{PolicyBase}/ops.telemetryEnabled", new { value = false });
        put.StatusCode.Should().Be(HttpStatusCode.Conflict);

        var settings = await Settings();
        settings.Should().NotContainKey("policy.ops.centerPushMinutes").And.NotContainKey("policy.ops.telemetryEnabled");
        await using var scope = _app.Services.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<DynamicDbContext>().Set<AuditLogEntry>().AsNoTracking()
            .AnyAsync(a => a.TargetId == "ops.centerPushMinutes" || a.TargetId == "ops.telemetryEnabled")).Should().BeFalse();
    }

    /// <summary>O3-AC31：空系統，地端經排程器跑 <c>ops.telemetry</c>：沒有事件就不送回報、照查新版本；雲端版一輪直接結束、沒有任何呼叫。</summary>
    [Theory]
    [InlineData("OnPrem")]
    [InlineData("Cloud")]
    public async Task EmptySystem_JobRuns_AC31(string edition)
    {
        _env.Edition = edition;
        await Consent(OpsCenterKeys.ConsentWizard);
        var clock = new ManualClock(T0);
        var runner = Runner(_app, clock, _app.Services.GetServices<IScheduledJob>().Where(j => j.Key == OpsCenterTelemetryJob.JobKey));
        await runner.EnsureJobsAsync(CancellationToken.None);
        await Update(_app, OpsCenterTelemetryJob.JobKey, j => j.NextDueUtc = T0.UtcDateTime);
        await runner.TickAsync(CancellationToken.None);

        var row = await Row(_app, OpsCenterTelemetryJob.JobKey);
        row.LastStatus.Should().Be(ScheduledJobStatus.Succeeded);
        _client.Posted.Should().BeEmpty();
        _client.ReleaseCalls.Should().Be(edition == "OnPrem" ? 1 : 0);
    }

    /// <summary>O3-AC35（地端）：回報開著、事件在水位之前 → 處理者「已匿名回報廠商」；之後 → 原文字；回報關掉 → 原文字。</summary>
    [Fact]
    public async Task Handler_ReportedAnon_AC35()
    {
        await Consent(OpsCenterKeys.ConsentWizard);
        await Seed("server500");
        await RunRound(_app);
        var reported = (await Incidents(_app)).Single(i => i.Code == "server500");
        (await Handler(reported.Id)).Should().Be("reportedAnon");

        _app.Time.Advance(TimeSpan.FromMinutes(5));
        await Seed("server501");
        var later = (await Incidents(_app)).Single(i => i.Code == "server501");
        (await Handler(later.Id)).Should().NotBe("reportedAnon");

        await PutPolicy("ops.telemetryEnabled", false);
        (await Handler(reported.Id)).Should().NotBe("reportedAnon");
    }

    private async Task<string> Handler(long id) =>
        (await _app.AsUser().GetFromJsonAsync<JsonElement>($"/api/v3/dynamic/system/ops/incidents/{id}")).GetProperty("handler").GetString()!;

    /// <summary>O3-AC36：送出紀錄依保留政策清理（出廠 30 天，改 7 天後 29 天前的也刪）。</summary>
    [Fact]
    public async Task SentLogRetention_AC36()
    {
        await using (var scope = _app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            db.Set<OpsCenterSentLog>().AddRange(
                new OpsCenterSentLog { SentUtc = Now.AddDays(-31), Kind = OpsCenterSentLog.KindTelemetry, Endpoint = "/v1/telemetry", ResultCode = "accepted" },
                new OpsCenterSentLog { SentUtc = Now.AddDays(-29), Kind = OpsCenterSentLog.KindUpdateCheck, Endpoint = "/v1/releases", ResultCode = "accepted" });
            await db.SaveChangesAsync();
        }
        var clock = new ManualClock(T0);
        var runner = Runner(_app, clock, _app.Services.GetServices<IScheduledJob>().Where(j => j.Key == "ops.upkeep"));
        await runner.EnsureJobsAsync(CancellationToken.None);
        await Update(_app, "ops.upkeep", j => j.NextDueUtc = T0.UtcDateTime);
        await runner.TickAsync(CancellationToken.None);
        (await SentLogs()).Select(l => l.Kind).Should().Equal(OpsCenterSentLog.KindUpdateCheck);

        await PutPolicy("ops.centerSentLogRetentionDays", 7);
        clock.Advance(TimeSpan.FromHours(2));
        await Update(_app, "ops.upkeep", j => j.NextDueUtc = T0.UtcDateTime);
        await runner.TickAsync(CancellationToken.None);
        (await SentLogs()).Should().BeEmpty();
    }

    /// <summary>「立即檢查」：成功記稽核；60 秒內重按 429；雲端、未設定網址、開關關閉 409；非系統管理員 403。</summary>
    [Fact]
    public async Task CheckUpdate_Api()
    {
        _client.Releases = () => FakeOpsCenterClient.Reply(200, FakeOpsCenterClient.ReleasesJson(("1.3.0", false)));
        (await _app.AsUser("sales01").PostAsync($"{CenterBase}/check-update", null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _app.AsUser("sales01").GetAsync(CenterBase)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _app.AsUser("sales01").GetAsync($"{CenterBase}/sent")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var ok = await _app.AsUser().PostAsync($"{CenterBase}/check-update", null);
        ok.StatusCode.Should().Be(HttpStatusCode.OK, await ok.Content.ReadAsStringAsync());
        (await ok.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("update").GetProperty("latest").GetProperty("version").GetString()
            .Should().Be("1.3.0");
        await using (var scope = _app.Services.CreateAsyncScope())
        {
            (await scope.ServiceProvider.GetRequiredService<DynamicDbContext>().Set<AuditLogEntry>().AsNoTracking()
                .CountAsync(a => a.Action == "opsCenter.checkUpdate")).Should().Be(1);
        }

        var tooSoon = await _app.AsUser().PostAsync($"{CenterBase}/check-update", null);
        tooSoon.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await tooSoon.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString().Should().Be(OpsCenterMessages.TooSoonCode);
        _client.ReleaseCalls.Should().Be(1);

        _app.Time.Advance(TimeSpan.FromSeconds(61));
        await PutPolicy("ops.updateCheckEnabled", false);
        await Conflict(OpsCenterMessages.UpdateCheckDisabledCode);
        await PutPolicy("ops.updateCheckEnabled", null);
        _client.PublicConfigured = false;
        await Conflict(OpsCenterMessages.NotConfiguredCode);
        _env.Edition = "Cloud";
        await Conflict(OpsCenterMessages.NotApplicableCode);
        _client.ReleaseCalls.Should().Be(1);
    }

    private async Task Conflict(string code)
    {
        var res = await _app.AsUser().PostAsync($"{CenterBase}/check-update", null);
        res.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString().Should().Be(code);
    }

    /// <summary>分頁狀態：地端帶兩張卡的狀態；未設定網址時 configured=false；雲端沒有地端的卡。</summary>
    [Fact]
    public async Task Status_ByEditionAndConfig()
    {
        var onPrem = await _app.AsUser().GetFromJsonAsync<JsonElement>(CenterBase);
        onPrem.GetProperty("edition").GetString().Should().Be("OnPrem");
        onPrem.GetProperty("configured").GetBoolean().Should().BeTrue();
        onPrem.GetProperty("telemetry").GetProperty("enabled").GetBoolean().Should().BeTrue();
        onPrem.GetProperty("telemetry").GetProperty("consent").GetString().Should().Be("notAsked");
        onPrem.GetProperty("telemetry").GetProperty("intervalMinutes").GetInt32().Should().Be(360);
        onPrem.GetProperty("update").GetProperty("currentVersion").GetString().Should().Be("1.2.0");
        onPrem.GetProperty("update").GetProperty("checkCooldownSeconds").GetInt32().Should().Be(OpsCenterCheckThrottle.CooldownSeconds);

        _client.PublicConfigured = false;
        (await _app.AsUser().GetFromJsonAsync<JsonElement>(CenterBase)).GetProperty("configured").GetBoolean().Should().BeFalse();

        _env.Edition = "Cloud";
        var cloud = await _app.AsUser().GetFromJsonAsync<JsonElement>(CenterBase);
        cloud.GetProperty("edition").GetString().Should().Be("Cloud");
        (cloud.TryGetProperty("telemetry", out var t) ? t.ValueKind : JsonValueKind.Null).Should().Be(JsonValueKind.Null, "雲端沒有匿名回報卡");
        (await _app.AsUser().GetAsync($"{CenterBase}/sent/999999")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>事件新開時寫進前三個產品呼叫框（O3 §12.3）；跳脫後超過 700 字從尾端少放，JSON 不被截斷。</summary>
    [Fact]
    public async Task Frames_StoredOnNewIncident_CappedAsWholeJson()
    {
        await Seed("server500");
        JsonSerializer.Deserialize<List<string>>((await Incidents(_app)).Single(i => i.Code == "server500").Frames!)
            .Should().Equal("DynamicModules.App.Foo.Handle");

        var wide = Signal("wide", IncidentSource.Server, IncidentCategory.Defect, Now) with
        {
            Frames = ["DynamicModules." + new string('a', 300), "DynamicModules." + new string('\u00e9', 190), "DynamicModules.C.D", "DynamicModules.E.F"],
        };
        await Record(_app, wide);
        var json = (await Incidents(_app)).Single(i => i.Code == "wide").Frames!;
        json.Length.Should().BeLessThanOrEqualTo(OpsIncident.FramesMax);
        var frames = JsonSerializer.Deserialize<List<string>>(json)!;
        frames.Should().NotBeEmpty().And.HaveCountLessThanOrEqualTo(3);
        frames[0].Length.Should().Be(OpsIncident.FrameMax);
    }

    /// <summary>Demo 站的種子（O3 §13.4）：同意標記 demo、兩筆送出紀錄（accepted、rateLimited），原文合契約、標籤 demo；分頁看得到。</summary>
    [Fact]
    public async Task DemoSeed_TwoSentLogs_ConsentDemo()
    {
        _client.Label = "demo";
        await using (var scope = _app.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<DynamicModules.Application.Dynamic.DemoService.DemoOpsCenter>().ApplyAsync(CancellationToken.None);
            await scope.ServiceProvider.GetRequiredService<DynamicDbContext>().SaveChangesAsync();
        }
        var settings = await Settings();
        settings[OpsCenterKeys.TelemetryConsent].Should().Be(OpsCenterKeys.ConsentDemo);
        settings[OpsCenterKeys.InstallationId].Should().MatchRegex(Uuid4.ToString());
        var logs = await SentLogs();
        logs.Select(l => l.ResultCode).Should().BeEquivalentTo("accepted", "rateLimited");
        foreach (var log in logs)
        {
            OpsCenterSchemas.TelemetryError(log.PayloadJson!).Should().BeNull();
            JsonNode.Parse(log.PayloadJson!)!["label"]!.GetValue<string>().Should().Be("demo");
        }
        var status = await _app.AsUser().GetFromJsonAsync<JsonElement>(CenterBase);
        status.GetProperty("telemetry").GetProperty("consent").GetString().Should().Be("demo");
        status.GetProperty("telemetry").GetProperty("lastSent").GetProperty("resultCode").GetString().Should().Be("rateLimited");
    }

    /// <summary>審查 M2：21 件同一個 LastSeenUtc，第一輪送 20 件，第二輪要送到第 21 件（水位是時間＋Id 的複合游標）。</summary>
    [Fact]
    public async Task SameLastSeen_21Incidents_AllSentAcrossRounds_M2()
    {
        await Consent(OpsCenterKeys.ConsentWizard);
        var at = Now;
        for (var n = 0; n < 21; n++) await Seed($"same{n}", at: at);
        _client.Telemetry = _ => FakeOpsCenterClient.Reply(202, """{"accepted":1}""");

        await RunRound(_app);
        _app.Time.Advance(TimeSpan.FromMinutes(1));
        await RunRound(_app);
        await RunRound(_app);

        _client.Posted.Should().HaveCount(2, "第三輪沒有新事件就不送");
        var counts = _client.Posted.Select(p => JsonNode.Parse(p)!["items"]!.AsArray().Count).ToList();
        counts.Should().Equal(20, 1);
        var sent = _client.Posted.SelectMany(p => JsonNode.Parse(p)!["items"]!.AsArray().Select(i => i!["fingerprint"]!.GetValue<string>())).ToList();
        sent.Should().OnlyHaveUniqueItems().And.HaveCount(21);
    }

    private static IncidentSignal Routed(string name, IncidentSource source, string? route, DateTime at, IReadOnlyList<string>? frames = null) => new()
    {
        Fingerprint = ErrorFingerprint.ForInfra("o3b-route", name), Source = source, Category = IncidentCategory.Defect, Severity = IncidentSeverity.Warning,
        Code = name, TitleKey = source == IncidentSource.Client ? IncidentTitles.ClientError : IncidentTitles.ServerError,
        TitleParams = source == IncidentSource.Client ? IncidentTitles.Client("TypeError", null, null) : IncidentTitles.Server("System.Exception", null, null),
        Route = route, OccurredUtc = at, Version = "1.2.0", Frames = frames ?? [],
    };

    /// <summary>
    /// 審查 M1：路由要是已登記的產品樣板才送（前端對照共用路由清單、伺服器對照實際端點），客戶自訂代碼段的路由送 null；
    /// 呼叫框要是產品程式碼的格式（伺服器 DynamicModules.*、前端「函式@產品資產.js」）。
    /// </summary>
    [Fact]
    public async Task Report_UnregisteredRouteAndForeignFrames_NotSent_M1()
    {
        await Consent(OpsCenterKeys.ConsentWizard);
        var serverRoute = _app.Services.GetRequiredService<Microsoft.AspNetCore.Routing.EndpointDataSource>().Endpoints
            .OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>().Select(e => e.RoutePattern.RawText).First(r => r == "api/v3/dynamic/system/ops/center");
        await Record(_app, Routed("clientKnown", IncidentSource.Client, "/dynamic/:moduleKey", Now, ["?@RecordForm.js"]));
        await Record(_app, Routed("clientPayroll", IncidentSource.Client, "/dynamic/payroll", Now, ["f@alice@example.org", "g@app.js", "?@app.js"]));
        await Record(_app, Routed("serverKnown", IncidentSource.Server, serverRoute, Now, ["DynamicModules.App.Foo.Handle", "System.Linq.Enumerable.First"]));
        await Record(_app, Routed("serverFake", IncidentSource.Server, "api/v3/dynamic/payroll/{id}", Now));
        _client.Telemetry = _ => FakeOpsCenterClient.Reply(202, """{"accepted":4}""");

        await RunRound(_app);

        var items = JsonNode.Parse(_client.Posted.Single())!["items"]!.AsArray().ToDictionary(
            i => i!["fingerprint"]!.GetValue<string>(), i => i!);
        string? RouteOf(string name) => items[ErrorFingerprint.ForInfra("o3b-route", name)]!["route"]?.GetValue<string>();
        List<string> FramesOf(string name) => items[ErrorFingerprint.ForInfra("o3b-route", name)]!["frames"]!.AsArray().Select(f => f!.GetValue<string>()).ToList();
        RouteOf("clientKnown").Should().Be("/dynamic/:moduleKey");
        RouteOf("clientPayroll").Should().BeNull("客戶自訂的模組代碼不是產品路由樣板");
        RouteOf("serverKnown").Should().Be(serverRoute);
        RouteOf("serverFake").Should().BeNull();
        FramesOf("clientKnown").Should().Equal("?@RecordForm.js");
        FramesOf("clientPayroll").Should().Equal("?@app.js");
        FramesOf("serverKnown").Should().Equal("DynamicModules.App.Foo.Handle");
        _client.Posted.Single().Should().NotContain("payroll").And.NotContain("alice");
    }

    /// <summary>
    /// 審查 M7：兩次版本查詢亂序完成（後送出的先寫回 1.4.0、先送出的後寫回 1.3.0），最新版本不倒退、1.3.0 不通知；
    /// 下一輪再查到 1.4.0 也不重複通知；之後出 1.5.0 才再通知。
    /// </summary>
    [Fact]
    public async Task StaleUpdateCheck_NoRollback_NoRenotify_M7()
    {
        async Task<long> Begin() => (long)(await Send(_app, new BeginCenterSendRequest(null, OpsCenterSentLog.KindUpdateCheck,
            OpsCenterTelemetry.ReleasesPath, null, 0))).Data!;
        FinishCenterSendRequest Finish(long id, string v) => new(null, id, 200, "accepted", $"latest={v}", 5,
            new Dictionary<string, string?> { [OpsCenterKeys.LatestRelease] = new LatestRelease(v, "2026-12-08T00:00:00Z", null, false, Now).ToJson() },
            new UpdateNotice(v, false));
        var older = await Begin();
        var newer = await Begin();

        (await Send(_app, Finish(newer, "1.4.0"))).IsSuccess.Should().BeTrue();
        (await Send(_app, Finish(older, "1.3.0"))).IsSuccess.Should().BeTrue();

        LatestRelease.Parse((await Settings())[OpsCenterKeys.LatestRelease])!.Version.Should().Be("1.4.0");
        var notices = await Notices(NotificationKinds.OpsUpdateAvailable);
        notices.Should().NotBeEmpty().And.OnlyContain(n => n.DataJson!.Contains("1.4.0"));
        var count = notices.Count;

        _client.Releases = () => FakeOpsCenterClient.Reply(200, FakeOpsCenterClient.ReleasesJson(("1.4.0", false)));
        await RunRound(_app);
        (await Notices(NotificationKinds.OpsUpdateAvailable)).Should().HaveCount(count, "同一個版本只通知一次");

        _client.Releases = () => FakeOpsCenterClient.Reply(200, FakeOpsCenterClient.ReleasesJson(("1.5.0", false), ("1.4.0", false)));
        _app.Time.Advance(TimeSpan.FromHours(7));
        await RunRound(_app);
        (await Notices(NotificationKinds.OpsUpdateAvailable)).Should().HaveCount(count * 2).And.Contain(n => n.DataJson!.Contains("1.5.0"));
    }

    /// <summary>審查 S1：升級客戶的等待期（通知後 24 小時）內顯示 waiting，過了顯示 noticed（照常送），不再顯示「某時間後開始」。</summary>
    [Fact]
    public async Task ConsentStatus_WaitingThenNoticed_S1()
    {
        await Consent(Now.AddHours(-1).ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        var status = await _app.AsUser().GetFromJsonAsync<JsonElement>(CenterBase);
        status.GetProperty("telemetry").GetProperty("consent").GetString().Should().Be("waiting");

        await Consent(Now.AddHours(-48).ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        status = await _app.AsUser().GetFromJsonAsync<JsonElement>(CenterBase);
        status.GetProperty("telemetry").GetProperty("consent").GetString().Should().Be("noticed");
    }

    /// <summary>domain-advisor 分流（2026-12-08）：Demo 種子只在部署標籤是 demo 時寫（同意值、送出紀錄都不寫），Demo 登入開著但標籤不是 demo 也不寫。</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("dev")]
    public async Task DemoSeed_NotDemoLabel_NothingWritten(string? label)
    {
        _client.Label = label;
        await using (var scope = _app.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<DynamicModules.Application.Dynamic.DemoService.DemoOpsCenter>().ApplyAsync(CancellationToken.None);
            await scope.ServiceProvider.GetRequiredService<DynamicDbContext>().SaveChangesAsync();
        }
        (await Settings()).Should().NotContainKey(OpsCenterKeys.TelemetryConsent);
        (await SentLogs()).Should().BeEmpty();
    }
}
