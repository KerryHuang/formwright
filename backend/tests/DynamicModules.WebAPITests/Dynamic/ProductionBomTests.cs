using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s4p2 生產積木包的物料表（設計 2026-12-05-s4p-production-purchase-planning-design.md §6、§7.1；驗收 T-P11～T-P19）。
/// 程式碼裡沒有物料表專用邏輯：版本、循環與層數、展開、鎖轉移、複製、帶出製程全是套件宣告用核心能力組成。
/// </summary>
public class ProductionBomTests : IDisposable
{
    private const string Bom = "prod-bom", BomLine = "prod-bom-line", BomOp = "prod-bom-op", WoOp = "prod-wo-op";

    private readonly TestApp _app = new();
    private readonly R _rig;

    public ProductionBomTests() => _rig = new R(_app);

    public void Dispose() => _app.Dispose();

    private HttpClient Admin => _rig.Admin;

    private async Task<long> Create(string module, Dictionary<string, object?> values, Dictionary<string, object[]>? details = null) =>
        R.Id(await R.OkAsync(await Admin.PostAsJsonAsync($"{Base}/modules/{module}/records", new { values, details })));

    private async Task<string> Body(HttpResponseMessage res, HttpStatusCode expected)
    {
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(expected, body);
        return body;
    }

    private static string Code(string body) => JsonDocument.Parse(body).RootElement.GetProperty("code").GetString()!;

    /// <summary>物料表草稿；lines 是（元件、用量、損耗 %），ops 是（序號、工序、工作站、工時）。</summary>
    private async Task<long> BomAsync(long item, string version, string? from, decimal baseQty = 1,
        (long Item, decimal Qty, decimal Scrap)[]? lines = null, (int Seq, long Process, string Station, decimal Hours)[]? ops = null)
    {
        var b = await _rig.KeysAsync(Bom);
        var l = await _rig.KeysAsync(BomLine);
        var o = await _rig.KeysAsync(BomOp);
        var details = new Dictionary<string, object[]>();
        if (lines is { Length: > 0 })
            details[BomLine] = lines.Select(x => (object)new { values = new Dictionary<string, object?> { [l["元件品項"]] = x.Item, [l["用量"]] = x.Qty, [l["損耗率 %"]] = x.Scrap } }).ToArray();
        if (ops is { Length: > 0 })
            details[BomOp] = ops.Select(x => (object)new
            {
                values = new Dictionary<string, object?> { [o["工序序號"]] = x.Seq, [o["工序"]] = x.Process, [o["工作站"]] = x.Station, [o["標準工時"]] = x.Hours }
            }).ToArray();
        return await Create(Bom, new() { [b["產出品項"]] = item, [b["版本"]] = version, [b["生效日"]] = from, [b["產出量"]] = baseQty },
            details.Count > 0 ? details : null);
    }

    private Task<HttpResponseMessage> MoveAsync(long id, string module, string label) => TryMove(id, module, label);

    private async Task<HttpResponseMessage> TryMove(long id, string module, string label) =>
        await _rig.PutAsync(Admin, id, new() { [(await _rig.KeysAsync(module))["狀態"]] = await _rig.OptionAsync(module, "狀態", label) });

    private async Task ActivateAsync(long bom) => await Body(await MoveAsync(bom, Bom, "生效"), HttpStatusCode.OK);

    private async Task<long> WorkorderAsync(long item, decimal qty, string? plannedStart, HttpClient? c = null)
    {
        var w = await _rig.KeysAsync(R.Workorder);
        var values = new Dictionary<string, object?> { [w["品項"]] = item, [w["品名"]] = "餐桌", [w["工令數量"]] = qty, [w["預計開工"]] = plannedStart };
        return R.Id(await R.OkAsync(await (c ?? Admin).PostAsJsonAsync($"{Base}/modules/{R.Workorder}/records", new { values })));
    }

    private async Task<long?> BomOf(long workorder)
    {
        var key = (await _rig.KeysAsync(R.Workorder))["物料表"];
        return (await _rig.GetAsync(workorder)).GetProperty("values").TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : null;
    }

    /// <summary>T-P 的共同資料：餐桌 V1（2026-01-01，桌面板 1、桌腳 4）、V2（2026-12-01，桌面板 1、加固桌腳 4、角鐵 4；三道製程 0.5／1／0.2）；
    /// 桌面板 P1（實木板材 0.5、損耗 10%；塗料 0.2）。全部生效。</summary>
    private sealed record Tables(long Table, long Top, long Wood, long Paint, long V1, long V2, long TopBom, long Cut, long Assemble, long Coat);

    private async Task<Tables> TablesAsync(bool withSales = false)
    {
        if (withSales) await _rig.OpenAsync("sales");
        await _rig.OpenAsync("production");
        var table = await ItemAsync(Admin, "餐桌");
        var top = await ItemAsync(Admin, "桌面板");
        var wood = await ItemAsync(Admin, "實木板材", unit: "kg");
        var paint = await ItemAsync(Admin, "塗料", unit: "L");
        var leg = await ItemAsync(Admin, "桌腳");
        var strongLeg = await ItemAsync(Admin, "加固桌腳");
        var bracket = await ItemAsync(Admin, "角鐵");
        var (cut, assemble, coat) = (await ProcessAsync(Admin, "裁切"), await ProcessAsync(Admin, "組裝"), await ProcessAsync(Admin, "塗裝"));
        var topBom = await BomAsync(top, "P1", "2026-01-01", lines: [(wood, 0.5m, 10), (paint, 0.2m, 0)]);
        await ActivateAsync(topBom);
        var v1 = await BomAsync(table, "V1", "2026-01-01", lines: [(top, 1, 0), (leg, 4, 0)], ops: [(10, cut, "W1", 0.4m), (20, assemble, "A1", 1m)]);
        var v2 = await BomAsync(table, "V2", "2026-12-01", lines: [(top, 1, 0), (strongLeg, 4, 0), (bracket, 4, 0)],
            ops: [(10, cut, "W1", 0.5m), (20, assemble, "A1", 1m), (30, coat, "P1", 0.2m)]);
        await ActivateAsync(v1);
        await ActivateAsync(v2);
        return new Tables(table, top, wood, paint, v1, v2, topBom, cut, assemble, coat);
    }

    private async Task<List<JsonElement>> OpsAsync(long workorder) =>
        (await _rig.GetAsync(workorder)).GetProperty("details").TryGetProperty(WoOp, out var rows) ? rows.EnumerateArray().ToList() : [];

    // ---- T-P11 ----

    [Fact]
    public async Task TP11_SameItemSameDate_SecondActive409()
    {
        var t = await TablesAsync();
        var v3 = await BomAsync(t.Table, "V3", "2026-12-01");
        var res = await MoveAsync(v3, Bom, "生效");
        var body = await res.Content.ReadAsStringAsync();
        res.IsSuccessStatusCode.Should().BeFalse(body);
        body.Should().Contain("餐桌 在 2026-12-01 已有生效的物料表").And.Contain("「V3」");
    }

    // ---- T-P12 ----

    [Fact]
    public async Task TP12_Cycle409_StaysDraft()
    {
        var t = await TablesAsync();
        var top2 = await BomAsync(t.Top, "P2", "2026-12-02", lines: [(t.Wood, 0.5m, 0), (t.Table, 1, 0)]);
        var body = await Body(await MoveAsync(top2, Bom, "生效"), HttpStatusCode.Conflict);
        Code(body).Should().Be("StructureCycle");
        body.Should().Contain("結構形成循環：桌面板 → 餐桌 → 桌面板");
        (await _rig.GetAsync(top2)).GetProperty("values").GetProperty((await _rig.KeysAsync(Bom))["狀態"]).GetString()
            .Should().Be(await _rig.OptionAsync(Bom, "狀態", "草稿"));
    }

    // ---- T-P13 ----

    [Fact]
    public async Task TP13_TwentyOneLevels_LastActivation409()
    {
        await _rig.OpenAsync("production");
        var items = new List<long>();
        for (var i = 0; i <= 21; i++) items.Add(await ItemAsync(Admin, $"層{i}"));
        for (var i = 0; i < 20; i++) await ActivateAsync(await BomAsync(items[i], "V1", "2026-01-01", lines: [(items[i + 1], 1, 0)]));
        var last = await BomAsync(items[20], "V1", "2026-01-01", lines: [(items[21], 1, 0)]);
        Code(await Body(await MoveAsync(last, Bom, "生效"), HttpStatusCode.Conflict)).Should().Be("StructureTooDeep");
    }

    // ---- T-P14 ----

    [Fact]
    public async Task TP14_WorkorderTakesVersionByStartDate_Editable_ReadOnlyAfterRelease()
    {
        var t = await TablesAsync();
        var wo = await WorkorderAsync(t.Table, 10, "2026-12-05");
        (await BomOf(wo)).Should().Be(t.V2);
        (await BomOf(await WorkorderAsync(t.Table, 10, "2026-11-20"))).Should().Be(t.V1);
        _app.Clock.Fixed = new DateTime(2026, 6, 1);
        (await BomOf(await WorkorderAsync(t.Table, 10, null))).Should().Be(t.V1, "預計開工空白以今天選");

        var w = await _rig.KeysAsync(R.Workorder);
        await Body(await _rig.PutAsync(Admin, wo, new() { [w["物料表"]] = t.V1 }), HttpStatusCode.OK);
        (await BomOf(wo)).Should().Be(t.V1);
        await Body(await _rig.PutAsync(Admin, wo, new() { [w["完工工序序號"]] = 20 }), HttpStatusCode.OK);
        await Body(await MoveAsync(wo, R.Workorder, "已發放"), HttpStatusCode.OK);
        var res = await _rig.PutAsync(Admin, wo, new() { [w["物料表"]] = t.V2 });
        if (res.IsSuccessStatusCode) (await BomOf(wo)).Should().Be(t.V1, "離開草稿後物料表唯讀，送來的值不採用");
        else res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task TP14_WorkorderFromConfirmedOrder_TakesVersion()
    {
        var t = await TablesAsync(withSales: true);
        _app.Clock.Fixed = new DateTime(2026, 12, 10);
        var supplyItem = await ItemAsync(Admin, "餐桌（自製）", supply: "自製");
        var bom = await BomAsync(supplyItem, "S1", "2026-12-01", lines: [(t.Top, 1, 0)]);
        await ActivateAsync(bom);
        var (quote, line) = await _rig.ApprovedQuoteAsync(supplyItem, 2);
        var order = await _rig.QuoteToOrderAsync(quote, line, 2);
        await _rig.MoveAsync(R.Id(order), R.Order, "狀態", "已確認");
        var list = await R.OkAsync(await Admin.GetAsync($"{Base}/modules/{R.Workorder}/records/paged?currentPage=1&pagesSize=20"), HttpStatusCode.OK);
        var created = list.GetProperty("items").EnumerateArray().Select(R.Id).ToList();
        created.Should().HaveCount(1);
        (await BomOf(created[0])).Should().Be(bom, "訂單確認建出的工令同樣帶版本");
        (await OpsAsync(created[0])).Should().BeEmpty("物料表沒有製程");
    }

    // ---- T-P15 ----

    [Fact]
    public async Task TP15_UsedVersionCannotGoBackToDraft()
    {
        var t = await TablesAsync();
        var wo = await WorkorderAsync(t.Table, 10, "2026-11-20");
        (await BomOf(wo)).Should().Be(t.V1);
        var body = await Body(await MoveAsync(t.V1, Bom, "草稿"), HttpStatusCode.Conflict);
        Code(body).Should().Be("TransitionLockedByReference");
        body.Should().Contain("「V1」已經被").And.Contain("不能改成「草稿」");
        await Body(await MoveAsync(t.V2, Bom, "草稿"), HttpStatusCode.OK);
        await Body(await MoveAsync(t.V1, Bom, "停用"), HttpStatusCode.OK);
        await Body(await MoveAsync(t.V1, Bom, "生效"), HttpStatusCode.OK);
    }

    // ---- T-P16 ----

    [Fact]
    public async Task TP16_CopyBomAndQuote()
    {
        var t = await TablesAsync(withSales: true);
        var res = await Admin.PostAsync($"{Base}/records/{t.V2}/copy", null);
        var copyId = JsonDocument.Parse(await Body(res, HttpStatusCode.Created)).RootElement.GetProperty("id").GetInt64();
        var copy = await _rig.GetAsync(copyId);
        var b = await _rig.KeysAsync(Bom);
        var values = copy.GetProperty("values");
        values.GetProperty(b["狀態"]).GetString().Should().Be(await _rig.OptionAsync(Bom, "狀態", "草稿"));
        values.GetProperty(b["單號"]).GetString().Should().NotBe((await _rig.GetAsync(t.V2)).GetProperty("values").GetProperty(b["單號"]).GetString());
        (values.TryGetProperty(b["生效日"], out var from) ? from.ValueKind : JsonValueKind.Null).Should().Be(JsonValueKind.Null);
        values.GetProperty(b["版本"]).GetString().Should().Be("V2");
        copy.GetProperty("details").GetProperty(BomLine).GetArrayLength().Should().Be(3);
        copy.GetProperty("details").GetProperty(BomOp).GetArrayLength().Should().Be(3);

        var (quote, _) = await _rig.ApprovedQuoteAsync(t.Table, 3);
        var quoteCopy = JsonDocument.Parse(await Body(await Admin.PostAsync($"{Base}/records/{quote}/copy", null), HttpStatusCode.Created)).RootElement;
        var q = await _rig.GetAsync(quoteCopy.GetProperty("id").GetInt64());
        var qk = await _rig.KeysAsync(R.Quote);
        q.GetProperty("values").GetProperty(qk["狀態"]).GetString().Should().Be(await _rig.OptionAsync(R.Quote, "狀態", "草稿"));
        q.GetProperty("details").GetProperty(R.QuoteLine).GetArrayLength().Should().Be(1);

        // 生產查詢（對到 sales 群組）只能讀物料表：沒有新增權 403
        var reader = _app.AsUser("sales01");
        (await reader.GetAsync($"{Base}/records/{t.V2}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await reader.PostAsync($"{Base}/records/{t.V2}/copy", null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    // ---- T-P17 ----

    [Fact]
    public async Task TP17_ExplodeQuantities()
    {
        var t = await TablesAsync();
        var top = await GetOkAsync(_app, Admin, $"{Base}/structures/bom/explode?record={t.TopBom}&qty=7");
        top.GetProperty("rows").EnumerateArray().Select(r => (r.GetProperty("componentTitle").GetString(), r.GetProperty("qty").GetDecimal()))
            .Should().Equal(("實木板材", 3.85m), ("塗料", 1.4m));

        var table = await GetOkAsync(_app, Admin, $"{Base}/structures/bom/explode?record={t.V2}&qty=10&date=2026-12-05");
        var rows = table.GetProperty("rows").EnumerateArray().Select(r => (Level: r.GetProperty("level").GetInt32(), Title: r.GetProperty("componentTitle").GetString())).ToList();
        rows.Should().Contain((1, "桌面板")).And.Contain((2, "實木板材")).And.Contain((2, "塗料")).And.Contain((1, "角鐵"));
        rows.Where(r => r.Level == 2).Should().HaveCount(2);

        // 現場（唯讀）可以展開；沒有物料表讀取權的人 403
        (await _app.AsUser("floor01").GetAsync($"{Base}/structures/bom/explode?record={t.V2}")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// <summary>U-17：報價複製把報價日期與有效期限清空；報價日期是「預設今天」的必填欄位，所以新報價帶今天，有效期限留白。</summary>
    [Fact]
    public async Task TP16_QuoteCopy_ValidUntilCleared_QuoteDateBackToToday()
    {
        await _rig.OpenAsync("sales");
        var item = await ItemAsync(Admin, "餐桌");
        var q = await _rig.KeysAsync(R.Quote);
        var ql = await _rig.KeysAsync(R.QuoteLine);
        var customer = await PartnerAsync(Admin, "晨曦機械");
        var line = new Dictionary<string, object[]> { [R.QuoteLine] = [new { values = new Dictionary<string, object> { [ql["品項"]] = item, [ql["數量"]] = 2 } }] };
        var old = await Create(R.Quote, new() { [q["客戶"]] = customer, [q["報價日期"]] = "2026-01-05", [q["有效期限"]] = "2026-02-05" }, line);
        var fresh = await _rig.GetAsync(await Create(R.Quote, new() { [q["客戶"]] = customer }, line));

        var copyId = JsonDocument.Parse(await Body(await Admin.PostAsync($"{Base}/records/{old}/copy", null), HttpStatusCode.Created)).RootElement.GetProperty("id").GetInt64();
        var values = (await _rig.GetAsync(copyId)).GetProperty("values");
        values.GetProperty(q["報價日期"]).GetString().Should().Be(fresh.GetProperty("values").GetProperty(q["報價日期"]).GetString(), "清空後依預設帶今天");
        (values.TryGetProperty(q["有效期限"], out var until) ? until.ValueKind : JsonValueKind.Null).Should().Be(JsonValueKind.Null, "有效期限清空");
    }

    // ---- T-P18 ----

    [Fact]
    public async Task TP18_WorkorderTakesOperationsAndFinalSeq()
    {
        var t = await TablesAsync();
        var wo = await WorkorderAsync(t.Table, 10, "2026-12-05");
        var op = await _rig.KeysAsync(WoOp);
        var ops = await OpsAsync(wo);
        ops.Select(o => o.GetProperty("values").GetProperty(op["預計工時"]).GetDecimal()).Should().Equal(5m, 10m, 2m);
        ops.Select(o => o.GetProperty("values").GetProperty(op["物料表工序序號"]).GetInt32()).Should().Equal(10, 20, 30);
        ops.Select(o => o.GetProperty("values").GetProperty(op["工序序號"]).GetString()).Should().Equal(["1", "2", "3"], "工序序號維持 3.2.0 的自動編號");
        ops.Select(o => o.GetProperty("values").GetProperty(op["工作站"]).GetString()).Should().Equal("W1", "A1", "P1");
        var w = await _rig.KeysAsync(R.Workorder);
        (await _rig.GetAsync(wo)).GetProperty("values").GetProperty(w["完工工序序號"]).GetDecimal().Should().Be(30);
    }

    // ---- T-P19 ----

    [Fact]
    public async Task TP19_ChangeBomResyncs_ManualRowKept()
    {
        var t = await TablesAsync();
        var wo = await WorkorderAsync(t.Table, 10, "2026-12-05");
        var op = await _rig.KeysAsync(WoOp);
        var inspect = await ProcessAsync(Admin, "檢驗");
        var current = await _rig.GetAsync(wo);
        await Body(await Admin.PutAsJsonAsync($"{Base}/records/{wo}", new
        {
            values = new Dictionary<string, object>(), rowVersion = current.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object[]> { [WoOp] = [new { values = new Dictionary<string, object> { [op["物料表工序序號"]] = 40, [op["工序"]] = inspect } }] }
        }), HttpStatusCode.OK);
        (await OpsAsync(wo)).Should().HaveCount(4);

        var w = await _rig.KeysAsync(R.Workorder);
        await Body(await _rig.PutAsync(Admin, wo, new() { [w["物料表"]] = t.V1 }), HttpStatusCode.OK);
        var ops = await OpsAsync(wo);
        ops.Select(o => o.GetProperty("values").GetProperty(op["物料表工序序號"]).GetInt32()).Should().BeEquivalentTo([10, 20, 40]);
        ops.Single(o => o.GetProperty("values").GetProperty(op["物料表工序序號"]).GetInt32() == 10).GetProperty("values").GetProperty(op["預計工時"]).GetDecimal()
            .Should().Be(4m, "V1 裁切 0.4 × 10");

        // 數量改了只重算工時
        await Body(await _rig.PutAsync(Admin, wo, new() { [w["工令數量"]] = 5 }), HttpStatusCode.OK);
        (await OpsAsync(wo)).Single(o => o.GetProperty("values").GetProperty(op["物料表工序序號"]).GetInt32() == 20)
            .GetProperty("values").GetProperty(op["預計工時"]).GetDecimal().Should().Be(5m);
    }

    // ---- 權限（§13） ----

    [Fact]
    public async Task Permissions_PlannerFull_FloorReadOnly_ActiveCannotBeDeleted()
    {
        var t = await TablesAsync();
        var floor = _app.AsUser("floor01");
        (await floor.GetAsync($"{Base}/records/{t.V2}")).StatusCode.Should().Be(HttpStatusCode.OK);
        var b = await _rig.KeysAsync(Bom);
        (await floor.PostAsJsonAsync($"{Base}/modules/{Bom}/records", new { values = new Dictionary<string, object> { [b["產出品項"]] = t.Table, [b["版本"]] = "X" } }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var delete = await Admin.DeleteAsync($"{Base}/records/{t.V2}");
        delete.IsSuccessStatusCode.Should().BeFalse("生效的物料表是唯讀，不能刪");
    }
}
