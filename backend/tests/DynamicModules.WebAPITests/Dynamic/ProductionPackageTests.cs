using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// pb2 生產積木包 production（設計 2026-11-29-pb2-sales-package-design.md D-11～D-13、已知限制 4）：
/// 工序改主檔、不良原因與異常類型改通用選項、數量 3 位小數。
/// </summary>
public class ProductionPackageTests : IDisposable
{
    private const string Process = "prod-process", WoOp = "prod-wo-op", Report = "prod-report", Shipment = "mes-shipment";

    private readonly TestApp _app = new();
    private readonly R _rig;

    public ProductionPackageTests() => _rig = new R(_app);

    public void Dispose() => _app.Dispose();

    private HttpClient Admin => _rig.Admin;

    private async Task<HttpResponseMessage> TryCreate(string module, Dictionary<string, object> values, Dictionary<string, object[]>? details = null) =>
        await Admin.PostAsJsonAsync($"{Base}/modules/{module}/records", new { values, details });

    private async Task<long> Create(string module, Dictionary<string, object> values, Dictionary<string, object[]>? details = null) =>
        R.Id(await R.OkAsync(await TryCreate(module, values, details)));

    private async Task<long> ProcessAsync(string code, string name, decimal hours)
    {
        var p = await _rig.KeysAsync(Process);
        return await Create(Process, new() { [p["代碼"]] = code, [p["名稱"]] = name, [p["標準工時"]] = hours });
    }

    /// <summary>工令（自製實物品項）；<paramref name="ops"/> 是製程明細各列的值。</summary>
    private async Task<HttpResponseMessage> TryWorkorder(decimal qty, params Dictionary<string, object>[] ops)
    {
        var w = await _rig.KeysAsync(R.Workorder);
        return await TryCreate(R.Workorder,
            new() { [w["品項"]] = await ItemAsync(Admin, "傳動軸"), [w["品名"]] = "傳動軸", [w["工令數量"]] = qty, [w["末道工序序號"]] = 1 },
            new() { [WoOp] = ops.Select(v => (object)new { values = v }).ToArray() });
    }

    private async Task<JsonElement> FirstOpAsync(long workorder) =>
        (await _rig.GetAsync(workorder)).GetProperty("details").GetProperty(WoOp)[0].GetProperty("values");

    private static decimal Num(JsonElement record, string key) => record.GetProperty("values").GetProperty(key).GetDecimal();

    // ---- 工序主檔（D-11；PB2-17、17A、17C）----

    [Fact]
    public async Task ProductionOnly_ProcessListEmpty_CreateAndUse()
    {
        // PB2-17C
        await _rig.OpenAsync("production");
        var list = await R.OkAsync(await Admin.GetAsync($"{Base}/modules/{Process}/records/paged?currentPage=1&pagesSize=20"), HttpStatusCode.OK);
        list.GetProperty("items").GetArrayLength().Should().Be(0, "積木包不帶工序記錄");

        var pack = await ProcessAsync("PK", "包裝", 0.5m);
        var op = await _rig.KeysAsync(WoOp);
        var wo = R.Id(await R.OkAsync(await TryWorkorder(10, new Dictionary<string, object> { [op["工序"]] = pack })));

        var row = await FirstOpAsync(wo);
        row.GetProperty(op["工序"]).GetInt64().Should().Be(pack);
        row.GetProperty(op["預計工時"]).GetDecimal().Should().Be(0.5m);
        var process = await _rig.GetAsync(pack);
        process.GetProperty("values").GetProperty((await _rig.KeysAsync(Process))["啟用"]).GetBoolean().Should().BeTrue("啟用預設是");
    }

    [Fact]
    public async Task WoOp_ProcessFillsStandardHours()
    {
        // PB2-17 後端：帶值是預設值，自己填的預計工時照用
        await _rig.OpenAsync("production");
        var assemble = await ProcessAsync("AS", "組裝", 1.5m);
        var op = await _rig.KeysAsync(WoOp);

        var filled = R.Id(await R.OkAsync(await TryWorkorder(10, new Dictionary<string, object> { [op["工序"]] = assemble })));
        var typed = R.Id(await R.OkAsync(await TryWorkorder(10, new Dictionary<string, object> { [op["工序"]] = assemble, [op["預計工時"]] = 4 })));

        (await FirstOpAsync(filled)).GetProperty(op["預計工時"]).GetDecimal().Should().Be(1.5m);
        (await FirstOpAsync(typed)).GetProperty(op["預計工時"]).GetDecimal().Should().Be(4m);
    }

    [Fact]
    public async Task WoOp_ProcessMissing_Rejected()
    {
        // PB2-17A 後端
        await _rig.OpenAsync("production");
        var op = await _rig.KeysAsync(WoOp);

        var res = await TryWorkorder(10, new Dictionary<string, object> { [op["工作站"]] = "ASM-1" });

        var body = R.Text(await res.Content.ReadAsStringAsync());
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain(op["工序"]).And.Contain("此欄位必填");
        // 明細跟著表頭存：整張工令沒存進去，這一列也就沒有
        var saved = await R.OkAsync(await Admin.GetAsync($"{Base}/modules/{R.Workorder}/records/paged?currentPage=1&pagesSize=20"), HttpStatusCode.OK);
        saved.GetProperty("items").GetArrayLength().Should().Be(0);
    }

    // ---- 通用選項（D-12；PB2-17B）----

    [Fact]
    public async Task Options_AreGeneric()
    {
        // PB2-17B 後端
        var json = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "apps", "production.app.json"));
        var package = JsonNode.Parse(json)!;
        await _rig.OpenAsync("production");

        var cases = new (string Module, string ModuleKey, string Field, string Label, (string Code, string Label)[] Options)[]
        {
            ("report", Report, "defectReason", "不良原因",
                [("dimension", "尺寸不符"), ("appearance", "外觀不良"), ("function", "功能不良"), ("material", "材料不良"), ("other", "其他")]),
            ("quality", R.Quality, "kind", "異常類型",
                [("appearance", "外觀"), ("dimension", "尺寸"), ("function", "功能"), ("material", "材料"), ("other", "其他")]),
            ("quality", R.Quality, "cause", "不良原因",
                [("man", "人員"), ("machine", "設備"), ("cause-material", "材料"), ("method", "方法"), ("environment", "環境"), ("cause-other", "其他")])
        };
        foreach (var c in cases)
        {
            var field = package["modules"]!.AsArray().Single(m => m!["code"]!.GetValue<string>() == c.Module)!["blocks"]!.AsArray()
                .SelectMany(b => b!["fields"]!.AsArray()).Single(f => f!["code"]!.GetValue<string>() == c.Field)!;
            field["options"]!.AsArray().Select(o => (o!["code"]!.GetValue<string>(), o["label"]!["zh-TW"]!.GetValue<string>()))
                .Should().Equal(c.Options, c.Field);
            (await _rig.FieldsAsync(c.ModuleKey)).Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == c.Label)
                .GetProperty("options").EnumerateArray().Select(o => o.GetProperty("label").GetProperty("zh-TW").GetString())
                .Should().Equal(c.Options.Select(o => o.Label), c.Field);
        }
        json.Should().NotContain("optionFilter").And.NotContain("毛邊").And.NotContain("裂紋").And.NotContain("刮傷");
    }

    // ---- 數量 3 位（D-13；PB2-15、16）----

    [Fact]
    public async Task Report_DecimalGoodQty_RemainingAndOverLimit()
    {
        // PB2-16
        await _rig.OpenAsync("production");
        var assemble = await ProcessAsync("AS", "組裝", 1.5m);
        var op = await _rig.KeysAsync(WoOp);
        var wo = R.Id(await R.OkAsync(await TryWorkorder(12.5m, new Dictionary<string, object> { [op["工序"]] = assemble })));
        await _rig.MoveAsync(wo, R.Workorder, "狀態", "已發放");
        var r = await _rig.KeysAsync(Report);

        var first = await R.OkAsync(await TryCreate(Report, new()
        {
            [r["工令"]] = wo, [r["工序序號"]] = 1, [r["工序"]] = assemble, [r["良品數"]] = 12.25m, [r["不良數"]] = 0.25m,
            [r["不良原因"]] = await _rig.OptionAsync(Report, "不良原因", "其他")
        }));

        Num(first, r["合計數"]).Should().Be(12.5m);
        var w = await _rig.KeysAsync(R.Workorder);
        var after = await _rig.GetAsync(wo);
        Num(after, w["已完工量"]).Should().Be(12.25m);
        Num(after, w["剩餘量"]).Should().Be(0.25m);
        Num(after, w["不良總數"]).Should().Be(0.25m);

        var over = await TryCreate(Report, new() { [r["工令"]] = wo, [r["工序序號"]] = 1, [r["工序"]] = assemble, [r["良品數"]] = 0.5m });

        var body = R.Text(await over.Content.ReadAsStringAsync());
        over.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("此工序累計良品數超過工令數量");
    }

    [Fact]
    public async Task OrderLine_Qty_ThreeDecimals()
    {
        // PB2-15 後端：金額欄位是小數 0 位的公式（中點遠離零進位），120 × 2.125 剛好 255
        await _rig.OpenAsync("sales");
        var o = await _rig.KeysAsync(R.Order);
        var ol = await _rig.KeysAsync(R.OrderLine);
        var a100 = await _rig.A100Async();
        var customer = await PartnerAsync(Admin, "晨曦機械");
        Task<HttpResponseMessage> Order(decimal qty) => TryCreate(R.Order, new() { [o["客戶"]] = customer },
            new() { [R.OrderLine] = [new { values = new Dictionary<string, object> { [ol["品項"]] = a100, [ol["數量"]] = qty } }] });

        var saved = await R.OkAsync(await Order(2.125m));

        var row = (await _rig.GetAsync(R.Id(saved))).GetProperty("details").GetProperty(R.OrderLine)[0];
        Num(row, ol["數量"]).Should().Be(2.125m);
        Num(row, ol["金額"]).Should().Be(255m);

        var blocked = await Order(2.1255m);
        var body = R.Text(await blocked.Content.ReadAsStringAsync());
        blocked.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("小數最多 3 位");

        var q = await _rig.KeysAsync(R.QuoteLine);
        var (quote, _) = await _rig.ApprovedQuoteAsync(a100, 2.125m, customer);
        Num((await _rig.GetAsync(quote)).GetProperty("details").GetProperty(R.QuoteLine)[0], q["數量"]).Should().Be(2.125m, "報價明細同樣 3 位");
    }

    [Fact]
    public async Task Shipment_ThreeDecimals_StockOutCurrentBehavior()
    {
        // 已知限制 4 已解除：pb3 D-13 把庫存異動 qty 改成 3 位，出貨 1.125 照實扣。stockOut 整合在 pb3 Task 3 刪除時一起移除這個案例
        await _rig.OpenAsync("production");
        var inventory = await InventoryRig.OpenAsync(Admin, assignMembers: false);
        var item = await inventory.ItemAsync("傳動軸成品");
        var warehouse = await inventory.WarehouseAsync("WH-F", "成品倉");
        await inventory.OpeningAsync(warehouse, item, 10);
        var assemble = await ProcessAsync("AS", "組裝", 1.5m);
        var op = await _rig.KeysAsync(WoOp);
        var wo = R.Id(await R.OkAsync(await TryWorkorder(1.125m, new Dictionary<string, object> { [op["工序"]] = assemble })));
        await _rig.MoveAsync(wo, R.Workorder, "狀態", "已發放");
        var r = await _rig.KeysAsync(Report);
        await Create(Report, new() { [r["工令"]] = wo, [r["工序序號"]] = 1, [r["工序"]] = assemble, [r["良品數"]] = 1.125m });
        await _rig.MoveAsync(wo, R.Workorder, "狀態", "完工");
        var s = await _rig.KeysAsync(Shipment);
        var shipment = await Create(Shipment, new()
        {
            [s["工令"]] = wo, [s["客戶"]] = await PartnerAsync(Admin, "宏達科技"), [s["出貨數量"]] = 1.125m,
            [s["品項"]] = item, [s["出庫倉"]] = warehouse
        });
        Num(await _rig.GetAsync(shipment), s["工令完工量"]).Should().Be(1.125m);

        await _rig.MoveAsync(shipment, Shipment, "狀態", "已出貨");

        (await inventory.BalanceAsync(item, warehouse)).Should().Be(8.875m, "庫存異動 3 位，照實扣 1.125");

        await _rig.MoveAsync(shipment, Shipment, "狀態", "已取消");
        (await inventory.BalanceAsync(item, warehouse)).Should().Be(10m, "沖銷照原異動抵銷，不留尾差");
    }

    // ---- 依工序分組與列印（D-11）----

    [Fact]
    public async Task DefectByProcessReport_GroupsByProcessTitle()
    {
        await _rig.OpenAsync("production");
        var assemble = await ProcessAsync("AS", "組裝", 1.5m);
        var pack = await ProcessAsync("PK", "包裝", 0.5m);
        var op = await _rig.KeysAsync(WoOp);
        var wo = R.Id(await R.OkAsync(await TryWorkorder(10, new Dictionary<string, object> { [op["工序"]] = assemble })));
        await _rig.MoveAsync(wo, R.Workorder, "狀態", "已發放");
        var r = await _rig.KeysAsync(Report);
        foreach (var (process, good) in new[] { (assemble, 3m), (pack, 2m) })
            await Create(Report, new() { [r["工令"]] = wo, [r["工序序號"]] = process == assemble ? 1 : 2, [r["工序"]] = process, [r["良品數"]] = good });

        var reports = await R.OkAsync(await Admin.GetAsync($"{Base}/reports"), HttpStatusCode.OK);
        var report = reports.EnumerateArray().Single(x => x.GetProperty("name").GetProperty("zh-TW").GetString() == "各工序良品與不良");
        var run = await R.OkAsync(await Admin.PostAsJsonAsync($"{Base}/reports/{report.GetProperty("id").GetInt64()}/run", new { }), HttpStatusCode.OK);

        run.GetProperty("groups").EnumerateArray()
            .Select(g => (g.GetProperty("groupLabels")[0].GetString(), g.GetProperty("values").GetProperty("good").GetDecimal()))
            .Should().BeEquivalentTo([((string?)"組裝", 3m), ("包裝", 2m)]);

        var html = await (await Admin.GetAsync($"{Base}/records/{wo}/print/mes-wo-sheet?locale=zh-TW")).Content.ReadAsStringAsync();
        html.Should().Contain("組裝", "列印的製程明細印工序名稱");
    }
}
