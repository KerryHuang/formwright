using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using P = DynamicModules.WebAPITests.Dynamic.AppTestPackagesPartnerEvent;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 補連動（s2e 設計 §4.14；驗收 T-B7(1)～(8)）。夥伴觸發事件 pe-make（申請單核准建作業，catchUp states = approved）
/// 與擁有者自己的事件 pe-post（報工入帳，catchUp 不限狀態），都在非銷售的測試積木包上跑（鐵則 3）。
/// </summary>
[Trait("Category", "Postgres")]
public class CatchUpTests : PartnerEventTestKit
{
    private Task<HttpResponseMessage> CatchUpAsync(long id, string ev, HttpClient? as_ = null, string? key = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"{Base}/records/{id}/catch-up") { Content = JsonContent.Create(new { @event = ev }) };
        if (key is not null) request.Headers.Add("Idempotency-Key", key);
        return (as_ ?? Admin).SendAsync(request);
    }

    private async Task<List<string>> OptionsAsync(long id, HttpClient? as_ = null) =>
        (await RecordAsync(id, as_)).TryGetProperty("catchUp", out var c) && c.ValueKind == JsonValueKind.Array
            ? c.EnumerateArray().Select(x => x.GetProperty("event").GetString()!).ToList() : [];

    private async Task<string> ConflictAsync(long id, string ev)
    {
        var res = await CatchUpAsync(id, ev);
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        return body;
    }

    private async Task<List<JsonElement>> NotesAsync(long id, HttpClient? as_ = null) =>
        (await JsonOf(await (as_ ?? Admin).GetAsync($"{Base}/records/{id}/history?pagesSize=100")))
            .GetProperty("items").EnumerateArray().Where(h => h.GetProperty("operation").GetString() == "note").ToList();

    private async Task<(long A, long Empty)> KindsAsync() => (await KindAsync("甲", "建", "A"), await KindAsync("甲", null, "C"));

    private async Task<long> ApprovedReqAsync(string no, params (long? Kind, decimal Qty)[] lines)
    {
        var req = await ReqAsync(no, lines);
        (await SetStatusAsync(P.Req, req.Id, "已核准")).StatusCode.Should().Be(HttpStatusCode.OK);
        return req.Id;
    }

    private async Task<HttpResponseMessage> RepAsync(string no, long job, decimal good)
    {
        var f = await FieldsByLabel(Admin, P.Rep);
        return await Admin.PostAsJsonAsync($"{Base}/modules/{P.Rep}/records",
            new { values = new Dictionary<string, object?> { [f["no"]] = no, [f["job"]] = job, [f["good"]] = good } });
    }

    private async Task<long> RepOkAsync(string no, long job, decimal good)
    {
        var res = await RepAsync(no, job, good);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    private async Task<long> JobWithStoreAsync() =>
        await CreateAsync(P.Job, new() { ["qty"] = 1, ["入帳倉"] = await CreateAsync(P.Store, new() { ["name"] = "W1" }) });

    [Fact]
    public async Task ClosedThenReopened_CatchUpCreates_NotesHistory_NoRepeat()   // T-B7(1)
    {
        await SetupAsync(withZ: false);
        var (a, _) = await KindsAsync();
        await CloseAsync(P.X);
        var req = await ApprovedReqAsync("C-1", (a, 3), (a, 2));
        Rows(P.Job).Should().BeEmpty();
        await ReopenAsync(P.X);

        (await OptionsAsync(req)).Should().Equal(P.Make);
        var res = await CatchUpAsync(req, P.Make, key: "catchup-test-0001");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        Rows(P.Job).Should().HaveCount(2);
        Db(db => db.Set<EventFact>().AsNoTracking().Where(f => f.EventKey == P.Make).Select(f => f.OperationId).ToList())
            .Should().HaveCount(2).And.OnlyContain(x => x == "catchup-test-0001");
        var note = (await NotesAsync(req)).Should().ContainSingle().Which;
        note.GetProperty("cause").GetString().Should().Be("catchUp");
        note.GetProperty("operationId").GetString().Should().Be("catchup-test-0001");
        note.GetProperty("newText").GetString().Should().Be("核准建作業");
        // 回應省略 null：trigger、fieldKey 不出現或是 null
        (!note.TryGetProperty("trigger", out var trigger) || trigger.ValueKind == JsonValueKind.Null).Should().BeTrue();
        (!note.TryGetProperty("fieldKey", out var fieldKey) || fieldKey.ValueKind == JsonValueKind.Null).Should().BeTrue();

        // 補過之後：記錄回應不再列、再補 409（已經連動過），不多建、不多一列註記
        (await OptionsAsync(req)).Should().BeEmpty();
        (await ConflictAsync(req, P.Make)).Should().Contain("CatchUpNotAllowed").And.Contain("這筆記錄目前不能補連動：已經連動過");
        Rows(P.Job).Should().HaveCount(2);
        (await NotesAsync(req)).Should().HaveCount(1);

        // 同一把鍵重送（前端逾時重試）：回放成功結果，不回 409、不多建（修正輪 1 必修 6）
        var replay = await CatchUpAsync(req, P.Make, key: "catchup-test-0001");
        replay.StatusCode.Should().Be(HttpStatusCode.OK, await replay.Content.ReadAsStringAsync());
        Rows(P.Job).Should().HaveCount(2);
        (await NotesAsync(req)).Should().HaveCount(1);
    }

    [Fact]
    public async Task Preconditions_EachReason409_And404()   // T-B7(2)
    {
        await SetupAsync();
        var (a, empty) = await KindsAsync();
        var b = await KindAsync("乙", "建", "B");

        // 整合沒有運作
        await SetIntegrationAsync(P.X, P.FromY, false);
        var inactive = await ApprovedReqAsync("C-2", (a, 1));
        (await OptionsAsync(inactive)).Should().BeEmpty();
        (await ConflictAsync(inactive, P.Make)).Should().Contain("整合沒有運作");
        await SetIntegrationAsync(P.X, P.FromY, true);

        // 狀態不在 states：草稿、作廢（取消類）
        var draft = (await ReqAsync("C-3", (a, 1))).Id;
        (await ConflictAsync(draft, P.Make)).Should().Contain("目前的狀態不適用");
        (await SetStatusAsync(P.Req, draft, "作廢")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await ConflictAsync(draft, P.Make)).Should().Contain("目前的狀態不適用");

        // 已正常連動，另有被 eachWhere 排除的列（類型乙、參照空白）→ 沒有可建的列：記錄回應空、POST 409 Done（不是 200 什麼都沒做）
        var done = await ApprovedReqAsync("C-4", (a, 1), (b, 2), (null, 3));
        Rows(P.Job).Should().HaveCount(1);
        (await OptionsAsync(done)).Should().BeEmpty();
        (await ConflictAsync(done, P.Make)).Should().Contain("已經連動過");

        // 類型甲而方式沒值（onEmpty: fail）：X 關閉期間核准，重開後記錄回應列出可補、POST 409 EventEachValueMissing
        await CloseAsync(P.X);
        var missing = await ApprovedReqAsync("C-5", (a, 1), (empty, 2));
        await ReopenAsync(P.X);
        (await OptionsAsync(missing)).Should().Equal(P.Make);
        (await ConflictAsync(missing, P.Make)).Should().Contain("EventEachValueMissing");
        Rows(P.Job).Should().HaveCount(1);

        // 事件不存在、沒有 catchUp、不是這筆記錄模組上的事件 → 404
        (await CatchUpAsync(done, "nope")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await CatchUpAsync(done, P.Undo)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await CatchUpAsync(done, P.Post)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task WhenAndReversed_409_OwnerEvent_CatchUpThenReverseBack()   // T-B7(2) when、已被沖銷；T-B7(5)
    {
        await SetupAsync();
        var job = await JobWithStoreAsync();
        // when 不成立：good = 0
        var zero = await RepOkAsync("R0", job, 0);
        (await ConflictAsync(zero, P.Post)).Should().Contain("不符合連動條件");

        // 夥伴 Z 關閉期間建 R1、R3；R3 在關閉期間就沖銷
        await CloseAsync(P.Z);
        var r1 = await RepOkAsync("R1", job, 10);
        var r3 = await RepOkAsync("R3", job, 4);
        (await Admin.PostAsJsonAsync($"{Base}/records/{r3}/reverse", new { })).StatusCode.Should().Be(HttpStatusCode.Created);
        await ReopenAsync(P.Z);
        Rows(P.Mv).Should().BeEmpty();

        (await OptionsAsync(r3)).Should().BeEmpty();
        (await ConflictAsync(r3, P.Post)).Should().Contain("已被沖銷");

        (await OptionsAsync(r1)).Should().Equal(P.Post);
        (await CatchUpAsync(r1, P.Post)).StatusCode.Should().Be(HttpStatusCode.OK);
        var qty = await KeyAsync(P.Mv, "qty");
        Rows(P.Mv).Should().ContainSingle().Which.Values.GetProperty(qty).GetDecimal().Should().Be(10);
        // 之後沖銷 R1：依補連動寫下的事實沖回
        (await Admin.PostAsJsonAsync($"{Base}/records/{r1}/reverse", new { })).StatusCode.Should().Be(HttpStatusCode.Created);
        Rows(P.Mv).Sum(r => r.Values.GetProperty(qty).GetDecimal()).Should().Be(0);
        Facts(P.Undo).Should().Be(1);
    }

    [Fact]
    public async Task NoTransitionPermission_OrOutOfScope_403_AndNotListed()   // T-B7(3)
    {
        await SetupAsync(withZ: false);
        var (a, _) = await KindsAsync();
        await CloseAsync(P.X);
        var req = await ApprovedReqAsync("C-6", (a, 1));
        await ReopenAsync(P.X);
        var user = App.AsUser("sales01");

        // 資料範圍只看自己的：記錄不在範圍 → 403
        var reqModule = Db(db => db.Set<Module>().Single(m => m.Key == P.Req).Id);
        var groups = Db(db => db.Set<PermissionGroup>().Where(g => g.Key != "mis").Select(g => g.Id).ToList());
        Db(db =>
        {
            foreach (var g in groups) db.Set<ModuleDataScope>().Add(new ModuleDataScope { ModuleId = reqModule, GroupId = g, Scope = DataScope.Own });
            return 0;
        });
        (await CatchUpAsync(req, P.Make, user)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        Db(db => { db.Set<ModuleDataScope>().RemoveRange(db.Set<ModuleDataScope>().Where(s => s.ModuleId == reqModule)); return 0; });

        // 沒有修改權（不能執行核准轉移）→ 403；記錄回應的 catchUp 對他是空的
        var code = Db(db => db.Set<Module>().Single(m => m.Key == P.Req).ProgramCode);
        Db(db =>
        {
            foreach (var p in db.Set<GroupProgramPrivilege>().Where(x => x.ProgramCode == code && groups.Contains(x.GroupId))) p.CanEdit = false;
            return 0;
        });
        (await OptionsAsync(req, user)).Should().BeEmpty();
        (await CatchUpAsync(req, P.Make, user)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        Rows(P.Job).Should().BeEmpty();
        (await OptionsAsync(req)).Should().Equal(new[] { P.Make }, "系統管理員仍可補");
    }

    [Fact]
    public async Task ManuallyTracedLine_Skipped()   // T-B7(4)
    {
        await SetupAsync(withZ: false);
        var (a, _) = await KindsAsync();
        await SetIntegrationAsync(P.X, P.FromY, false);
        var req = await ReqAsync("C-7", (a, 3), (a, 5));
        (await SetStatusAsync(P.Req, req.Id, "已核准")).StatusCode.Should().Be(HttpStatusCode.OK);
        await SetIntegrationAsync(P.X, P.FromY, true);
        // 補之前先手動挑第一列建作業
        await CreateAsync(P.Job, new() { ["qty"] = 3, ["來源申請明細"] = req.Lines[0] });

        (await CatchUpAsync(req.Id, P.Make)).StatusCode.Should().Be(HttpStatusCode.OK);
        var reqLine = await KeyAsync(P.Job, "來源申請明細");
        Rows(P.Job).Select(j => j.Values.GetProperty(reqLine).ToString()).Should().HaveCount(2)
            .And.ContainSingle(x => x.Contains(req.Lines[1].ToString()));
        Db(db => db.Set<EventFact>().Where(f => f.EventKey == P.Make).Select(f => f.ItemKey).ToList()).Should().Equal(req.Lines[1]);
    }

    [Fact]
    public async Task Candidates_CursorPaged_ScanCapped()   // T-B7(6)
    {
        await SetupAsync();
        var job = await JobWithStoreAsync();
        var template = await RepOkAsync("T", job, 0);   // when 不成立，不是候選
        var good = await KeyAsync(P.Rep, "good");
        // 共 600 筆來源記錄，只有第 550 筆可補（good > 0 而沒有事實）
        Db(db =>
        {
            var t = db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().AsNoTracking().Single(r => r.Id == template);
            for (var i = 2; i <= 600; i++)
            {
                var values = JsonNode.Parse(t.ValuesJson)!.AsObject();
                if (i == 550) values[good] = 7;
                db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Add(new DynamicModules.Domain.Entities.Dynamic.Record
                {
                    ModuleId = t.ModuleId, Title = $"T{i}", OwnerUserId = t.OwnerUserId, ValuesJson = values.ToJsonString(),
                    RowVersion = Guid.NewGuid().ToString(), CreatedUserId = t.CreatedUserId, CreatedTime = t.CreatedTime
                });
            }
            return 0;
        });
        var ids = Rows(P.Rep).Select(r => r.Id).ToList();
        ids.Should().HaveCount(600);
        var url = $"{Apps}/{P.X}/integrations/{P.ToZ}/catch-up-candidates?event={P.Post}";

        var first = await JsonOf(await Admin.GetAsync(url + "&size=999"));
        first.GetProperty("items").GetArrayLength().Should().Be(0);
        first.GetProperty("hasMore").GetBoolean().Should().BeTrue();
        first.GetProperty("next").GetInt64().Should().Be(ids[499]);
        first.TryGetProperty("total", out _).Should().BeFalse();

        var second = await JsonOf(await Admin.GetAsync(url + $"&after={ids[499]}"));
        second.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("id").GetInt64()).Should().Equal(ids[549]);
        second.GetProperty("hasMore").GetBoolean().Should().BeFalse();

        // 整合代號不符或事件沒有 catchUp → 404；沒有讀取權的人 → 空清單
        (await Admin.GetAsync($"{Apps}/{P.X}/integrations/{P.FromY}/catch-up-candidates?event={P.Post}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Admin.GetAsync($"{Apps}/{P.X}/integrations/{P.ToZ}/catch-up-candidates?event={P.Undo}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var code = Db(db => db.Set<Module>().Single(m => m.Key == P.Rep).ProgramCode);
        Db(db => { db.Set<GroupProgramPrivilege>().RemoveRange(db.Set<GroupProgramPrivilege>().Where(x => x.ProgramCode == code)); return 0; });
        var denied = await JsonOf(await App.AsUser("sales01").GetAsync(url + $"&after={ids[499]}"));
        denied.GetProperty("items").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task AppDetail_ListsCatchUpEventsPerIntegration_ListDoesNot()   // v4 詳細頁（#386）：單一積木包才帶可以補連動的事件
    {
        await SetupAsync();

        static List<string> Events(JsonElement app, string code) => app.GetProperty("integrations").EnumerateArray()
            .Single(i => i.GetProperty("code").GetString() == code).GetProperty("catchUp").EnumerateArray()
            .Select(e => e.GetProperty("event").GetString()!).ToList();

        var detail = await JsonOf(await Admin.GetAsync($"{Apps}/{P.X}"));
        Events(detail, P.ToZ).Should().Equal(P.Post);
        Events(detail, P.FromY).Should().NotBeEmpty().And.NotContain(P.Post);

        var listed = (await JsonOf(await Admin.GetAsync(Apps))).EnumerateArray().Single(a => a.GetProperty("key").GetString() == P.X);
        Events(listed, P.ToZ).Should().BeEmpty();
    }

    [Fact]
    public async Task NoteVisible_ToReaderWhoCannotSeeStatus()   // T-B7(7)
    {
        await SetupAsync(withZ: false);
        var (a, _) = await KindsAsync();
        await CloseAsync(P.X);
        var req = await ApprovedReqAsync("C-8", (a, 1));
        await ReopenAsync(P.X);
        (await CatchUpAsync(req, P.Make)).StatusCode.Should().Be(HttpStatusCode.OK);

        var status = long.Parse((await KeyAsync(P.Req, "status"))[2..]);
        Db(db =>
        {
            foreach (var group in db.Set<PermissionGroup>().Where(g => g.Key != "mis").ToList())
                db.Set<FieldPermission>().Add(new FieldPermission { GroupId = group.Id, FieldId = status, Access = FieldAccess.Hidden });
            return 0;
        });
        var reader = App.AsUser("sales01");
        (await RecordAsync(req, reader)).GetProperty("values").TryGetProperty(await KeyAsync(P.Req, "status"), out _).Should().BeFalse();
        (await NotesAsync(req, reader)).Should().ContainSingle().Which.GetProperty("newText").GetString().Should().Be("核准建作業");
    }

    [Fact]
    public async Task RunsWritePipeline_CheckViolation_RollsBackEverything()   // T-B7(8)
    {
        const string check = """
            { "code": "pe-job-note", "name": { "zh-TW": "作業要寫備註" }, "active": true, "module": "job", "groupBy": ["job.no"],
              "function": "count", "field": null, "where": { "all": [ { "field": "job.note", "op": "isEmpty" } ] },
              "assert": { "op": "lte", "limit": { "const": 0 } }, "message": { "zh-TW": "作業要寫備註" } }
            """;
        await SetupAsync(P.XPackage(extraChecks: check));
        var (a, _) = await KindsAsync();
        await CloseAsync(P.X);
        var req = await ApprovedReqAsync("C-9", (a, 1));
        await ReopenAsync(P.X);

        var res = await CatchUpAsync(req, P.Make);
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("作業要寫備註");
        Rows(P.Job).Should().BeEmpty();
        Facts(P.Make).Should().Be(0);
        (await NotesAsync(req)).Should().BeEmpty();
    }
}
