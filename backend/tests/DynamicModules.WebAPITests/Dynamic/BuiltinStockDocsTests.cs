using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.InventoryRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s2g3 調撥、雜項出入庫、領退料（設計 2026-12-03-inventory-enhancement-design.md §8；驗收 T-G21～T-G23）。全部是庫存積木包的宣告。
/// </summary>
public class BuiltinStockDocsTests : IDisposable
{
    private readonly TestApp _app = new(seedDemoPeople: false);
    private readonly HttpClient _admin;

    public BuiltinStockDocsTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private Task<InventoryRig> OpenAsync() => InventoryRig.OpenAsync(_admin, assignMembers: false, purchase: false);

    /// <summary>開單（草稿）：表頭值以 zh-TW 標籤給、一列品項與數量。回傳原始回應。</summary>
    private async Task<HttpResponseMessage> CreateAsync(InventoryRig rig, string code, Dictionary<string, object> header, long item, decimal qty)
    {
        var h = await rig.F(code);
        var l = await rig.F($"{code}-line");
        return await _admin.PostAsJsonAsync($"{Base}/modules/{rig.Key(code)}/records", new
        {
            values = header.ToDictionary(x => h[x.Key], x => x.Value),
            details = new Dictionary<string, object[]>
            {
                [rig.Key($"{code}-line")] = [new { values = new Dictionary<string, object> { [l["品項"]] = item, [l["數量"]] = qty } }]
            }
        });
    }

    private async Task<JsonElement> DraftAsync(InventoryRig rig, string code, Dictionary<string, object> header, long item, decimal qty)
    {
        var res = await CreateAsync(rig, code, header, item, qty);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private async Task<HttpResponseMessage> TryPostAsync(InventoryRig rig, string code, JsonElement draft, string to = "已過帳") =>
        await rig.TransitionAsync(_admin, await rig.GetAsync(Id(draft)), code, to);

    private async Task<JsonElement> PostedAsync(InventoryRig rig, string code, Dictionary<string, object> header, long item, decimal qty)
    {
        var draft = await DraftAsync(rig, code, header, item, qty);
        var res = await TryPostAsync(rig, code, draft);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private static async Task ShouldFailAsync(HttpResponseMessage res, string message)
    {
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        string.Join('\n', JsonSerializer.Deserialize<JsonElement>(body).GetProperty("errors").EnumerateObject()
            .SelectMany(e => e.Value.EnumerateArray().Select(v => v.GetString()))).Should().Contain(message);
    }

    /// <summary>最後 <paramref name="count"/> 筆異動的（類型、倉庫、數量）。</summary>
    private async Task<List<(string? Kind, long? Warehouse, decimal? Qty)>> LastMovesAsync(InventoryRig rig, int count)
    {
        var m = await rig.F("move");
        return (await rig.MovesAsync()).TakeLast(count)
            .Select(x => (Str(x, m["類型"]), Ref(x, m["倉庫"]), Num(x, m["數量（庫存單位，入正出負）"]))).ToList();
    }

    private Task<string> KindAsync(InventoryRig rig, string label) => rig.Opt("move", "類型", label);

    [Fact]
    public async Task TG21_Transfer_TwoMoves_ShortSourceBlocked_SameWarehouseRejected_CancelBlockedWhenConsumed()   // T-G21
    {
        var rig = await OpenAsync();
        var item = await rig.ItemAsync("氣泡水");
        var north = await rig.WarehouseAsync("N", "台北倉");
        var south = await rig.WarehouseAsync("C", "台中倉");
        await rig.OpeningAsync(north, item, 8);
        Dictionary<string, object> Header(long from, long to) => new() { ["調出倉"] = from, ["調入倉"] = to };

        var transfer = await PostedAsync(rig, "transfer", Header(north, south), item, 5);
        (await LastMovesAsync(rig, 2)).Should().BeEquivalentTo(new[]
        {
            ((string?)await KindAsync(rig, "調撥出"), (long?)north, (decimal?)-5m),
            (await KindAsync(rig, "調撥入"), south, 5m)
        });

        var shortDraft = await DraftAsync(rig, "transfer", Header(north, south), item, 4);
        await ShouldFailAsync(await TryPostAsync(rig, "transfer", shortDraft), "庫存不足");

        await ShouldFailAsync(await CreateAsync(rig, "transfer", Header(north, north), item, 1), "調出倉與調入倉不能相同");

        await PostedAsync(rig, "misc", new() { ["類型"] = await rig.Opt("misc", "類型", "雜項出"), ["倉庫"] = south }, item, 3);
        await ShouldFailAsync(await TryPostAsync(rig, "transfer", transfer, "已取消"), "庫存不足");
        (await rig.BalanceAsync(item, north)).Should().Be(3m);

        var back = await PostedAsync(rig, "transfer", Header(north, south), item, 2);
        (await TryPostAsync(rig, "transfer", back, "已取消")).StatusCode.Should().Be(HttpStatusCode.OK, "調入倉夠沖時照常沖銷兩筆");
        (await rig.BalanceAsync(item, north)).Should().Be(3m);
        (await rig.BalanceAsync(item, south)).Should().Be(2m);

        // 比的是倉庫記錄本身：代號一樣的兩個倉庫照常調撥
        var twin = await rig.WarehouseAsync("N", "台北二倉");
        await PostedAsync(rig, "transfer", Header(north, twin), item, 1);
        (await rig.BalanceAsync(item, twin)).Should().Be(1m);
    }

    [Fact]
    public async Task TG22_MiscInOutScrap_MoveKinds_ReasonOptionsExtendable_CancelReverses()   // T-G22
    {
        var rig = await OpenAsync();
        var item = await rig.ItemAsync("清潔劑");
        var wh = await rig.WarehouseAsync("N", "台北倉");
        async Task<Dictionary<string, object>> Header(string type, string? reason = null)
        {
            var h = new Dictionary<string, object> { ["類型"] = await rig.Opt("misc", "類型", type), ["倉庫"] = wh };
            if (reason is not null) h["原因"] = reason;
            return h;
        }

        await PostedAsync(rig, "misc", await Header("雜項入"), item, 10);
        (await LastMovesAsync(rig, 1)).Should().Equal((await KindAsync(rig, "雜項入"), wh, 10m));
        var sample = await PostedAsync(rig, "misc", await Header("雜項出", await rig.Opt("misc", "原因", "樣品")), item, 3);
        (await LastMovesAsync(rig, 1)).Should().Equal((await KindAsync(rig, "雜項出"), wh, -3m));
        await PostedAsync(rig, "misc", await Header("報廢", await rig.Opt("misc", "原因", "過期")), item, 6);
        (await LastMovesAsync(rig, 1)).Should().Equal((await KindAsync(rig, "報廢"), wh, -6m));
        await ShouldFailAsync(await TryPostAsync(rig, "misc", await DraftAsync(rig, "misc", await Header("報廢"), item, 2)), "庫存不足");

        (await TryPostAsync(rig, "misc", sample, "已取消")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await rig.BalanceAsync(item, wh)).Should().Be(4m);

        // 原因選項在設計器增減
        var field = long.Parse((await rig.F("misc"))["原因"][2..]);
        var added = await _admin.PostAsJsonAsync($"{Base}/fields/{field}/options", new { label = new Dictionary<string, string> { ["zh-TW"] = "展示" }, color = "#888888" });
        added.IsSuccessStatusCode.Should().BeTrue(await added.Content.ReadAsStringAsync());
        var module = await JsonOf(await _admin.GetAsync($"{Base}/modules/{rig.Key("misc")}"));
        var value = module.GetProperty("blocks")[0].GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("id").GetInt64() == field)
            .GetProperty("options").EnumerateArray().Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == "展示")
            .GetProperty("value").GetString()!;
        await DraftAsync(rig, "misc", await Header("雜項出", value), item, 1);
    }

    private const string Apps = Base + "/apps", Workorder = "prod-workorder";

    private async Task OpenProductionAsync()
    {
        var body = new { groupMap = new[] { "viewer", "floor", "qa", "planner" }.ToDictionary(g => g, _ => (object)new { mode = "create" }) };
        var res = await _admin.PostAsJsonAsync($"{Apps}/packages/production/open", body);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
    }

    private async Task<long> WorkorderAsync(long item, long warehouse, string status = "已發放")
    {
        var module = await JsonOf(await _admin.GetAsync($"{Base}/modules/{Workorder}"));
        var fields = module.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray()).ToList();
        string Key(string label) => fields.Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == label).GetProperty("key").GetString()!;
        string Status(string label) => fields.Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == "狀態").GetProperty("options")
            .EnumerateArray().Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == label).GetProperty("value").GetString()!;
        var created = await PostOk(_admin, $"{Base}/modules/{Workorder}/records",
            new { values = new Dictionary<string, object> { [Key("品項")] = item, [Key("品名")] = "成品乙", [Key("工令數量")] = 100, [Key("完工工序序號")] = 1 } });
        // 照工令狀態機走到目標狀態
        string[] path = status switch
        {
            "草稿" => [], "已發放" => ["已發放"], "已取消" => ["已取消"], "完工" => ["已發放", "生產中", "完工"], _ => ["已發放", status]
        };
        var current = created;
        foreach (var step in path)
        {
            var values = new Dictionary<string, object> { [Key("狀態")] = Status(step), [Key("入庫倉")] = warehouse };
            if (step == "完工") values[Key("短交結案")] = true;   // 沒報工直接完工
            if (step == "暫停") values[Key("暫停原因")] = fields.Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == "暫停原因")
                .GetProperty("options").EnumerateArray().First().GetProperty("value").GetString()!;
            var put = await _admin.PutAsJsonAsync($"{Base}/records/{Id(created)}", new
            {
                values,
                rowVersion = current.GetProperty("rowVersion").GetString()
            });
            put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
            current = await JsonOf(put);
        }
        return Id(created);
    }

    [Fact]
    public async Task TG23_IssueAndReturn_ReturnCannotExceedIssued_PerWorkorderAndItem()   // T-G23
    {
        await OpenProductionAsync();
        var rig = await OpenAsync();
        var item = await rig.ItemAsync("原料甲");
        var wh = await rig.WarehouseAsync("N", "原料倉");
        await rig.OpeningAsync(wh, item, 100);
        var order = await WorkorderAsync(await rig.ItemAsync("成品乙"), wh);
        var issue = await rig.Opt("issue", "類型", "領料");
        var back = await rig.Opt("issue", "類型", "退料");
        Dictionary<string, object> Header(string type, long? workorder = null)
        {
            var h = new Dictionary<string, object> { ["類型"] = type, ["倉庫"] = wh };
            if (workorder is { } w) h["工令"] = w;
            return h;
        }

        var issued = await PostedAsync(rig, "issue", Header(issue, order), item, 10);
        (await LastMovesAsync(rig, 1)).Should().Equal((await KindAsync(rig, "生產領用"), wh, -10m));
        var returned = await PostedAsync(rig, "issue", Header(back, order), item, 4);
        (await LastMovesAsync(rig, 1)).Should().Equal((await KindAsync(rig, "生產退料"), wh, 4m));

        var over = await DraftAsync(rig, "issue", Header(back, order), item, 7);
        await ShouldFailAsync(await TryPostAsync(rig, "issue", over), "退料超過已領");
        (await rig.BalanceAsync(item, wh)).Should().Be(94m, "整筆回滾");
        await ShouldFailAsync(await TryPostAsync(rig, "issue", issued, "已取消"), "退料超過已領");

        // 已領數量按〔工令, 品項〕分開算：別的工令、別的品項領過的不能拿來退
        var otherOrder = await WorkorderAsync(await rig.ItemAsync("成品丙"), wh);
        var otherItem = await rig.ItemAsync("原料乙");
        await rig.OpeningAsync(wh, otherItem, 10);
        await ShouldFailAsync(await TryPostAsync(rig, "issue", await DraftAsync(rig, "issue", Header(back, otherOrder), item, 1)), "退料超過已領");
        await ShouldFailAsync(await TryPostAsync(rig, "issue", await DraftAsync(rig, "issue", Header(back, order), otherItem, 1)), "退料超過已領");
        await PostedAsync(rig, "issue", Header(issue, otherOrder), otherItem, 2);
        await ShouldFailAsync(await TryPostAsync(rig, "issue", await DraftAsync(rig, "issue", Header(back, order), otherItem, 1)), "退料超過已領");
        await ShouldFailAsync(await TryPostAsync(rig, "issue", await DraftAsync(rig, "issue", Header(back, otherOrder), item, 1)), "退料超過已領");
        await PostedAsync(rig, "issue", Header(back, otherOrder), otherItem, 2);

        // 沒填工令的不檢查
        await PostedAsync(rig, "issue", Header(back), item, 50);

        (await TryPostAsync(rig, "issue", returned, "已取消")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await TryPostAsync(rig, "issue", issued, "已取消")).StatusCode.Should().Be(HttpStatusCode.OK, "退料先取消後，領料可取消");
        (await rig.BalanceAsync(item, wh)).Should().Be(150m);
        await ShouldFailAsync(await TryPostAsync(rig, "issue", await DraftAsync(rig, "issue", Header(back, order), item, 1)), "退料超過已領");
    }

    [Fact]
    public async Task TG23_InventoryOnly_NoWorkorderField_IssuePosts()   // T-G23 步驟 4
    {
        var rig = await OpenAsync();
        var item = await rig.ItemAsync("辦公耗材");
        var wh = await rig.WarehouseAsync("N", "台北倉");
        await rig.OpeningAsync(wh, item, 5);
        (await rig.F("issue")).Keys.Should().NotContain("工令");

        await PostedAsync(rig, "issue", new() { ["類型"] = await rig.Opt("issue", "類型", "領料"), ["倉庫"] = wh }, item, 2);
        (await rig.BalanceAsync(item, wh)).Should().Be(3m);
        await PostedAsync(rig, "issue", new() { ["類型"] = await rig.Opt("issue", "類型", "退料"), ["倉庫"] = wh }, item, 1);
        (await rig.BalanceAsync(item, wh)).Should().Be(4m);
    }

    private async Task CloseProductionAsync() =>
        (await _admin.PostAsJsonAsync($"{Apps}/production/close", new { cascade = false })).EnsureSuccessStatusCode();

    private async Task ReopenProductionAsync()
    {
        var res = await _admin.PostAsync($"{Apps}/production/reopen", null);
        res.IsSuccessStatusCode.Should().BeTrue(await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task TG23_ProductionClosed_WorkorderDocBlocked_PlainIssuePosts()   // 生產整合不能記帳時不得漏記領料帳
    {
        await OpenProductionAsync();
        var rig = await OpenAsync();
        var item = await rig.ItemAsync("原料甲");
        var wh = await rig.WarehouseAsync("N", "原料倉");
        await rig.OpeningAsync(wh, item, 100);
        var order = await WorkorderAsync(await rig.ItemAsync("成品乙"), wh);
        var issue = await rig.Opt("issue", "類型", "領料");
        var back = await rig.Opt("issue", "類型", "退料");

        await PostedAsync(rig, "issue", new() { ["類型"] = issue, ["倉庫"] = wh, ["工令"] = order }, item, 10);
        var draft = await DraftAsync(rig, "issue", new() { ["類型"] = back, ["倉庫"] = wh, ["工令"] = order }, item, 4);
        var plain = await DraftAsync(rig, "issue", new() { ["類型"] = issue, ["倉庫"] = wh }, item, 1);
        var moves = (await rig.MovesAsync()).Count;
        await CloseProductionAsync();

        var blocked = await TryPostAsync(rig, "issue", draft);
        blocked.StatusCode.Should().Be(HttpStatusCode.Conflict, await blocked.Content.ReadAsStringAsync());
        (await rig.MovesAsync()).Count.Should().Be(moves, "整筆沒過帳");
        (await rig.BalanceAsync(item, wh)).Should().Be(90m);

        (await TryPostAsync(rig, "issue", plain)).StatusCode.Should().Be(HttpStatusCode.OK, "沒帶工令的部門領用照常過帳");

        await ReopenProductionAsync();
        var posted = await TryPostAsync(rig, "issue", draft);
        posted.StatusCode.Should().Be(HttpStatusCode.OK, await posted.Content.ReadAsStringAsync());
        await ShouldFailAsync(await TryPostAsync(rig, "issue",
            await DraftAsync(rig, "issue", new() { ["類型"] = back, ["倉庫"] = wh, ["工令"] = order }, item, 7)), "退料超過已領");
    }

    [Fact]   // 停用整合（兩個積木包都開著）同樣擋帶工令的過帳
    public async Task TG23_IntegrationDisabled_WorkorderDocBlocked()
    {
        await OpenProductionAsync();
        var rig = await OpenAsync();
        var item = await rig.ItemAsync("原料甲");
        var wh = await rig.WarehouseAsync("N", "原料倉");
        await rig.OpeningAsync(wh, item, 10);
        var order = await WorkorderAsync(await rig.ItemAsync("成品乙"), wh);
        var draft = await DraftAsync(rig, "issue", new() { ["類型"] = await rig.Opt("issue", "類型", "領料"), ["倉庫"] = wh, ["工令"] = order }, item, 1);
        var disable = await _admin.PutAsJsonAsync($"{Apps}/inventory/integrations/fromProduction", new { enabled = false });
        disable.StatusCode.Should().Be(HttpStatusCode.OK, await disable.Content.ReadAsStringAsync());

        var res = await TryPostAsync(rig, "issue", draft);
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, await res.Content.ReadAsStringAsync());
        (await rig.BalanceAsync(item, wh)).Should().Be(10m);
    }

    [Fact]
    public async Task TG23_WorkorderCandidates_OnlyReleasedRunningHold()   // T-G23 步驟 3
    {
        await OpenProductionAsync();
        var rig = await OpenAsync();
        var item = await rig.ItemAsync("原料甲");
        var wh = await rig.WarehouseAsync("N", "原料倉");
        await rig.OpeningAsync(wh, item, 100);
        var product = await rig.ItemAsync("成品乙");
        var issue = await rig.Opt("issue", "類型", "領料");
        Dictionary<string, object> Header(long order) => new() { ["類型"] = issue, ["倉庫"] = wh, ["工令"] = order };

        foreach (var status in new[] { "草稿", "完工", "已取消" })
        {
            var res = await CreateAsync(rig, "issue", Header(await WorkorderAsync(product, wh, status)), item, 1);
            res.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"{status} 的工令不能領料：{await res.Content.ReadAsStringAsync()}");
        }
        foreach (var status in new[] { "已發放", "生產中", "暫停" })
            await PostedAsync(rig, "issue", Header(await WorkorderAsync(product, wh, status)), item, 1);
    }

    [Theory]   // 守衛符號解析不到就不啟用整合，不能丟掉解析不到的選項放寬守衛
    [InlineData("production/workorder.status", "nope")]
    [InlineData("production/workorder.nope", "released")]
    public async Task IntegrationRefGuard_UnknownSymbol_IntegrationNotEnabled(string field, string option)
    {
        var package = JsonNode.Parse(File.ReadAllText(Path.Combine(AppCatalog.DefaultDirectory, "inventory.app.json")))!;
        package["manifest"]!["id"] = "inventory-copy";
        var guard = package["integrations"]!.AsArray().Single(i => (string?)i!["code"] == "fromProduction")!["fields"]!.AsArray()
            .Single(f => (string?)f!["module"] == "issue" && (string?)f["code"] == "workOrder")!["config"]!["refGuard"]!;
        guard["field"] = field;
        guard["in"] = new JsonArray("released", option);
        var imported = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(package.ToJsonString(), Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await imported.Content.ReadAsStringAsync());
        await OpenProductionAsync();
        var rig = await InventoryRig.OpenAsync(_admin, assignMembers: false, purchase: false, packageId: "inventory-copy");

        // 匯入的套件整合預設關閉；啟用時解析不到守衛符號就不安裝
        var enable = await _admin.PutAsJsonAsync($"{Apps}/inventory-copy/integrations/fromProduction", new { enabled = true });
        var detail = await enable.Content.ReadAsStringAsync();

        var app = await JsonOf(await _admin.GetAsync($"{Apps}/inventory-copy"));
        var integration = app.GetProperty("integrations").EnumerateArray().Single(i => i.GetProperty("code").GetString() == "fromProduction");
        integration.GetProperty("status").GetString().Should().Be("Blocked", $"{enable.StatusCode} {detail} {integration.GetRawText()}");
        integration.GetProperty("installed").GetBoolean().Should().BeFalse();
        (await rig.F("issue")).Keys.Should().NotContain("工令");
    }
}
