using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>MES 改用主檔品項（apps/production.app.json，共用主檔設計 §11.2；方法名前綴 P0_n 是驗收案例編號）。</summary>
public class MesItemMasterTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private readonly TestApp _app = new(seedDemoPeople: false, fileDatabase: true);
    private readonly HttpClient _admin;
    private InventoryRig? _inv;

    public MesItemMasterTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private static async Task Open(HttpClient admin, string id)
    {
        string[] groups = id switch
        {
            "production" => ["sales", "salesManager", "floor", "maint", "qa", "planner"],
            "crm" => ["sales", "manager"],
            "sales" => ["sales", "manager", "viewer"],
            _ => ["buyer", "keeper", "manager"]
        };
        var res = await admin.PostAsJsonAsync($"{Apps}/packages/{id}/open",
            new { groupMap = groups.ToDictionary(g => g, _ => (object)new { mode = "create" }) });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
    }

    private async Task OpenInventory() => _inv = await InventoryRig.OpenAsync(_admin, assignMembers: false);

    private static long Id(JsonElement record) => record.GetProperty("id").GetInt64();

    private static string? Str(JsonElement record, string key) =>
        record.GetProperty("values").TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static decimal? Num(JsonElement record, string key) =>
        record.GetProperty("values").TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : null;

    private async Task<JsonElement> Get(long id) => await JsonOf(await _admin.GetAsync($"{Base}/records/{id}"));

    private async Task<string> Option(string module, string field, string label)
    {
        var m = await JsonOf(await _admin.GetAsync($"{Base}/modules/{module}"));
        return m.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == field).GetProperty("options").EnumerateArray()
            .Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == label).GetProperty("value").GetString()!;
    }

    private async Task<HttpResponseMessage> Post(string module, Dictionary<string, object> byLabel)
    {
        var f = await FieldsByLabel(_admin, module);
        return await _admin.PostAsJsonAsync($"{Base}/modules/{module}/records", new { values = byLabel.ToDictionary(v => f[v.Key], v => v.Value) });
    }

    private static async Task<JsonElement> Created(HttpResponseMessage res)
    {
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private async Task<HttpResponseMessage> TryMove(long id, string module, string status, Dictionary<string, object>? extra = null)
    {
        var f = await FieldsByLabel(_admin, module);
        var values = (extra ?? []).ToDictionary(v => f[v.Key], v => v.Value);
        values[f["狀態"]] = await Option(module, "狀態", status);
        return await _admin.PutAsJsonAsync($"{Base}/records/{id}", new { values, rowVersion = (await Get(id)).GetProperty("rowVersion").GetString() });
    }

    private async Task Move(long id, string module, string status)
    {
        var res = await TryMove(id, module, status);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    /// <summary>品項 item 的完工工令（只有一道工序，報工完就能完工）。</summary>
    private async Task<long> DoneWorkOrder(long item, int qty = 10)
    {
        var id = Id(await Created(await Post("prod-workorder", new() { ["品項"] = item, ["工令數量"] = qty, ["末道工序序號"] = 1 })));
        await Move(id, "prod-workorder", "已發放");
        await Created(await Post("prod-report", new()
        {
            ["工令"] = id, ["工序序號"] = 1, ["工序"] = await Option("prod-report", "工序", "備料"), ["良品數"] = qty, ["不良數"] = 0
        }));
        await Move(id, "prod-workorder", "完工");
        return id;
    }

    private long? _customer;

    private async Task<long> Shipment(long workOrder, int qty, long? item = null, long? warehouse = null)
    {
        _customer ??= await PartnerAsync(_admin, "宏達科技");
        var values = new Dictionary<string, object> { ["工令"] = workOrder, ["客戶"] = _customer.Value, ["出貨數量"] = qty };
        if (item is { } i) values["品項"] = i;
        if (warehouse is { } w) values["出庫倉"] = w;
        return Id(await Created(await Post("mes-shipment", values)));
    }

    // ---- P0-3 ----

    public static TheoryData<string> Orders => new()
    {
        "crm,production,inventory", "crm,inventory,production", "production,crm,inventory",
        "production,inventory,crm", "inventory,crm,production", "inventory,production,crm"
    };

    [Theory]
    [MemberData(nameof(Orders))]
    public async Task P0_3_OpenOrder_DoesNotChangeItemFields(string order)
    {
        foreach (var id in order.Split(',')) await Open(_admin, id);

        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var module = db.Set<Module>().Single(m => m.Key == ItemModule);
        var blocks = db.Set<Block>().Where(b => b.ModuleId == module.Id).OrderBy(b => b.Sequence).ToList();
        var fields = blocks.Select(b => db.Set<Field>().Where(f => f.BlockId == b.Id && f.Status == FieldStatus.Active).OrderBy(f => f.Sequence)
            .ToList().Select(f => f.LabelI18n.Resolve("zh-TW")).ToList()).ToList();

        blocks.Select(b => b.LabelI18n.Resolve("zh-TW")).Should().Equal("基本資料", "進銷存");
        fields[0].Should().Equal("品號", "名稱", "品項類型", "分類", "單位", "參考售價", "進價", "供應方式", "所屬款式", "啟用");
        fields[1].Should().Equal("安全庫存");
    }

    // ---- P0-8、P0-11 ----

    [Fact]
    public async Task P0_8_WorkOrderAndLines_SnapshotTheItem()
    {
        await Open(_admin, "production");
        var item = await ItemAsync(_admin, "示範品", "A-100", price: 100, cost: 60, unit: "個");

        var wo = await Created(await Post("prod-workorder", new() { ["品項"] = item, ["工令數量"] = 5 }));
        var w = await FieldsByLabel(_admin, "prod-workorder");
        Str(wo, w["品號"]).Should().Be("A-100");
        Str(wo, w["品名"]).Should().Be("示範品");
        Str(wo, w["單位"]).Should().Be("個");
        var renamed = await _admin.PutAsJsonAsync($"{Base}/records/{Id(wo)}", new
        {
            values = new Dictionary<string, object> { [w["品名"]] = "示範品（藍）" }, rowVersion = wo.GetProperty("rowVersion").GetString()
        });
        renamed.StatusCode.Should().Be(HttpStatusCode.OK, await renamed.Content.ReadAsStringAsync());
        var saved = await Get(Id(wo));
        Str(saved, w["品號"]).Should().Be("A-100");
        Str(saved, w["品名"]).Should().Be("示範品（藍）");

        // pb2 起報價、訂單在銷售積木包，明細的品項快照照舊
        await Open(_admin, "sales");
        var customer = await PartnerAsync(_admin, "宏達科技");
        var (line, l) = await HeaderWithLine("sales-order", customer, "sales-order-line", new() { ["品項"] = item, ["數量"] = 2 });
        Str(line, l["品號"]).Should().Be("A-100");
        Str(line, l["品名"]).Should().Be("示範品");
        Str(line, l["單位"]).Should().Be("個");
        Num(line, l["單價"]).Should().Be(100m);

        var (quoteLine, q) = await HeaderWithLine("sales-quote", customer, "sales-quote-line",
            new() { ["品號"] = "X-1", ["品名"] = "手打品", ["數量"] = 1 });
        Str(quoteLine, q["品號"]).Should().Be("X-1");
        Num(quoteLine, q["品項"]).Should().BeNull();
    }

    /// <summary>一張只填客戶的表頭加一列明細；回傳存好的那列與明細的欄位對照。</summary>
    private async Task<(JsonElement Line, Dictionary<string, string> Fields)> HeaderWithLine(
        string header, long customer, string lineModule, Dictionary<string, object> lineValues)
    {
        var h = await FieldsByLabel(_admin, header);
        var l = await FieldsByLabel(_admin, lineModule);
        var doc = await Created(await _admin.PostAsJsonAsync($"{Base}/modules/{header}/records", new
        {
            values = new Dictionary<string, object> { [h["客戶"]] = customer },
            details = new Dictionary<string, object[]> { [lineModule] = [new { values = lineValues.ToDictionary(v => l[v.Key], v => v.Value) }] }
        }));
        return (doc.GetProperty("details").GetProperty(lineModule)[0], l);
    }

    [Fact]
    public async Task P0_11_WorkOrder_RejectsServiceItems_AndRequiresAnItem()
    {
        await Open(_admin, "production");
        var part = await ItemAsync(_admin, "示範品", "A-100");
        var service = await ItemAsync(_admin, "安裝服務", "S-1", type: "服務");
        var w = await FieldsByLabel(_admin, "prod-workorder");

        var guarded = await Post("prod-workorder", new() { ["品項"] = service, ["工令數量"] = 1 });
        guarded.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JsonOf(guarded)).GetProperty("errors").TryGetProperty(w["品項"], out _).Should().BeTrue(await guarded.Content.ReadAsStringAsync());

        var missing = await Post("prod-workorder", new() { ["品名"] = "沒選品項", ["工令數量"] = 1 });
        missing.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JsonOf(missing)).GetProperty("errors").EnumerateObject().Select(e => e.Name).Should().Equal(w["品項"]);

        await Created(await Post("prod-workorder", new() { ["品項"] = part, ["工令數量"] = 1 }));
    }

    // ---- 出貨單 ----

    [Fact]
    public async Task MesShipment_RejectsServiceItems()
    {
        await Open(_admin, "production");
        var part = await ItemAsync(_admin, "示範品", "A-100");
        var service = await ItemAsync(_admin, "安裝服務", "S-1", type: "服務");
        var wo = await DoneWorkOrder(part);
        var customer = await PartnerAsync(_admin, "宏達科技");

        var res = await Post("mes-shipment", new() { ["工令"] = wo, ["客戶"] = customer, ["出貨數量"] = 1, ["品項"] = service });

        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var s = await FieldsByLabel(_admin, "mes-shipment");
        (await JsonOf(res)).GetProperty("errors").TryGetProperty(s["品項"], out _).Should().BeTrue(await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task MesShipment_ItemIsNotFilledFromTheWorkOrder()
    {
        await Open(_admin, "production");
        var part = await ItemAsync(_admin, "示範品", "A-100");

        var shipment = await Shipment(await DoneWorkOrder(part), 3);

        Num(await Get(shipment), (await FieldsByLabel(_admin, "mes-shipment"))["品項"]).Should().BeNull();
    }

    [Fact]
    public async Task P0_17_MesShipment_DeductsStockWithItsOwnItem()
    {
        await Open(_admin, "production");
        await OpenInventory();
        var a = await ItemAsync(_admin, "示範品", "A-100");
        var b = await ItemAsync(_admin, "另一個示範品", "B-200");
        var w1 = await _inv!.WarehouseAsync("W1", "成品倉");
        await _inv.OpeningAsync(w1, a, 10);
        await _inv.OpeningAsync(w1, b, 10);
        var wo = await DoneWorkOrder(a, 20);

        // 工令是 A-100、出貨選 B-200：扣出貨單自己選的品項
        var shipment = await Shipment(wo, 3, b, w1);
        await Move(shipment, "mes-shipment", "已出貨");
        (await _inv.BalanceAsync(b, w1)).Should().Be(7);
        (await _inv.BalanceAsync(a, w1)).Should().Be(10);
        var m = await _inv.F("move");
        var move = (await _inv.MovesAsync()).Last();
        (InventoryRig.Ref(move, m["品項"]), InventoryRig.Ref(move, m["倉庫"]), InventoryRig.Num(move, m["數量（入正出負）"]))
            .Should().Be((b, w1, -3m));

        await Move(shipment, "mes-shipment", "已取消");
        (await _inv.BalanceAsync(b, w1)).Should().Be(10);

        // 不選品項出貨：擋下
        var bare = await Shipment(wo, 2, warehouse: w1);
        var blocked = await TryMove(bare, "mes-shipment", "已出貨");
        blocked.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _inv.BalanceAsync(a, w1)).Should().Be(10);

        // 夥伴異動的品項必填先擋下；整合自己的檢查是第二道。放寬異動的必填後，要由檢查擋
        var moveField = long.Parse(m["品項"]["f_".Length..]);
        var module = await JsonOf(await _admin.GetAsync($"{Base}/modules/inv-move"));
        var block = module.GetProperty("blocks")[0];
        var field = System.Text.Json.Nodes.JsonNode.Parse(block.GetProperty("fields").EnumerateArray()
            .Single(x => x.GetProperty("id").GetInt64() == moveField).GetRawText())!.AsObject();
        field["config"]!["required"] = false;
        var relaxed = await _admin.PutAsJsonAsync($"{Base}/fields/{moveField}", new
        {
            type = "reference", label = field["label"], config = field["config"], blockId = block.GetProperty("id").GetInt64()
        });
        relaxed.StatusCode.Should().Be(HttpStatusCode.OK, await relaxed.Content.ReadAsStringAsync());
        var checkedRes = await TryMove(bare, "mes-shipment", "已出貨");
        checkedRes.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await checkedRes.Content.ReadAsStringAsync()).Should().NotContain("必填");
        System.Text.RegularExpressions.Regex.Unescape(await checkedRes.Content.ReadAsStringAsync())
            .Should().Contain("整合啟用中，已出貨的出貨單必須指定庫存品項");

        var shipmentFields = await FieldsByLabel(_admin, "mes-shipment");
        shipmentFields.Keys.Should().Contain("出庫倉").And.NotContain("庫存品項");
    }

    [Fact]
    public async Task P0_18_MesAlone_ShipmentSaves()
    {
        await Open(_admin, "production");
        var part = await ItemAsync(_admin, "示範品", "A-100");

        var shipment = await Shipment(await DoneWorkOrder(part), 3);
        await Move(shipment, "mes-shipment", "已出貨");

        (await _admin.GetAsync($"{Base}/modules/inv-move")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}
