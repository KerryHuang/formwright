using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.InventoryRig;

namespace DynamicModules.WebAPITests.Dynamic.PeriodLocks;

/// <summary>
/// 庫存月結（s3b2，s3b 設計 §4.10、§9.2）：內建庫存積木包的鎖定組 stockClose。補驗 s3b1 留下的四項：
/// T-PL19 第 1 步（開啟庫存出現庫存月結）、T-PL5（報工觸發完工入庫寫進鎖定期間）、T-PL6（從已鎖定進貨單轉採購退回）、
/// T-PL8 第 3 步（沖銷鎖定前的報工，庫存異動日期改填今天）。今天固定為 2026-12-05。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class PeriodLockInventoryTests : IDisposable
{
    private const string Apps = Base + "/apps", Workorder = "prod-workorder", ReportModule = "prod-report", Stock = "stockClose";
    private readonly TestApp _app = new(seedDemoPeople: false);
    private readonly HttpClient _admin;

    public PeriodLockInventoryTests()
    {
        _app.Clock.Fixed = new DateTime(2026, 12, 5, 10, 0, 0);
        _admin = _app.AsUser();
    }

    public void Dispose() => _app.Dispose();

    private async Task<JsonElement> StockGroupAsync() =>
        (await JsonOf(await _admin.GetAsync($"{Base}/period-locks"))).GetProperty("groups").EnumerateArray()
        .Single(g => g.GetProperty("code").GetString() == Stock);

    private async Task LockAsync(string through)
    {
        var rowVersion = (await StockGroupAsync()).GetProperty("rowVersion").GetString();
        var res = await _admin.PutAsJsonAsync($"{Base}/period-locks/{Stock}/through", new { through, reason = (string?)null, rowVersion });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    private async Task<long> GroupIdAsync(string name) =>
        (await JsonOf(await _admin.GetAsync($"{Base}/admin/groups"))).EnumerateArray()
        .Single(g => g.GetProperty("nameI18n").GetProperty("zh-TW").GetString() == name).GetProperty("id").GetInt64();

    private static async Task<string> ConflictAsync(HttpResponseMessage res)
    {
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        return JsonSerializer.Deserialize<JsonElement>(body).GetProperty("message").GetString()!;
    }

    /// <summary>使用者填的日期落在鎖定期間：400，錯誤掛在日期欄位上（與 T-PL1 相同），code 是 periodLocked。</summary>
    private static async Task<string> DateErrorAsync(HttpResponseMessage res)
    {
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        var json = JsonSerializer.Deserialize<JsonElement>(body);
        json.GetProperty("code").GetString().Should().Be("periodLocked");
        return json.GetProperty("errors").EnumerateObject().Single().Value[0].GetString()!;
    }

    // ---- T-PL19 第 1 步 ----

    [Fact]
    public async Task TPL19_1_OpeningInventory_ShowsStockClose_Unlocked_ManagerLocksAndUnlocks()
    {
        var rig = await InventoryRig.OpenAsync(_admin, assignMembers: false, purchase: false);

        var group = await StockGroupAsync();
        group.GetProperty("name").GetProperty("zh-TW").GetString().Should().Be("庫存月結");
        (group.TryGetProperty("lockedThrough", out var through) && through.ValueKind != JsonValueKind.Null).Should().BeFalse("開啟時不替客戶鎖任何期間");
        group.GetProperty("allowOpenRecords").GetBoolean().Should().BeFalse();
        group.GetProperty("fromApp").GetBoolean().Should().BeTrue();
        var manager = await GroupIdAsync("庫存主管");
        group.GetProperty("lockGroups").EnumerateArray().Select(x => x.GetInt64()).Should().Equal(manager);
        group.GetProperty("unlockGroups").EnumerateArray().Select(x => x.GetInt64()).Should().Equal(manager);

        // 成員：八種單據各依單據日期、未完成狀態草稿；庫存異動依異動日期（沒有狀態流程）
        var members = group.GetProperty("members").EnumerateArray().ToList();
        members.Select(m => m.GetProperty("module").GetString()).Should().Equal(
            new[] { "receipt", "shipment", "sreturn", "preturn", "adjust", "transfer", "misc", "issue", "move" }.Select(rig.Key));
        members.Where(m => m.GetProperty("openStates").GetArrayLength() == 1).Should().HaveCount(8);
        members.Where(m => m.GetProperty("openStates").GetArrayLength() == 0).Should().ContainSingle("庫存異動沒有狀態流程");
    }

    // ---- T-PL6 ----

    /// <summary>進貨單 R（10/15 已過帳）鎖定後：轉採購退回單退回日期 12/3 成功（R 明細的已退回量更新，計算欄位放行）；10/30 被擋（400，鍵為退貨日期欄位，與 T-PL1 一致）。</summary>
    [Fact]
    public async Task TPL6_ConvertFromLockedReceipt_ReturnDateOutsideLock_Succeeds_InsideLock_409()
    {
        var rig = await InventoryRig.OpenAsync(_admin, assignMembers: false, purchase: false);
        var warehouse = await rig.WarehouseAsync("W1", "主倉");
        var supplier = await rig.SupplierAsync("晨曦供應");
        var item = await rig.ItemAsync("六角螺絲", price: 10);
        var h = await rig.F("receipt");
        var l = await rig.F("receipt-line");
        var created = await PostOk(_admin, $"{Base}/modules/{rig.Key("receipt")}/records", new
        {
            values = new Dictionary<string, object> { [h["供應商"]] = supplier, [h["入庫倉"]] = warehouse, [h["進貨日期"]] = "2026-10-15" },
            details = new Dictionary<string, object[]>
            {
                [rig.Key("receipt-line")] = [new { values = new Dictionary<string, object> { [l["品項"]] = item, [l["數量"]] = 10 } }]
            }
        });
        var receipt = await rig.TransitionOk(_admin, created, "receipt", "已過帳");
        await LockAsync("2026-10-31");

        var lineId = Id((await rig.GetAsync(Id(receipt))).GetProperty("details").GetProperty(rig.Key("receipt-line"))[0]);
        var p = await rig.F("preturn");
        Task<HttpResponseMessage> ConvertAsync(string date, decimal qty) =>
            _admin.PostAsJsonAsync($"{Base}/records/{Id(receipt)}/conversions/inv-receipt-to-preturn/convert", new
            {
                values = new Dictionary<string, object> { [p["退貨日期"]] = date },
                lines = new[] { new { sourceLineId = lineId, quantity = qty } }
            });

        var blocked = await DateErrorAsync(await ConvertAsync("2026-10-30", 2));
        blocked.Should().Contain("庫存月結");
        var valuesBefore = (await rig.GetAsync(Id(receipt))).GetProperty("values").GetRawText();

        var ok = await ConvertAsync("2026-12-03", 3);
        ok.StatusCode.Should().Be(HttpStatusCode.Created, await ok.Content.ReadAsStringAsync());
        (await rig.GetAsync(Id(receipt))).GetProperty("values").GetRawText().Should().Be(valuesBefore, "轉換不改鎖定的進貨單本身");
        // 只有成功的那次留下採購退回單：日期 12/3、指回原進貨單；被擋的 10/30 沒有建
        var returns = (await JsonOf(await _admin.GetAsync($"{Base}/modules/{rig.Key("preturn")}/records/paged?pageSize=50"))).GetProperty("items")
            .EnumerateArray().ToList();
        var only = returns.Should().ContainSingle().Subject;
        Str(only, p["退貨日期"]).Should().Be("2026-12-03");
        Ref(only, p["原進貨單"]).Should().Be(Id(receipt));
        // 剩餘量照算：已退 3 之後再轉 7（12/4）成功
        (await ConvertAsync("2026-12-04", 7)).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    // ---- T-PL5、T-PL8 第 3 步 ----

    private sealed record World(InventoryRig Rig, long Item, long Warehouse, long Process);

    private async Task<World> ProductionWorldAsync()
    {
        var body = new { groupMap = new[] { "viewer", "floor", "qa", "planner" }.ToDictionary(g => g, _ => (object)new { mode = "create" }) };
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/production/open", body);
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());
        var rig = await InventoryRig.OpenAsync(_admin, assignMembers: false, purchase: false);
        return new World(rig, await ItemAsync(_admin, "保養乳霜"), await rig.WarehouseAsync("W1", "成品倉"), await ProcessAsync(_admin));
    }

    private async Task<JsonElement> ReleasedWorkorderAsync(World w)
    {
        var k = await FieldsByLabel(_admin, Workorder);
        var created = await PostOk(_admin, $"{Base}/modules/{Workorder}/records", new
        {
            values = new Dictionary<string, object?> { [k["品項"]] = w.Item, [k["品名"]] = "保養乳霜", [k["工令數量"]] = 100, [k["完工工序序號"]] = 1 }
        });
        var status = (await JsonOf(await _admin.GetAsync($"{Base}/modules/{Workorder}"))).GetProperty("blocks").EnumerateArray()
            .SelectMany(b => b.GetProperty("fields").EnumerateArray()).Single(x => x.GetProperty("key").GetString() == k["狀態"])
            .GetProperty("options").EnumerateArray().Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == "已發放").GetProperty("value").GetString();
        var res = await _admin.PutAsJsonAsync($"{Base}/records/{Id(created)}", new
        {
            values = new Dictionary<string, object?> { [k["狀態"]] = status, [k["入庫倉"]] = w.Warehouse },
            rowVersion = created.GetProperty("rowVersion").GetString()
        });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private async Task<HttpResponseMessage> TryReportAsync(World w, JsonElement wo, int good, string date)
    {
        var r = await FieldsByLabel(_admin, ReportModule);
        return await _admin.PostAsJsonAsync($"{Base}/modules/{ReportModule}/records", new
        {
            values = new Dictionary<string, object?>
            {
                [r["工令"]] = Id(wo), [r["工序序號"]] = 1, [r["工序"]] = w.Process, [r["良品數"]] = good, [r["不良數"]] = 0, [r["報工日期"]] = date
            }
        });
    }

    private async Task<int> ReportCountAsync() =>
        (await JsonOf(await _admin.GetAsync($"{Base}/modules/{ReportModule}/records/paged?pageSize=200"))).GetProperty("items").GetArrayLength();

    /// <summary>T-PL5：報工日期 10/29 觸發完工入庫，庫存異動日期落在鎖定期間 → 409 指名庫存月結與庫存異動；報工與異動都沒有建立。</summary>
    [Fact]
    public async Task TPL5_ReportWhoseReceiptLandsInLockedPeriod_409_NothingCreated()
    {
        var w = await ProductionWorldAsync();
        var wo = await ReleasedWorkorderAsync(w);
        await LockAsync("2026-10-31");

        var res = await TryReportAsync(w, wo, 10, "2026-10-29");
        var message = await ConflictAsync(res);
        message.Should().Contain("庫存月結").And.Contain("庫存異動");
        (await ReportCountAsync()).Should().Be(0, "報工沒有建立");
        (await w.Rig.MovesAsync()).Should().BeEmpty("庫存異動沒有建立");

        // 對照：12/3 的報工照常，異動日期不在鎖定期間
        var ok = await TryReportAsync(w, wo, 10, "2026-12-03");
        ok.StatusCode.Should().Be(HttpStatusCode.Created, await ok.Content.ReadAsStringAsync());
        (await w.Rig.MovesAsync()).Should().ContainSingle();
    }

    /// <summary>T-PL8 第 3 步：鎖定前建的 10/20 報工 R1，鎖定後沖銷（今天 12/5）：成功，沖銷的庫存異動日期是 12/5，原異動日期不變。</summary>
    [Fact]
    public async Task TPL8_3_ReverseReportBeforeLock_MoveDateBecomesToday()
    {
        var w = await ProductionWorldAsync();
        var wo = await ReleasedWorkorderAsync(w);
        var r1 = await TryReportAsync(w, wo, 10, "2026-10-20");
        r1.StatusCode.Should().Be(HttpStatusCode.Created, await r1.Content.ReadAsStringAsync());
        var report = await JsonOf(r1);
        await LockAsync("2026-10-31");

        var reversed = await _admin.PostAsJsonAsync($"{Base}/records/{Id(report)}/reverse", new { });
        reversed.StatusCode.Should().Be(HttpStatusCode.Created, await reversed.Content.ReadAsStringAsync());

        var m = await w.Rig.F("move");
        var moves = await w.Rig.MovesAsync();
        moves.Should().HaveCount(2);
        moves.Select(x => (Num(x, m["數量（庫存單位，入正出負）"]), Str(x, m["異動日期"]))).Should().Equal(
            (10m, "2026-10-20"), (-10m, "2026-12-05"));
        (await w.Rig.BalanceAsync(w.Item, w.Warehouse)).Should().Be(0);
    }
}
