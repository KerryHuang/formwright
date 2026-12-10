using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.OpsService.Center;
using DynamicModules.Application.Dynamic.OpsService.Incidents;
using DynamicModules.Application.Dynamic.OpsService.Scheduling;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Ops;
using DynamicModules.Domain.Repositories.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static DynamicModules.WebAPITests.Ops.OpsCenterKit;
using static DynamicModules.WebAPITests.Ops.OpsIncidentKit;
using static DynamicModules.WebAPITests.Ops.SchedulerTestKit;

namespace DynamicModules.WebAPITests.Ops;

/// <summary>
/// 雲端事件推送（O3 設計 §5、§12.5、§13.1；O3-AC12 產品端、AC15、AC19、AC31、AC35 雲端）：維運中心 client 用替身，
/// 排程工作 <c>ops.centerpush</c> 的一輪直接呼叫（AC19、AC31 經排程器）。雙跑集。
/// </summary>
[Trait("Category", "Postgres")]
public class OpsCenterPushTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 1, 0, 0, TimeSpan.Zero);
    /// <summary>維運設計 B09 的同一句：快照與送出紀錄都不能出現其中任何一段。</summary>
    private const string B09 = "客戶 王小明 token=abc123 fwp_0123456789abcdef 無法出貨";

    private readonly FakeOpsCenterClient _client = new();
    private readonly FakeOpsEnvironment _env = new("1.2.0", "Cloud");
    private readonly TestApp _app;

    public OpsCenterPushTests()
    {
        _app = new TestApp().WithOpsCenter(_client, _env);
        _app.CreateClient();
        SetTime(_app, T0);
    }

    public void Dispose() => _app.Dispose();

    private DateTime Now => _app.Time.GetUtcNow().UtcDateTime;

    private async Task Push()
    {
        await using var scope = _app.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<OpsCenterPush>().RunRoundAsync(() => null, CancellationToken.None);
    }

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

    private Task Seed(string name, IncidentSeverity severity = IncidentSeverity.Warning, string? message = null) => Record(_app, new IncidentSignal
    {
        Fingerprint = ErrorFingerprint.ForInfra("o3c-test", name), Source = IncidentSource.Server, Category = IncidentCategory.Defect,
        Severity = severity, Code = "System.InvalidOperationException", TitleKey = IncidentTitles.ServerError,
        TitleParams = IncidentTitles.Server("System.InvalidOperationException", "/api/v3/dynamic/modules/{key}/records", "sample_orders"),
        NormalizedMessage = message, ModuleKey = "sample_orders", Route = "/api/v3/dynamic/modules/{key}/records",
        OccurredUtc = Now, Version = "1.2.0", RequestId = "0HN7ABC:00000001",
        Sample = message is null ? null : new IncidentSampleData(Now, "0HN7ABC:00000001", "u-wang", "1.2.0", "/api/x", RawMessage: message,
            RawStack: "at DynamicModules.App.Foo.Handle() " + message, Browser: "Mozilla/5.0"),
    });

    private async Task<JsonElement> Status() => (await _app.AsUser().GetFromJsonAsync<JsonElement>(CenterBase)).GetProperty("push");

    private async Task<string> Handler(long id) =>
        (await _app.AsUser().GetFromJsonAsync<JsonElement>($"/api/v3/dynamic/system/ops/incidents/{id}")).GetProperty("handler").GetString()!;

    /// <summary>O3-AC15：快照原文與送出紀錄完全不含訊息原文；快照合契約；先寫原文再送。</summary>
    [Fact]
    public async Task Snapshot_NoRawText_ValidContract_AC15()
    {
        await Seed("server500", message: B09);
        await FlushIncidents(_app);
        string? stateWhilePosting = null;
        _client.Push = _ =>
        {
            stateWhilePosting = SentLogs().GetAwaiter().GetResult().LastOrDefault()?.ResultCode;
            return FakeOpsCenterClient.Reply(200, """{"code":"accepted","transitions":1}""");
        };

        await Push();

        _client.Pushed.Should().ContainSingle();
        var json = _client.Pushed[0];
        OpsCenterSchemas.PushError(json).Should().BeNull("快照合 push.v2.schema.json（含缺席證明的跨欄位限制）");
        foreach (var part in new[] { "王小明", "token=", "abc123 ", "fwp_", "無法出貨", "u-wang", "Mozilla" }) json.Should().NotContain(part);
        stateWhilePosting.Should().Be(OpsCenterSentLog.Sending, "送出前原文已寫");
        var log = (await SentLogs()).Single();
        log.Kind.Should().Be(OpsCenterSentLog.KindPush);
        log.PayloadJson.Should().Be(json, "一字不差");
        log.ResultCode.Should().Be("accepted");
        log.ItemCount.Should().Be(1);

        var body = JsonNode.Parse(json)!;
        body["schema"]!.GetValue<string>().Should().Be("fw.push.v2");
        body["absenceProof"]!["status"]!.GetValue<string>().Should().Be("complete", "O3D-AC11：送出原文帶證明狀態");
        body["instance"]!["version"]!.GetValue<string>().Should().Be("1.2.0");
        body["instance"]!["pushIntervalMinutes"]!.GetValue<int>().Should().Be(1, "政策「事件推送間隔」出廠 1 分鐘，隨快照送給維運中心（審查 S2）");
        body["resolved"]!.AsArray().Should().BeEmpty("第一次推送沒有水位，之前結案的不送");
        var item = body["open"]![0]!;
        item["moduleKey"]!.GetValue<string>().Should().Be("sample_orders");
        item["lastRequestId"]!.GetValue<string>().Should().Be("0HN7ABC:00000001");
        item["titleParams"]!.AsObject().Select(p => p.Key).Should().BeEquivalentTo("exceptionType", "route", "moduleKey");
        item.AsObject().Select(p => p.Key).Should().NotContain(["normalizedMessage", "frames", "sample"]);
        var settings = await Settings();
        settings[OpsCenterKeys.LastPushResult].Should().Be("accepted");
        settings.Should().ContainKey(OpsCenterKeys.LastPushUtc).And.ContainKey(OpsCenterKeys.PushedThrough);
    }

    /// <summary>§5.5：快照沒變的成功心跳不記送出紀錄；有結案時推一次 resolved、水位推進後不再送。</summary>
    [Fact]
    public async Task Unchanged_NotLogged_Resolved_SentOnce()
    {
        await Seed("server500");
        await Push();
        _app.Time.Advance(TimeSpan.FromMinutes(1));
        _client.Push = _ => FakeOpsCenterClient.Reply(200, """{"code":"unchanged"}""");
        await Push();
        _client.Pushed.Should().HaveCount(2);
        JsonNode.Parse(_client.Pushed[1])!["snapshotHash"]!.GetValue<string>()
            .Should().Be(JsonNode.Parse(_client.Pushed[0])!["snapshotHash"]!.GetValue<string>(), "內容沒變雜湊不變（generatedUtc 不算）");
        (await SentLogs()).Should().ContainSingle("沒變的成功心跳不記");

        var incident = (await Incidents(_app)).Single();
        _app.Time.Advance(TimeSpan.FromMinutes(1));
        (await _app.AsUser().PostAsJsonAsync($"/api/v3/dynamic/system/ops/incidents/{incident.Id}/resolve", new { expectedStatus = "open" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        // 審查 S4：結案不到緩衝秒數（60 秒）的先不送，下一輪才送
        _app.Time.Advance(TimeSpan.FromSeconds(30));
        _client.Push = _ => FakeOpsCenterClient.Reply(200, """{"code":"accepted"}""");
        await Push();
        JsonNode.Parse(_client.Pushed[2])!["resolved"]!.AsArray().Should().BeEmpty("結案才 30 秒，交易可能還沒全部提交");
        // 複審 r2 M1：緩衝內的結案算待送，維運中心先不把它判成消失
        JsonNode.Parse(_client.Pushed[2])!["resolvedPending"]!.GetValue<int>().Should().Be(1);
        JsonNode.Parse(_client.Pushed[0])!["resolvedPending"]!.GetValue<int>().Should().Be(0);
        _app.Time.Advance(TimeSpan.FromSeconds(31));
        await Push();
        var third = JsonNode.Parse(_client.Pushed[3])!;
        third["open"]!.AsArray().Should().BeEmpty();
        third["resolved"]!.AsArray().Select(r => (r!["fingerprint"]!.GetValue<string>(), r["reason"]!.GetValue<string>()))
            .Should().Equal((incident.Fingerprint, "manual"));
        third["resolvedPending"]!.GetValue<int>().Should().Be(0, "都送了");
        (await SentLogs()).Should().HaveCount(3, "快照有變（open 清空、再加上結案清單）就記");

        _app.Time.Advance(TimeSpan.FromMinutes(1));
        await Push();
        JsonNode.Parse(_client.Pushed[4])!["resolved"]!.AsArray().Should().BeEmpty("水位已推進");
    }

    /// <summary>
    /// §5.5 回應表：網路錯誤不推進水位、狀態「暫時無法連線」；同一個失敗連續發生只記一列；
    /// 400 開產品缺陷事件（參數只有狀態與欄位路徑）；金鑰被撤銷顯示 keyRejected；之後成功回到 ok、最近失敗保留。
    /// </summary>
    [Fact]
    public async Task Failures_ByResponse_LoggedOnChange()
    {
        await Seed("server500");
        _client.Push = _ => new OpsCenterReply(null, null, null, OpsCenterReply.NetworkError, 15000);
        await Push();
        _app.Time.Advance(TimeSpan.FromMinutes(1));
        await Push();
        (await SentLogs()).Select(l => l.ResultCode).Should().Equal("networkError");
        (await Status()).GetProperty("state").GetString().Should().Be("unreachable");
        (await Settings()).Should().NotContainKey(OpsCenterKeys.LastPushUtc);

        _client.Push = _ => FakeOpsCenterClient.Reply(400, """{"code":"invalidPayload","path":"/open/0/titleParams/route"}""");
        _app.Time.Advance(TimeSpan.FromMinutes(1));
        await Push();
        await FlushIncidents(_app);
        var rejected = (await Incidents(_app)).Single(i => i.TitleKey == IncidentTitles.CenterPushRejected);
        rejected.Category.Should().Be(IncidentCategory.Defect);
        rejected.TitleParamsJson.Should().Contain("/open/0/titleParams/route").And.Contain("400");
        (await Status()).GetProperty("state").GetString().Should().Be("payloadRejected");

        _client.Push = _ => FakeOpsCenterClient.Reply(401, """{"code":"keyRevoked"}""");
        _app.Time.Advance(TimeSpan.FromMinutes(1));
        await Push();
        var status = await Status();
        status.GetProperty("state").GetString().Should().Be("keyRejected");
        status.GetProperty("keyId").GetString().Should().Be("c-test-k1");
        status.GetRawText().Should().NotContain("pushKey\"", "不回金鑰");
        (await SentLogs()).Select(l => l.ResultCode).Should().Equal("networkError", "invalidPayload", "keyRevoked");

        _client.Push = _ => FakeOpsCenterClient.Reply(409, """{"code":"staleSnapshot"}""");
        _app.Time.Advance(TimeSpan.FromMinutes(1));
        await Push();
        status = await Status();
        status.GetProperty("state").GetString().Should().Be("ok", "409 staleSnapshot 當成功處理");
        status.GetProperty("lastFailure").GetProperty("code").GetString().Should().Be("keyRevoked");
        status.GetProperty("lastSuccessUtc").GetDateTime().Should().Be(Now);
        var successAt = status.GetProperty("lastSuccessUtc").GetDateTime();

        // 審查 S3：維運中心並行衝突回 503 conflict → 不是成功，下一輪重送（不推進水位、不更新最近成功）
        _client.Push = _ => FakeOpsCenterClient.Reply(503, """{"code":"conflict"}""");
        _app.Time.Advance(TimeSpan.FromMinutes(1));
        await Push();
        status = await Status();
        status.GetProperty("state").GetString().Should().Be("unreachable");
        status.GetProperty("lastSuccessUtc").GetDateTime().Should().Be(successAt);
    }

    /// <summary>
    /// 審查 S5：持續被 400 拒收時，「推送被拒」事件每輪次數加一，但雜湊不變、不每輪記一列；維運中心掛掉期間事件持續發生（快照每輪都變），
    /// 同一個失敗代碼也只記第一列、不先寫 sending；恢復成功而內容有變時補記一列。
    /// </summary>
    [Fact]
    public async Task SameFailure_NotLoggedEachRound_EvenWhenSnapshotChanges_S5()
    {
        await Seed("server500");
        _client.Push = _ => FakeOpsCenterClient.Reply(400, """{"code":"invalidPayload","path":"/open/0/route"}""");
        for (var n = 0; n < 3; n++)
        {
            await Push();
            await FlushIncidents(_app);
            _app.Time.Advance(TimeSpan.FromMinutes(1));
        }
        (await Incidents(_app)).Single(i => i.TitleKey == IncidentTitles.CenterPushRejected).OccurrenceCount.Should().Be(3);
        JsonNode.Parse(_client.Pushed[2])!["snapshotHash"]!.GetValue<string>()
            .Should().Be(JsonNode.Parse(_client.Pushed[1])!["snapshotHash"]!.GetValue<string>(), "拒收事件自己的次數變化不算快照有變");
        (await SentLogs()).Select(l => l.ResultCode).Should().Equal("invalidPayload");

        string? stateWhilePosting = "none";
        _client.Push = _ =>
        {
            stateWhilePosting = SentLogs().GetAwaiter().GetResult().LastOrDefault()?.ResultCode;
            return new OpsCenterReply(null, null, null, OpsCenterReply.NetworkError, 15000);
        };
        for (var n = 0; n < 3; n++)
        {
            await Seed("server500"); // 事件持續發生：快照每輪都變
            await FlushIncidents(_app);
            await Push();
            stateWhilePosting.Should().NotBe(OpsCenterSentLog.Sending, "上一輪已失敗時不先寫 sending");
            _app.Time.Advance(TimeSpan.FromMinutes(1));
        }
        (await SentLogs()).Select(l => l.ResultCode).Should().Equal("invalidPayload", "networkError");

        _client.Push = _ => FakeOpsCenterClient.Reply(200, """{"code":"accepted"}""");
        await Push();
        var logs = await SentLogs();
        logs.Select(l => l.ResultCode).Should().Equal("invalidPayload", "networkError", "accepted");
        logs[^1].PayloadJson.Should().Be(_client.Pushed[^1], "恢復後補記的是實際送出的原文");
    }

    /// <summary>複審 r2 S1：同一份快照第一次遇到網路錯誤、之後內容沒變而恢復成功，也補記一列成功（最近送出內容看得出已恢復）；再下一輪沒變就不記。</summary>
    [Fact]
    public async Task Recovered_SameContent_LoggedOnce_S1()
    {
        await Seed("server500");
        _client.Push = _ => new OpsCenterReply(null, null, null, OpsCenterReply.NetworkError, 15000);
        await Push();
        (await SentLogs()).Select(l => l.ResultCode).Should().Equal("networkError");

        _client.Push = _ => FakeOpsCenterClient.Reply(200, """{"code":"accepted"}""");
        _app.Time.Advance(TimeSpan.FromMinutes(1));
        await Push();
        JsonNode.Parse(_client.Pushed[1])!["snapshotHash"]!.GetValue<string>()
            .Should().Be(JsonNode.Parse(_client.Pushed[0])!["snapshotHash"]!.GetValue<string>(), "內容沒變");
        var logs = await SentLogs();
        logs.Select(l => l.ResultCode).Should().Equal("networkError", "accepted");
        logs[^1].PayloadJson.Should().Be(_client.Pushed[1]);

        _client.Push = _ => FakeOpsCenterClient.Reply(200, """{"code":"unchanged"}""");
        _app.Time.Advance(TimeSpan.FromMinutes(1));
        await Push();
        (await SentLogs()).Should().HaveCount(2, "恢復之後沒變的成功心跳照舊不記");
    }

    /// <summary>O3-AC12（產品端）：本機時鐘快 10 分鐘 → 401 clockSkew，記 Warning 帶時鐘差，分頁顯示約 600 秒。</summary>
    [Fact]
    public async Task ClockSkew_WarningAndStatus_AC12()
    {
        _client.Push = _ =>
        {
            var local = _app.Time.GetUtcNow().ToUnixTimeSeconds();
            return new OpsCenterReply(401, """{"code":"clockSkew"}""", null, null, 20, ServerTime: local - 600, SentTimestamp: local);
        };
        await Push();

        var status = await Status();
        status.GetProperty("state").GetString().Should().Be("clockSkew");
        status.GetProperty("clockSkewSeconds").GetInt64().Should().Be(600);
        _app.Logs.Records.Should().Contain(r => r.Level == LogLevel.Warning && r.Message.Contains("600"));
        (await SentLogs()).Single().ResponseSummary.Should().Contain("skew=600");
    }

    /// <summary>
    /// O3-AC19：地端即使推送有設定也不推，經排程器跑一輪回成功、替身沒收到呼叫。
    /// O3-AC31：空系統雲端經排程器跑一輪，推送空的 open[]、沒有例外。
    /// </summary>
    [Theory]
    [InlineData("OnPrem")]
    [InlineData("Cloud")]
    public async Task JobViaScheduler_OnPremSkips_CloudPushesEmpty_AC19_AC31(string edition)
    {
        _env.Edition = edition;
        var clock = new ManualClock(T0);
        var runner = Runner(_app, clock, _app.Services.GetServices<IScheduledJob>().Where(j => j.Key == OpsCenterPushJob.JobKey));
        await runner.EnsureJobsAsync(CancellationToken.None);
        await Update(_app, OpsCenterPushJob.JobKey, j => j.NextDueUtc = T0.UtcDateTime);
        await runner.TickAsync(CancellationToken.None);

        (await Row(_app, OpsCenterPushJob.JobKey)).LastStatus.Should().Be(ScheduledJobStatus.Succeeded);
        if (edition == "OnPrem")
        {
            _client.Pushed.Should().BeEmpty();
            (await SentLogs()).Should().BeEmpty();
            return;
        }
        _client.Pushed.Should().ContainSingle();
        var body = JsonNode.Parse(_client.Pushed[0])!;
        body["open"]!.AsArray().Should().BeEmpty();
        body["openTruncated"]!.GetValue<int>().Should().Be(0);
        OpsCenterSchemas.PushError(_client.Pushed[0]).Should().BeNull();
    }

    /// <summary>推送沒設定：工作照跑但不送；分頁顯示「未設定」與間隔；雲端沒有開關。</summary>
    [Fact]
    public async Task NotConfigured_NothingSent_StatusNotConfigured()
    {
        _client.PushConfigured = false;
        _client.PushKeyId = null;
        await Seed("server500");
        await Push();
        _client.Pushed.Should().BeEmpty();
        var status = await Status();
        status.GetProperty("state").GetString().Should().Be("notConfigured");
        status.GetProperty("intervalMinutes").GetInt32().Should().Be(1);

        _client.PushConfigured = true;
        (await Status()).GetProperty("state").GetString().Should().Be("pending", "還沒推過");
    }

    /// <summary>
    /// O3D-AC5、AC11、AC12（產品端）：政策「缺席證明指紋上限」從政策 API 取得（出廠 1000、範圍 1 到技術上界、只在雲端版）；
    /// 待送結案超過生效值時送 fingerprintLimitExceeded、兩個陣列空，正式結案照推進；調高後下一輪送完整證明、雜湊改變並記一列送出紀錄。
    /// 成功而沒變的心跳不記；記下的原文帶證明狀態。
    /// </summary>
    [Fact]
    public async Task ProofLimitPolicy_FallsBackAndRecovers_AC5_AC11_AC12()
    {
        const string Code = "ops.centerPushProofMaxFingerprints";
        var policyBase = "/api/v3/dynamic/system/policies";
        var item = (await _app.AsUser().GetFromJsonAsync<JsonElement>(policyBase)).EnumerateArray().Single(p => p.GetProperty("code").GetString() == Code);
        item.GetProperty("factory").GetInt32().Should().Be(1000);
        item.GetProperty("min").GetInt32().Should().Be(1);
        item.GetProperty("max").GetInt32().Should().Be(OpsCenterSchemas.PushProofMaxFingerprints);
        (await _app.AsUser().PutAsJsonAsync($"{policyBase}/{Code}", new { value = 0 })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _app.AsUser().PutAsJsonAsync($"{policyBase}/{Code}", new { value = OpsCenterSchemas.PushProofMaxFingerprints + 1 }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);

        await Seed("keep");
        await Seed("a");
        await Seed("b");
        await FlushIncidents(_app);
        _client.Push = _ => FakeOpsCenterClient.Reply(200, """{"code":"accepted"}""");
        await Push();
        _app.Time.Advance(TimeSpan.FromMinutes(1));
        _client.Push = _ => FakeOpsCenterClient.Reply(200, """{"code":"unchanged"}""");
        await Push();
        (await SentLogs()).Should().ContainSingle("沒變的成功心跳不記");

        var all = await Incidents(_app);
        var resolvedFps = new List<string>();
        foreach (var i in all.Where(i => i.Fingerprint != all.OrderBy(x => x.Id).First().Fingerprint))
        {
            (await _app.AsUser().PostAsJsonAsync($"/api/v3/dynamic/system/ops/incidents/{i.Id}/resolve", new { expectedStatus = "open" }))
                .StatusCode.Should().Be(HttpStatusCode.OK);
            resolvedFps.Add(i.Fingerprint);
        }
        (await _app.AsUser().PutAsJsonAsync($"{policyBase}/{Code}", new { value = 1 })).StatusCode.Should().Be(HttpStatusCode.OK);
        _app.Time.Advance(TimeSpan.FromSeconds(10));
        _client.Push = _ => FakeOpsCenterClient.Reply(200, """{"code":"accepted"}""");
        await Push();
        var over = JsonNode.Parse(_client.Pushed[^1])!;
        OpsCenterSchemas.PushError(_client.Pushed[^1]).Should().BeNull();
        over["absenceProof"]!["status"]!.GetValue<string>().Should().Be("fingerprintLimitExceeded", "兩件緩衝內待送結案，政策只允許 1 個指紋");
        over["absenceProof"]!["pendingResolvedFingerprints"]!.AsArray().Should().BeEmpty();
        over["resolvedPending"]!.GetValue<int>().Should().Be(2);
        (await SentLogs()).Last().PayloadJson.Should().Contain("\"fingerprintLimitExceeded\"");

        (await _app.AsUser().PutAsJsonAsync($"{policyBase}/{Code}", new { value = 2 })).StatusCode.Should().Be(HttpStatusCode.OK);
        _app.Time.Advance(TimeSpan.FromSeconds(10));
        await Push();
        var back = JsonNode.Parse(_client.Pushed[^1])!;
        back["absenceProof"]!["status"]!.GetValue<string>().Should().Be("complete");
        back["absenceProof"]!["pendingResolvedFingerprints"]!.AsArray().Select(f => f!.GetValue<string>()).Should()
            .Equal(resolvedFps.Order(StringComparer.Ordinal));
        back["snapshotHash"]!.GetValue<string>().Should().NotBe(over["snapshotHash"]!.GetValue<string>());
        (await SentLogs()).Should().HaveCount(3, "改了證明狀態與成員：記一列");

        // 過了緩衝：正式結案送出、水位推進，待送清空
        _app.Time.Advance(TimeSpan.FromSeconds(61));
        await Push();
        var done = JsonNode.Parse(_client.Pushed[^1])!;
        done["resolved"]!.AsArray().Select(r => r!["fingerprint"]!.GetValue<string>()).Should().BeEquivalentTo(resolvedFps);
        done["resolvedPending"]!.GetValue<int>().Should().Be(0);
        done["absenceProof"]!["status"]!.GetValue<string>().Should().Be("complete");
    }

    /// <summary>
    /// O3D-AC7（流程層；o3d r2 建議 3）：一輪推送對事件表只查一次（<c>ListForPushAsync</c>），明細、計數與缺席證明都從這份結果切出，
    /// 不另查補證明。讀完之後才發生的結案（A）與重開（R）不影響本輪快照、下一輪才反映；每一輪 A、R 都在
    /// open、resolved、省略未結、待送結案四個集合之一（或已在先前輪次正式結案送出），中間沒有裂縫。
    /// </summary>
    [Fact]
    public async Task OneRead_ChangesAfterRead_NextRound_NoGap_AC7()
    {
        var client = new FakeOpsCenterClient();
        using var app = new TestApp().WithOpsCenter(client, new FakeOpsEnvironment("1.2.0", "Cloud"));
        var probe = new ReadProbe.State();
        var calls = probe.Calls;
        var configure = app.ExtraServices;
        app.ExtraServices = s =>
        {
            configure?.Invoke(s);
            var original = s.Single(d => d.ServiceType == typeof(IOpsIncidentRepository));
            s.Remove(original);
            s.AddScoped(sp => ReadProbe.Wrap((IOpsIncidentRepository)ActivatorUtilities.CreateInstance(sp, original.ImplementationType!), probe));
        };
        app.CreateClient();
        SetTime(app, T0);
        DateTime Now() => app.Time.GetUtcNow().UtcDateTime;
        async Task Round()
        {
            calls.Clear();
            await using var scope = app.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<OpsCenterPush>().RunRoundAsync(() => null, CancellationToken.None);
        }
        async Task Resolve(string fingerprint) =>
            (await app.AsUser().PostAsJsonAsync($"{Base}/incidents/{(await Incident(app, fingerprint)).Id}/resolve", new { expectedStatus = "open" }))
                .StatusCode.Should().Be(HttpStatusCode.OK);
        static HashSet<string> Fps(JsonNode? list, string? field = "fingerprint") =>
            list!.AsArray().Select(n => field is null ? n!.GetValue<string>() : n![field]!.GetValue<string>()).ToHashSet();
        static bool Covered(JsonNode body, string fp) =>
            Fps(body["open"]).Contains(fp) || Fps(body["resolved"]).Contains(fp)
            || Fps(body["absenceProof"]!["omittedOpenFingerprints"], null).Contains(fp)
            || Fps(body["absenceProof"]!["pendingResolvedFingerprints"], null).Contains(fp);

        const string A = "00000000000a7a01", R = "00000000000a7b01";
        await Record(app, Defect(A, Now()));
        await Record(app, Defect(R, Now()));
        await FlushIncidents(app);
        await Round(); // 第一次推送沒有水位，之前結案的不送；先建立水位
        await Resolve(R);
        app.Time.Advance(TimeSpan.FromSeconds(61));
        await Round();
        var first = JsonNode.Parse(client.Pushed[^1])!;
        Fps(first["open"]).Should().Equal(A);
        Fps(first["resolved"]).Should().Equal([R], "R 已過緩衝，正式結案送出");
        calls.Should().Equal("ListForPushAsync");

        // 第二輪：讀完事件之後，A 結案、R 回歸重開
        probe.AfterRead = async () =>
        {
            await Resolve(A);
            await Record(app, Defect(R, Now()));
            await FlushIncidents(app);
        };
        app.Time.Advance(TimeSpan.FromMinutes(1));
        await Round();
        calls.Should().Equal(["ListForPushAsync"], "整輪只查一次事件，證明不另查");
        var second = JsonNode.Parse(client.Pushed[^1])!;
        OpsCenterSchemas.PushError(client.Pushed[^1]).Should().BeNull();
        second["absenceProof"]!["status"]!.GetValue<string>().Should().Be("complete");
        Fps(second["open"]).Should().Equal([A], "快照照讀到的那一刻：A 仍未結、R 已結案（上一輪送過）");
        (await Incident(app, A)).Status.Should().Be(IncidentStatus.Resolved);
        (await Incident(app, R)).Status.Should().NotBe(IncidentStatus.Resolved);

        // 第三輪：A 在緩衝內 → 待送；R 重開 → open
        app.Time.Advance(TimeSpan.FromSeconds(10));
        await Round();
        var third = JsonNode.Parse(client.Pushed[^1])!;
        Fps(third["open"]).Should().Equal(R);
        Fps(third["absenceProof"]!["pendingResolvedFingerprints"], null).Should().Equal(A);
        foreach (var body in new[] { second, third }) Covered(body, A).Should().BeTrue();
        Covered(third, R).Should().BeTrue();

        // 第四輪：過了緩衝，A 正式結案送出
        app.Time.Advance(TimeSpan.FromSeconds(61));
        await Round();
        var fourth = JsonNode.Parse(client.Pushed[^1])!;
        Fps(fourth["resolved"]).Should().Equal(A);
        Fps(fourth["open"]).Should().Equal(R);
        calls.Should().Equal("ListForPushAsync");
    }

    /// <summary>事件 repository 的代理：記下呼叫的方法；<c>ListForPushAsync</c> 讀完之後跑一次掛勾（模擬讀取後才提交的結案或重開）。</summary>
    public class ReadProbe : DispatchProxy
    {
        /// <summary>所有範圍共用：呼叫紀錄（掛勾執行期間的呼叫不算，那是模擬的另一個交易）、下一次讀完要跑的掛勾（跑一次就清掉）。</summary>
        internal sealed class State
        {
            public List<string> Calls { get; } = [];
            public Func<Task>? AfterRead { get; set; }
            public bool InHook { get; set; }
        }

        private IOpsIncidentRepository _target = null!;
        private State _state = null!;

        internal static IOpsIncidentRepository Wrap(IOpsIncidentRepository target, State state)
        {
            var proxy = Create<IOpsIncidentRepository, ReadProbe>();
            var probe = (ReadProbe)(object)proxy;
            (probe._target, probe._state) = (target, state);
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (!_state.InHook) lock (_state.Calls) _state.Calls.Add(method!.Name);
            var result = method!.Invoke(_target, args);
            return !_state.InHook && method.Name == nameof(IOpsIncidentRepository.ListForPushAsync) ? After((Task<List<OpsIncident>>)result!) : result;
        }

        private async Task<List<OpsIncident>> After(Task<List<OpsIncident>> read)
        {
            var rows = await read;
            if (_state.AfterRead is { } hook)
            {
                _state.AfterRead = null;
                _state.InHook = true;
                try { await hook(); }
                finally { _state.InHook = false; }
            }
            return rows;
        }
    }

    /// <summary>O3-AC35（雲端）：最近推送成功 5 分鐘前 → 產品缺陷「已回報廠商」；15 分鐘前 → 回到原文字。</summary>
    [Fact]
    public async Task Handler_ReportedVendor_AC35()
    {
        await Seed("server500");
        await Push();
        var id = (await Incidents(_app)).Single().Id;
        _app.Time.Advance(TimeSpan.FromMinutes(5));
        (await Handler(id)).Should().Be("reportedVendor");
        _app.Time.Advance(TimeSpan.FromMinutes(10));
        (await Handler(id)).Should().Be("contactVendor");

        await Push();
        (await Handler(id)).Should().Be("reportedVendor");
        _client.PushConfigured = false;
        (await Handler(id)).Should().Be("contactVendor", "推送沒設定時不標已回報");
    }
}
