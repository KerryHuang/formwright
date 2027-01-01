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
    private const string Process = "prod-process", WoOp = "prod-wo-op", Report = "prod-report";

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
            new() { [w["品項"]] = await ItemAsync(Admin, "傳動軸"), [w["品名"]] = "傳動軸", [w["工令數量"]] = qty, [w["完工工序序號"]] = 1 },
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
                [("dimension", "尺寸不符"), ("appearance", "外觀不良"), ("function", "功能不良"), ("material", "材料不良"), ("other", "其他")])
            // 品質異常的異常類型、不良原因 pb4 搬到品質管理：QualityPackageTests.Cause_NotFilteredByKind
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
        // 數量位數照單位：公斤 3 位
        var a100 = await ItemAsync(Admin, "六角螺絲", no: "A-100", price: 120, unit: "kg", supply: "外購");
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

    // ---- 群組合併與依賴（pb4 D-12、D-12a、D-12b）----

    [Fact]
    public async Task ProductionOnly_ModulesAndGroups()
    {
        // PB4-17
        var preview = await R.OkAsync(await Admin.PostAsJsonAsync($"{R.Apps}/packages/production/preview", new { groupMap = new Dictionary<string, object>() }), HttpStatusCode.OK);
        var names = preview.GetProperty("groups").EnumerateArray().Select(g => g.GetProperty("name").GetProperty("zh-TW").GetString()).ToList();
        names.Should().Contain(["品保", "生產查詢"]).And.NotContain(["設備", "生產業務", "生產業務主管"]);

        var opened = await _rig.OpenAsync("production");
        opened.GetProperty("modules").EnumerateArray().Select(m => m.GetProperty("key").GetString())
            .Should().BeEquivalentTo([R.Workorder, WoOp, Report, Process, "prod-bom", "prod-bom-line", "prod-bom-op", "prod-wo-material", "prod-mrp-run", "prod-mrp-line"],
                "s4p2 加物料表三個模組、s4p3 加工令用料、s4p5 加 MRP 執行與結果明細（設計 §10：計畫的執行紀錄是生產自己的模組）");
        var apps = (await R.OkAsync(await Admin.GetAsync(R.Apps), HttpStatusCode.OK)).EnumerateArray()
            .ToDictionary(a => a.GetProperty("key").GetString()!, a => a.GetProperty("status").GetString());
        apps.GetValueOrDefault("partner").Should().NotBe("Open", "生產只依賴品項，往來對象不跟著開");
        apps["item"].Should().Be("Open");
    }

    [Fact]
    public async Task SalesViewer_ReadsOrderMasters_NoEdit()
    {
        // PB4-29：V（designer01）只在銷售查詢；只開銷售與生產，生產不再替往來對象授權
        await _rig.OpenAsync("sales");
        await _rig.OpenAsync("production");
        await _rig.AddMemberAsync("銷售查詢", "designer01");
        var v = _app.AsUser("designer01");

        var customer = await PartnerAsync(Admin, "晨曦機械");
        var person = await FieldsByLabel(Admin, BuiltInMasterTests.Contact);
        var contact = R.Id(await R.OkAsync(await Admin.PostAsJsonAsync($"{Base}/modules/{BuiltInMasterTests.Contact}/records",
            new { values = new Dictionary<string, object> { [person["姓名"]] = "王小明", [person["目前公司"]] = customer } })));
        var item = await _rig.A100Async();
        var o = await _rig.KeysAsync(R.Order);
        var ol = await _rig.KeysAsync(R.OrderLine);
        var order = R.Id(await R.OkAsync(await Admin.PostAsJsonAsync($"{Base}/modules/{R.Order}/records", new
        {
            values = new Dictionary<string, object> { [o["客戶"]] = customer, [o["聯絡人"]] = contact },
            details = new Dictionary<string, object[]> { [R.OrderLine] = [new { values = new Dictionary<string, object> { [ol["品項"]] = item, [ol["數量"]] = 2 } }] }
        })));

        var read = await R.OkAsync(await v.GetAsync($"{Base}/records/{order}"), HttpStatusCode.OK);
        foreach (var (field, title) in new[] { ("客戶", "晨曦機械"), ("聯絡人", "王小明") })
        {
            var info = read.GetProperty("references").GetProperty(o[field]);
            info.GetProperty("state").GetString().Should().NotBe("restricted", field);
            info.GetProperty("title").GetString().Should().Be(title, field);
        }
        var line = read.GetProperty("details").GetProperty(R.OrderLine)[0].GetProperty("references").GetProperty(ol["品項"]);
        line.GetProperty("state").GetString().Should().NotBe("restricted");
        line.GetProperty("title").GetString().Should().Be("六角螺絲", "品項 A-100 的標題是名稱");

        // D-12b（2026-11-30 顧問裁決）：讀得到客戶名稱，但銷售自己貢獻的信用等級對銷售查詢隱藏；網站 #161 起是基本欄位、看得到（PWB-05）
        var partner = await JsonOf(await Admin.GetAsync($"{Base}/modules/{BuiltInMasterTests.Partner}"));
        var pf = partner.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray()).ToArray();
        var p = pf.ToDictionary(f => f.GetProperty("label").GetProperty("zh-TW").GetString()!, f => f.GetProperty("key").GetString()!);
        var levelA = pf.Single(f => f.GetProperty("key").GetString() == p["信用等級"]).GetProperty("options").EnumerateArray()
            .Single(x => x.GetProperty("label").GetProperty("zh-TW").GetString() == "A").GetProperty("value").GetString()!;
        (await _rig.PutAsync(Admin, customer, new() { [p["信用等級"]] = levelA, [p["網站"]] = "https://example.test" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var restricted = new[] { p["信用等級"] };
        var adminSees = (await R.OkAsync(await Admin.GetAsync($"{Base}/records/{customer}"), HttpStatusCode.OK)).GetProperty("values");
        restricted.Where(k => !adminSees.TryGetProperty(k, out _)).Should().BeEmpty("對照：值確實存在");
        var cv = (await R.OkAsync(await v.GetAsync($"{Base}/records/{customer}"), HttpStatusCode.OK)).GetProperty("values");
        cv.GetProperty(p["名稱"]).GetString().Should().Be("晨曦機械");
        cv.TryGetProperty(p["信用等級"], out _).Should().BeFalse("銷售查詢看不到客戶信用等級");
        cv.GetProperty(p["網站"]).GetString().Should().Be("https://example.test", "網站是基本欄位，銷售查詢看得到");
        (await _rig.PutAsync(v, customer, new() { [p["網站"]] = "https://other.example.test" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var seen = await R.OkAsync(await v.GetAsync($"{Base}/records/{item}"), HttpStatusCode.OK);
        var i = await FieldsByLabel(Admin, ItemModule);
        seen.GetProperty("values").TryGetProperty(i["品號"], out _).Should().BeTrue();
        seen.GetProperty("values").TryGetProperty(i["參考售價（每預設銷售單位）"], out _).Should().BeFalse("銷售查詢對品項不看價");
        seen.GetProperty("values").TryGetProperty(i["進價（每預設採購單位）"], out _).Should().BeFalse("銷售查詢對品項不看價");

        var other = await PartnerAsync(Admin, "遠見電子");
        (await _rig.PutAsync(v, order, new() { [o["客戶"]] = other })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
