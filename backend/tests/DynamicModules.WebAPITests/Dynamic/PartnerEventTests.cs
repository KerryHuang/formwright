using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using P = DynamicModules.WebAPITests.Dynamic.AppTestPackagesPartnerEvent;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>夥伴觸發事件、eachWhere、$row、列層級事實鎖例外（s2e 設計 §4.10、§4.13；驗收 T-B1(1)(5)(6)(7)、T-B4、T-B6、T-42）。</summary>
[Trait("Category", "Postgres")]
public class PartnerEventTests : PartnerEventTestKit
{
    private async Task<(long A, long B, long Empty)> KindsAsync() =>
        (await KindAsync("甲", "建", "A"), await KindAsync("乙", "建", "B"), await KindAsync("甲", null, "C"));

    private List<(long Id, JsonElement Values)> Jobs() => Rows(P.Job);

    private async Task<long?> JobRefAsync(JsonElement values, string label)
    {
        var key = await KeyAsync(P.Job, label);
        return values.TryGetProperty(key, out var v) && v.ValueKind != JsonValueKind.Null ? long.Parse(v.ToString()) : null;
    }

    // ---- T-B1：格式與宣告 ----

    [Fact]
    public async Task Package_Format16WithNewKeys_Rejected()   // T-B1(1)：格式 16 帶 eachWhere、$row、夥伴來源 → 整份拒絕
    {
        var body = await RejectedAsync(P.XPackage(toZ: false, formatVersion: 16));
        body.Should().Contain("formatVersion 17 才支援 eachWhere").And.Contain("formatVersion 17 才支援 $row").And.Contain("formatVersion 17 才支援夥伴來源的事件");
    }

    [Fact]
    public async Task Package_PartnerEventShape_Rejected()   // T-B1(5)(6)
    {
        // 效果不是 create
        (await RejectedAsync(P.XPackage(toZ: false, events: P.MakeEvent(effect:
            """{ "code": "upd", "kind": "update", "target": "job", "via": "test-pe-y/req.no", "set": [ { "to": "job.note", "const": "x" } ] }"""))))
            .Should().Contain("夥伴觸發事件只能新增（create）擁有者自己的模組");
        // 目標是夥伴模組
        (await RejectedAsync(P.XPackage(toZ: false, events: P.MakeEvent(effect:
            """{ "code": "mk", "kind": "create", "target": "test-pe-y/req", "set": [ { "to": "test-pe-y/req.no", "const": "x" } ] }"""))))
            .Should().Contain("夥伴觸發事件只能新增（create）擁有者自己的模組");
        // 來源模組不在 with[].modules
        (await RejectedAsync(P.XPackage(toZ: false, events: P.MakeEvent(source: "test-pe-y/other")))).Should().Contain("沒有列在 with[test-pe-y].modules");
        // 一般事件（積木包 events）不收夥伴符號
        var plainEvent = AppTestPackagesTraceTotal.Swap(P.XPackage(toZ: false, events: ""), "\"ledgers\":", $"\"events\": [ {P.MakeEvent()} ], \"ledgers\":");
        (await RejectedAsync(plainEvent)).Should().Contain("只有整合事件的來源可以是夥伴模組");
        // eachWhere 用在沒有 each 的效果
        (await RejectedAsync(P.XPackage(toZ: false, events: P.MakeEvent(effect:
            """{ "code": "mk", "kind": "create", "target": "job", "eachWhere": [ { "field": "test-pe-y/kind.type", "in": ["a"] } ], "set": [ { "to": "job.note", "const": "x" } ] }"""))))
            .Should().Contain("eachWhere: 只能用在有 each 的 create 效果");
        // $row 寫到不是 lineTrace 的欄位
        (await RejectedAsync(P.XPackage(toZ: false, events: P.MakeEvent(effect:
            """{ "code": "mk", "kind": "create", "target": "job", "each": "test-pe-y/req-line", "set": [ { "to": "job.req", "from": { "side": "line", "field": "$row" } } ] }"""))))
            .Should().Contain("$row 只能寫到指向 test-pe-y/req-line 的明細追溯欄位");
        // onEmpty 不認得
        (await RejectedAsync(P.XPackage(toZ: false, events: P.MakeEvent(eachWhere: """[ { "via": "test-pe-y/req-line.kind", "field": "test-pe-y/kind.type", "in": ["a"], "onEmpty": "nope" } ]"""))))
            .Should().Contain("onEmpty: 只能是 skip 或 fail");
    }

    [Fact]
    public async Task Package_NullItems_Rejected400()   // 修正輪 1 必修 7：null 項目先做結構驗證，回 400 不是 500
    {
        (await RejectedAsync(P.XPackage(toZ: false, events: P.MakeEvent(eachWhere: "[ null ]")))).Should().Contain("eachWhere[0]");
        (await RejectedAsync(P.XPackage(toZ: false, events: P.MakeEvent(eachWhere: """[ { "via": "test-pe-y/req-line.kind", "field": "test-pe-y/kind.type", "in": [ null ] } ]"""))))
            .Should().Contain("eachWhere[0].in");
        (await RejectedAsync(P.XPackage(toZ: false, events: P.MakeEvent(catchUp: """{ "states": [ null ] }""")))).Should().Contain("catchUp.states");
        (await RejectedAsync(P.XPackage(toZ: false, events: P.MakeEvent(effect:
            """{ "code": "mk", "kind": "create", "target": "job", "each": "test-pe-y/req-line", "set": [ null ] }""")))).Should().Contain("set");
    }

    // ---- T-B9：自動轉移的另一種形狀（match any、gt、常數）＋夥伴觸發事件 ----

    [Fact]
    public async Task AutoDispatch_AnyLineGtZero_AdvancesOnOne_RevertsWhenLastCancelled()   // T-B9（修正輪 1 必修 9）
    {
        await SetupAsync(y: P.YPackage(autoDispatch: true), withZ: false);
        var a = await KindAsync("甲", "建", "A");
        var b = await KindAsync("乙", "建", "B");
        var req = await ReqAsync("D-1", (a, 3), (b, 2));
        var status = await KeyAsync(P.Req, "status");
        async Task<string?> StatusAsync() => (await RecordAsync(req.Id)).GetProperty("values").GetProperty(status).GetString();

        // 核准：只有甲類那一列建出作業（got 3），乙類那列 got 0 → 至少一列 > 0 → 自動推進「派工中」
        (await SetStatusAsync(P.Req, req.Id, "已核准")).StatusCode.Should().Be(HttpStatusCode.OK);
        var job = Jobs().Should().ContainSingle().Which.Id;
        (await StatusAsync()).Should().Be(await OptionAsync(P.Req, "status", "派工中"));

        // 沖回最後一列（作業作廢，取消類不計入 got）→ 沒有任何一列 > 0 → 自動退回「已核准」
        (await SetStatusAsync(P.Job, job, "作廢")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await StatusAsync()).Should().Be(await OptionAsync(P.Req, "status", "已核准"));
    }

    // ---- T-B4：夥伴觸發事件、eachWhere、$row ----

    [Fact]
    public async Task Approve_CreatesJobsForMatchingLines()   // T-B4(1)(2)(7)、V-B3：每列一筆事實，推得追溯表頭
    {
        await SetupAsync(withZ: false);
        var (a, b, _) = await KindsAsync();
        var req = await ReqAsync("R-1", (a, 3), (b, 2), (null, 1), (a, 4));
        (await SetStatusAsync(P.Req, req.Id, "已核准")).StatusCode.Should().Be(HttpStatusCode.OK);

        var jobs = Jobs();
        jobs.Should().HaveCount(2);
        (await JobRefAsync(jobs[0].Values, "來源申請明細")).Should().Be(req.Lines[0]);
        (await JobRefAsync(jobs[1].Values, "來源申請明細")).Should().Be(req.Lines[3]);
        (await JobRefAsync(jobs[0].Values, "來源申請單")).Should().Be(req.Id);   // derive 照系統身分推得
        jobs[0].Values.GetProperty(await KeyAsync(P.Job, "qty")).GetDecimal().Should().Be(3);
        Facts(P.Make).Should().Be(2);
        Db(db => db.Set<EventFact>().Where(f => f.EventKey == P.Make).Select(f => f.ItemKey).OrderBy(x => x).ToList())
            .Should().Equal(req.Lines[0], req.Lines[3]);

        // 重送同一轉移（退回草稿再核准）不重建：已有事實的列略過
        (await SetStatusAsync(P.Req, req.Id, "草稿")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SetStatusAsync(P.Req, req.Id, "已核准")).StatusCode.Should().Be(HttpStatusCode.OK);
        Jobs().Should().HaveCount(2);
    }

    [Fact]
    public async Task Approve_ModeMissing_409AndNotApproved()   // T-B4(2)：方式沒值（onEmpty: fail）→ 409 EventEachValueMissing，核准不成立
    {
        await SetupAsync(withZ: false);
        var (a, _, empty) = await KindsAsync();
        var req = await ReqAsync("R-2", (a, 1), (empty, 2));
        var res = await SetStatusAsync(P.Req, req.Id, "已核准");
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        body.Should().Contain("EventEachValueMissing").And.Contain("自動動作「核准建作業」無法判斷 R-2 #2：類型主檔的「方式」沒有設定，請先補上");
        Jobs().Should().BeEmpty();
        (await RecordAsync(req.Id)).GetProperty("values").GetProperty(await KeyAsync(P.Req, "status")).GetString()
            .Should().Be(await OptionAsync(P.Req, "status", "草稿"));
    }

    [Fact]
    public async Task Approve_ManyRowsMissing_ListsTwentyThenTotal()   // T-B4(2)：25 列都沒值 → 列 20 列加「…共 25 筆」
    {
        await SetupAsync(withZ: false);
        var empty = await KindAsync("甲", null, "C");
        var req = await ReqAsync("R-3", Enumerable.Range(0, 25).Select(_ => ((long?)empty, 1m)).ToArray());
        var body = await (await SetStatusAsync(P.Req, req.Id, "已核准")).Content.ReadAsStringAsync();
        body.Should().Contain("R-3 #20").And.NotContain("R-3 #21").And.Contain("…共 25 筆");
    }

    [Fact]
    public async Task Approve_LineAlreadyTraced_Skipped_CancelledTargetRebuilt()   // T-B4(3)、T-31
    {
        await SetupAsync(withZ: false);
        var (a, _, _) = await KindsAsync();
        var req = await ReqAsync("R-4", (a, 3), (a, 5));
        // 先核准後退回草稿，期間手動挑列建 job（挑選只收已核准）；之後清掉事實模擬「補連動前已手動挑列」
        (await SetStatusAsync(P.Req, req.Id, "已核准")).StatusCode.Should().Be(HttpStatusCode.OK);
        Jobs().Should().HaveCount(2);
        Db(db => { db.Set<EventFact>().RemoveRange(db.Set<EventFact>().Where(f => f.EventKey == P.Make)); return 0; });
        var cancelled = Jobs()[1].Id;
        (await SetStatusAsync(P.Job, cancelled, "作廢")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SetStatusAsync(P.Req, req.Id, "草稿")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SetStatusAsync(P.Req, req.Id, "已核准")).StatusCode.Should().Be(HttpStatusCode.OK);
        // 第一列已有未取消的 job 指向它 → 略過；第二列的 job 已取消 → 照建
        var jobs = Jobs();
        jobs.Should().HaveCount(3);
        (await JobRefAsync(jobs[2].Values, "來源申請明細")).Should().Be(req.Lines[1]);
        Facts(P.Make).Should().Be(1);
    }

    /// <summary>#589：追溯索引指向某列、保存值缺漏或指向別列時，照索引認定那一列已有追溯，不重複建立。</summary>
    [Theory]
    [InlineData("missing")]
    [InlineData("null")]
    [InlineData("sibling")]
    public async Task Issue589_TracedLine_IsJudgedByTheIndexEvenWhenTheStoredValueDisagrees(string how)
    {
        await SetupAsync(withZ: false);
        var (a, _, _) = await KindsAsync();
        var req = await ReqAsync("R-9", (a, 3), (a, 5));
        (await SetStatusAsync(P.Req, req.Id, "已核准")).StatusCode.Should().Be(HttpStatusCode.OK);
        var first = Jobs()[0];
        var key = await KeyAsync(P.Job, "來源申請明細");
        Db(db =>
        {
            db.Set<EventFact>().RemoveRange(db.Set<EventFact>().Where(f => f.EventKey == P.Make));
            var row = db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Single(x => x.Id == first.Id);
            var values = System.Text.Json.Nodes.JsonNode.Parse(row.ValuesJson)!.AsObject();
            if (how == "missing") values.Remove(key).Should().BeTrue();
            else values[key] = how == "null" ? null : System.Text.Json.Nodes.JsonValue.Create(req.Lines[1]);
            row.ValuesJson = values.ToJsonString();
            return 0;
        });
        (await SetStatusAsync(P.Job, Jobs()[1].Id, "作廢")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SetStatusAsync(P.Req, req.Id, "草稿")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SetStatusAsync(P.Req, req.Id, "已核准")).StatusCode.Should().Be(HttpStatusCode.OK);

        // 第一列的索引還指向它 → 略過；第二列的作業已取消 → 只補這一張
        var jobs = Jobs();
        jobs.Should().HaveCount(3);
        (await JobRefAsync(jobs[2].Values, "來源申請明細")).Should().Be(req.Lines[1]);
    }

    [Fact]
    public async Task IntegrationNotRunning_ApproveSkipsOrBlocks()   // T-B4(4)、V-B4
    {
        await SetupAsync(withZ: false);
        var (a, _, _) = await KindsAsync();
        // X 關閉（整合 Suspended）→ 核准成功、不建
        await CloseAsync(P.X);
        Integration(P.FromY).Status.Should().Be(IntegrationStatus.Suspended);
        var r1 = await ReqAsync("R-5", (a, 1));
        (await SetStatusAsync(P.Req, r1.Id, "已核准")).StatusCode.Should().Be(HttpStatusCode.OK);
        Jobs().Should().BeEmpty();
        await ReopenAsync(P.X);
        // 整合 Disabled → 同
        await SetIntegrationAsync(P.X, P.FromY, false);
        var r2 = await ReqAsync("R-6", (a, 1));
        (await SetStatusAsync(P.Req, r2.Id, "已核准")).StatusCode.Should().Be(HttpStatusCode.OK);
        Jobs().Should().BeEmpty();
        await SetIntegrationAsync(P.X, P.FromY, true);
        // 整合 Blocked（直接改庫標成被阻擋）→ 夥伴核准 409（入口守衛以夥伴對照解析來源模組）
        Db(db => { var row = db.Set<AppIntegration>().Single(x => x.Code == P.FromY); row.Status = IntegrationStatus.Blocked; row.Reason = "test"; return 0; });
        var r3 = await ReqAsync("R-7", (a, 1));
        var res = await SetStatusAsync(P.Req, r3.Id, "已核准");
        res.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await res.Content.ReadAsStringAsync()).Should().Contain("整合「參照申請單」目前被阻擋");
        Jobs().Should().BeEmpty();
    }

    [Fact]
    public async Task Cycle_ThroughPartnerEvent_Blocked()   // T-B4(5)：X → Y 方向的事件與夥伴觸發事件成環 → 安裝 Blocked
    {
        var back = """
            { "code": "pe-back", "name": { "zh-TW": "作業退回申請" }, "active": true, "source": "job",
              "trigger": { "on": "create" }, "when": null,
              "effects": [ { "code": "back", "kind": "update", "target": "test-pe-y/req", "via": "job.req",
                             "set": [ { "to": "test-pe-y/req.status", "const": "opt_draft" } ] } ] }
            """;
        var noStep = """
            { "code": "pe-step", "name": { "zh-TW": "作業推申請" }, "active": true, "source": "job",
              "trigger": { "on": "create" }, "when": null,
              "effects": [ { "code": "step", "kind": "update", "target": "test-pe-y/req", "via": "job.req",
                             "set": [ { "to": "test-pe-y/req.status", "const": "opt_approved" } ] } ] }
            """;
        await SetupAsync(x: P.XPackage(toZ: false, events: $"{P.MakeEvent()}, {back}, {noStep}"), withZ: false);
        var row = Integration(P.FromY);
        row.Status.Should().Be(IntegrationStatus.Blocked);
        row.Reason.Should().Contain("循環");
    }

    [Fact]
    public async Task FactLock_HeaderEditAfterJobs_409()   // T-B4(6)
    {
        await SetupAsync(withZ: false);
        var (a, _, _) = await KindsAsync();
        var req = await ReqAsync("R-8", (a, 1));
        (await SetStatusAsync(P.Req, req.Id, "已核准")).StatusCode.Should().Be(HttpStatusCode.OK);
        var res = await UpdateAsync(req.Id, new() { ["note"] = "改" }, P.Req);
        res.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await res.Content.ReadAsStringAsync()).Should().Contain("已記帳");
    }

    // ---- T-B6：列層級事實鎖例外 ----

    private async Task<HttpResponseMessage> PutLineAsync(long reqId, long lineId, Dictionary<string, object?> values, bool delete = false,
        Dictionary<string, object?>? header = null, bool newRow = false)
    {
        var rec = await RecordAsync(reqId);
        var row = rec.GetProperty("details").GetProperty(P.ReqLine).EnumerateArray().First(r => r.GetProperty("id").GetInt64() == lineId);
        object detail = newRow
            ? new { values }
            : delete ? new Dictionary<string, object?> { ["id"] = lineId, ["rowVersion"] = row.GetProperty("rowVersion").GetString(), ["_delete"] = true }
            : new { id = lineId, rowVersion = row.GetProperty("rowVersion").GetString(), values };
        return await Admin.PutAsJsonAsync($"{Base}/records/{reqId}", new
        {
            values = header ?? new Dictionary<string, object?>(), rowVersion = rec.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object[]> { [P.ReqLine] = [detail] }
        });
    }

    private decimal? Baseline(long lineId) => Db(db => db.Set<TraceTotalBaseline>().AsNoTracking().Where(b => b.RecordId == lineId).Select(b => (decimal?)b.Qty).FirstOrDefault());

    [Fact]
    public async Task FactLock_ManualTraceInputOnExistingLine_Allowed()   // T-B6(1)～(4)(6)
    {
        await SetupAsync(withZ: false);
        var (a, b, _) = await KindsAsync();
        var req = await ReqAsync("R-9", (a, 3), (b, 5));
        (await SetStatusAsync(P.Req, req.Id, "已核准")).StatusCode.Should().Be(HttpStatusCode.OK);
        var got = await KeyAsync(P.ReqLine, "got");
        var qty = await KeyAsync(P.ReqLine, "qty");

        // (6) 讀取：已記帳、manualTraceFields 照常列出（type 乙沒有適用的來源）
        var rec = await RecordAsync(req.Id);
        rec.GetProperty("frozenByEffects").GetBoolean().Should().BeTrue();
        var lines = rec.GetProperty("details").GetProperty(P.ReqLine).EnumerateArray().ToList();
        lines.Single(l => l.GetProperty("id").GetInt64() == req.Lines[1]).GetProperty("manualTraceFields").EnumerateArray().Select(x => x.GetString())
            .Should().Contain(got);
        lines.Single(l => l.GetProperty("id").GetInt64() == req.Lines[0]).GetProperty("manualTraceFields").EnumerateArray().Should().BeEmpty();

        // (1) 只送既有列的履約欄位
        (await PutLineAsync(req.Id, req.Lines[1], new() { [got] = 2 })).StatusCode.Should().Be(HttpStatusCode.OK);
        Baseline(req.Lines[1]).Should().Be(2);
        // (2) 整列送回、其他欄位與保存值相同（同位數比較）
        (await PutLineAsync(req.Id, req.Lines[1], new() { [got] = 3, [qty] = 5.000m, [await KeyAsync(P.ReqLine, "item")] = "零件" })).StatusCode.Should().Be(HttpStatusCode.OK);
        Baseline(req.Lines[1]).Should().Be(3);
        // (3) 改其他欄位、新增列、刪除列、表頭送狀態以外的欄位 → 409
        (await PutLineAsync(req.Id, req.Lines[1], new() { [qty] = 6 })).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await PutLineAsync(req.Id, req.Lines[1], new() { [got] = 1 }, newRow: true)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await PutLineAsync(req.Id, req.Lines[1], [], delete: true)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await PutLineAsync(req.Id, req.Lines[1], new() { [got] = 4 }, header: new() { [await KeyAsync(P.Req, "note")] = "x" })).StatusCode.Should().Be(HttpStatusCode.Conflict);
        // (4) 有適用的 Active 來源的列（type 甲）→ 400 TraceTotalLocked
        var locked = await PutLineAsync(req.Id, req.Lines[0], new() { [got] = 1 });
        locked.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await locked.Content.ReadAsStringAsync()).Should().Contain("自動計算");
    }

    [Fact]
    public async Task FactLock_HeaderReadOnly_WorkflowLockedDetails()   // T-B6(5)
    {
        await SetupAsync(withZ: false);
        var (a, b, _) = await KindsAsync();
        var req = await ReqAsync("R-10", (a, 1), (b, 2));
        (await SetStatusAsync(P.Req, req.Id, "已核准")).StatusCode.Should().Be(HttpStatusCode.OK);
        // 作業先取消（追溯守衛：有下游不能取消上游），申請單再作廢（唯讀）
        foreach (var job in Jobs()) (await SetStatusAsync(P.Job, job.Id, "作廢")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SetStatusAsync(P.Req, req.Id, "作廢")).StatusCode.Should().Be(HttpStatusCode.OK);
        var res = await PutLineAsync(req.Id, req.Lines[1], new() { [await KeyAsync(P.ReqLine, "got")] = 1 });
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain("此狀態的單據不可修改明細");
    }

    // ---- T-B1(7)：匯出、升級不碰別人掛在自己模組上的夥伴觸發事件 ----

    [Fact]
    public async Task ExportAndUpgradePartner_LeavesPartnerEventAlone()   // T-B1(7)、T-43
    {
        await SetupAsync(withZ: false);
        // 匯出 Y：不含 X 掛在 Y 模組上的事件
        var exported = await Admin.GetStringAsync($"{Apps}/{P.Y}/export");
        exported.Should().NotContain(P.Make);
        // 匯出 X：夥伴觸發事件以整合宣告輸出，新鍵原樣保留
        var x = JsonNode.Parse(await Admin.GetStringAsync($"{Apps}/{P.X}/export"))!;
        var ev = x["integrations"]!.AsArray().Single(g => g!["code"]!.GetValue<string>() == P.FromY)!["events"]!.AsArray().Single()!;
        ev["source"]!.GetValue<string>().Should().Be($"{P.Y}/req");
        ev["effects"]![0]!["eachWhere"]!.AsArray().Should().HaveCount(2);
        ev["effects"]![0]!["eachWhere"]![1]!["onEmpty"]!.GetValue<string>().Should().Be("fail");
        ev["effects"]![0]!["set"]![0]!["from"]!["field"]!.GetValue<string>().Should().Be("$row");

        // 升級 Y（只改一個標籤）：預覽與執行都不把 X 的夥伴觸發事件列成移除；升級後事件仍在、仍會觸發
        var v2 = AppTestPackagesTraceTotal.Swap(P.YPackage(version: "1.1.0"), "\"zh-TW\": \"note\"", "\"zh-TW\": \"備註\"");
        var imported = await ImportAsync(v2);
        imported.StatusCode.Should().BeOneOf([HttpStatusCode.OK, HttpStatusCode.Created], await imported.Content.ReadAsStringAsync());
        var previewRes = await Admin.PostAsJsonAsync($"{Apps}/{P.Y}/upgrade/preview", new { });
        var preview = await previewRes.Content.ReadAsStringAsync();
        previewRes.StatusCode.Should().Be(HttpStatusCode.OK, preview);
        preview.Should().NotContain(P.Make);
        var pv = JsonDocument.Parse(preview).RootElement;
        var up = await Admin.PostAsJsonAsync($"{Apps}/{P.Y}/upgrade", new
        {
            token = pv.GetProperty("token").GetString(),
            items = pv.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()).ToArray()
        });
        up.StatusCode.Should().Be(HttpStatusCode.OK, await up.Content.ReadAsStringAsync());
        Db(db => db.Set<ModuleEvent>().Count(e => e.Key == P.Make)).Should().Be(1);
        var (a, _, _) = await KindsAsync();
        var req = await ReqAsync("R-11", (a, 1));
        (await SetStatusAsync(P.Req, req.Id, "已核准")).StatusCode.Should().Be(HttpStatusCode.OK);
        Jobs().Should().HaveCount(1);
    }

    // ---- T-42：事件編輯器保存保留新鍵 ----

    [Fact]
    public async Task DesignerSave_KeepsPackageKeys_RejectsChanges()   // T-42
    {
        await SetupAsync(withZ: false);
        var current = JsonNode.Parse(await Admin.GetStringAsync($"{Base}/events?key={P.Make}"))!;
        var ev = (current is JsonArray arr ? arr[0] : current)!.DeepClone().AsObject();
        ev.Remove("warnings");
        // 設計器不懂的鍵拿掉（eachWhere、$row 的 row）→ 保存成功、原值保留
        var fx = ev["definition"]!["effects"]![0]!.AsObject();
        fx.Remove("eachWhere");
        foreach (var s in fx["set"]!.AsArray()) s!["from"]?.AsObject().Remove("row");
        var res = await Admin.PutAsJsonAsync($"{Base}/events/{P.Make}", ev);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var stored = Db(db => db.Set<ModuleEvent>().AsNoTracking().Single(e => e.Key == P.Make)).Definition.Effects[0];
        stored.EachWhere.Should().HaveCount(2);
        stored.Set!.Count(s => s.From is { Row: true }).Should().Be(1);
        Integration(P.FromY).Status.Should().Be(IntegrationStatus.Active);
        // 帶了而且不同 → 400
        fx["eachWhere"] = JsonNode.Parse("[]");
        (await Admin.PutAsJsonAsync($"{Base}/events/{P.Make}", ev)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task EventList_MarksIntegrationOwner()   // §4.10「由「生產」的整合建立」
    {
        await SetupAsync(withZ: false);
        var all = JsonNode.Parse(await Admin.GetStringAsync($"{Base}/events"))!.AsArray();
        var make = all.Single(e => e!["key"]!.GetValue<string>() == P.Make)!;
        make["integrationApp"]?["zh-TW"]?.GetValue<string>().Should().Be("擁有者（測試）");
        make["integrationApp"].Should().NotBeNull();
        all.Where(e => e!["key"]!.GetValue<string>() != P.Make).All(e => e!["integrationApp"] == null).Should().BeTrue("一般事件不標");
    }
}
