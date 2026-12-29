using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.InventoryRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// pb3 採購積木包 purchase 與庫存 inventory 2.0.0（設計 2026-11-29-pb3-purchase-inventory-design.md D-01～D-05、D-12～D-14）：
/// 內建目錄名稱、選單分區、只開採購（鐵則 4）、採購轉進貨改成庫存對採購的整合轉換、採購關閉後追溯保留、數量 3 位小數。
/// </summary>
public class PurchasePackageTests : IDisposable
{
    private const string Conversion = "inv-po-to-receipt";
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public PurchasePackageTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private string StatusOf(string appKey, string code)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var appId = db.Set<App>().AsNoTracking().Single(a => a.Key == appKey).Id;
        return db.Set<AppIntegration>().AsNoTracking().Single(x => x.AppId == appId && x.Code == code).Status;
    }

    private static string? Zh(JsonElement i18n) => i18n.GetProperty("zh-TW").GetString();

    [Fact]
    public async Task Catalog_PurchaseAndInventoryNames()
    {
        // PB3-01、PB3-03 的採購與庫存部分
        var packages = (await JsonOf(await _admin.GetAsync($"{Apps}/packages"))).EnumerateArray().ToList();
        JsonElement Name(string id) => packages.Single(p => p.GetProperty("id").GetString() == id).GetProperty("name");

        var purchase = Name("purchase");
        purchase.GetProperty("zh-TW").GetString().Should().Be("採購");
        purchase.GetProperty("en-US").GetString().Should().Be("Purchasing");
        purchase.GetProperty("th").GetString().Should().Be("การจัดซื้อ");
        purchase.GetProperty("vi").GetString().Should().Be("Mua hàng");
        var inventory = Name("inventory");
        inventory.GetProperty("zh-TW").GetString().Should().Be("庫存");
        inventory.GetProperty("en-US").GetString().Should().Be("Inventory");
        inventory.GetProperty("th").GetString().Should().Be("คลังสินค้า");
        inventory.GetProperty("vi").GetString().Should().Be("Kho hàng");
        packages.Select(p => p.GetRawText()).Should().NotContain(t => t.Contains("進銷存"));
    }

    [Fact]
    public async Task Sections_PurchaseOnlyPo_InventoryHasTheRest()
    {
        // PB3-02 後端
        var rig = await OpenAsync(_admin, assignMembers: false);
        var menu = (await JsonOf(await _admin.GetAsync($"{Base}/menu"))).EnumerateArray()
            .ToDictionary(i => i.GetProperty("key").GetString()!, i => Zh(i.GetProperty("section")));

        rig.Key("po").Should().Be("pur-po");
        rig.Key("po-line").Should().Be("pur-po-line");
        menu["pur-po"].Should().Be("採購");
        foreach (var code in new[] { "warehouse", "receipt", "shipment", "adjust", "move" })
            menu[rig.Key(code)].Should().Be("庫存", code);
        menu.Where(m => m.Value == "採購").Select(m => m.Key).Should().BeEquivalentTo(["pur-po", "pur-pr", "pur-reorder-run"]);   // s4p1 加請購單、s4p4 加補貨檢查
    }

    [Fact]
    public async Task PurchaseOnly_PoWorks_NoWarehouse_NoConversions()
    {
        // PB3-06
        var rig = await OpenAsync(_admin, inventory: false);
        // 欄位代號只在套件檔裡（模組 schema 只有 f_<Id> 鍵），所以從匯出讀採購單的欄位代號
        var export = await _admin.GetAsync($"{Apps}/purchase/export");
        export.StatusCode.Should().Be(HttpStatusCode.OK, await export.Content.ReadAsStringAsync());
        var fieldCodes = JsonNode.Parse(await export.Content.ReadAsStringAsync())!["modules"]!.AsArray()
            .Single(m => (string?)m!["code"] == "po")!["blocks"]!.AsArray()
            .SelectMany(b => b!["fields"]!.AsArray()).Select(f => (string?)f!["code"]).ToList();
        fieldCodes.Should().Contain("supplier").And.NotContain("warehouse");
        (await rig.F("po")).Keys.Should().Contain("供應商").And.NotContain("預定入庫倉");

        var supplier = await rig.SupplierAsync("甲供應商");
        var a100 = await ApiTestKit.ItemAsync(_admin, "六角螺絲", no: "A-100", price: 100, cost: 80, unit: "盒");
        var draft = await rig.PoDraftAsync(supplier, a100, 5, _app.AsUser(Buyer));
        var submit = await rig.SubmitPoAsync(_app.AsUser(Buyer), draft);
        submit.StatusCode.Should().Be(HttpStatusCode.OK, "金額低於簽核門檻，直接確認：" + await submit.Content.ReadAsStringAsync());
        var po = await rig.GetAsync(Id(draft));
        Str(po, (await rig.F("po"))["狀態"]).Should().Be(await rig.Opt("po", "狀態", "已確認"));

        (await JsonOf(await _admin.GetAsync($"{Base}/records/{Id(po)}/conversions"))).GetArrayLength().Should().Be(0);
    }

    private async Task<(InventoryRig Rig, JsonElement Po, List<JsonElement> Rows, long Supplier, long Goods)> ConfirmedPoAsync()
    {
        var rig = await OpenAsync(_admin);
        var supplier = await rig.SupplierAsync("甲供應商");
        var goods = await ApiTestKit.ItemAsync(_admin, "六角螺絲", no: "A-100", price: 100, cost: 80, unit: "盒");
        var service = await ApiTestKit.ItemAsync(_admin, "安裝服務", no: "SV-001", price: 500, cost: 300, unit: "式", type: "服務");
        var h = await rig.F("po");
        var l = await rig.F("po-line");
        var draft = await PostOk(_admin, $"{Base}/modules/{rig.Key("po")}/records", new
        {
            values = new Dictionary<string, object> { [h["供應商"]] = supplier },
            details = new Dictionary<string, object[]>
            {
                [rig.Key("po-line")] =
                [
                    new { values = new Dictionary<string, object> { [l["品項"]] = goods, [l["數量"]] = 10 } },
                    new { values = new Dictionary<string, object> { [l["品項"]] = service, [l["數量"]] = 1 } }
                ]
            }
        });
        var po = await rig.ConfirmPoAsync(_app.AsUser(Buyer), await rig.GetAsync(Id(draft)), _app.AsUser(Manager), Manager);
        var rows = po.GetProperty("details").GetProperty(rig.Key("po-line")).EnumerateArray().OrderBy(Id).ToList();
        return (rig, po, rows, supplier, goods);
    }

    private async Task<int> ReceiptCountAsync(InventoryRig rig) =>
        (await JsonOf(await _admin.GetAsync($"{Base}/modules/{rig.Key("receipt")}/records/paged?currentPage=1&pagesSize=200")))
            .GetProperty("items").GetArrayLength();

    [Fact]
    public async Task PoToReceipt_GoodsOnly_WarehouseRequired()
    {
        // PB3-04 後端；內建套件開啟即自動啟用整合（TD-02 的覆蓋承接，不用 Enable）
        var (rig, po, rows, supplier, _) = await ConfirmedPoAsync();
        StatusOf("inventory", "fromPurchase").Should().Be(IntegrationStatus.Active);
        var keeper = _app.AsUser(Keeper);
        var url = $"{Base}/records/{Id(po)}/conversions";

        var listed = (await JsonOf(await keeper.GetAsync(url))).EnumerateArray().Single(c => c.GetProperty("key").GetString() == Conversion);
        var line = listed.GetProperty("lines").EnumerateArray().Should().ContainSingle().Subject;
        line.GetProperty("lineId").GetInt64().Should().Be(Id(rows[0]));
        line.GetProperty("remaining").GetDecimal().Should().Be(10m);

        var r = await rig.F("receipt");
        var before = await ReceiptCountAsync(rig);
        var blocked = await keeper.PostAsJsonAsync($"{url}/{Conversion}/convert",
            new { lines = new[] { new { sourceLineId = Id(rows[0]), quantity = 10 } } });
        var body = await blocked.Content.ReadAsStringAsync();
        blocked.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        (await JsonOf(blocked)).GetProperty("errors").GetProperty(r["入庫倉"]).EnumerateArray().Select(e => e.GetString())
            .Should().Contain("此欄位必填");
        (await ReceiptCountAsync(rig)).Should().Be(before);

        var main = await rig.WarehouseAsync("WH-A", "主倉");
        var receipt = await PostOk(keeper, $"{url}/{Conversion}/convert", new
        {
            values = new Dictionary<string, object> { [r["入庫倉"]] = main },
            lines = new[] { new { sourceLineId = Id(rows[0]), quantity = 10 } }
        });
        var full = await rig.GetAsync(Id(receipt));
        Str(full, r["狀態"]).Should().Be(await rig.Opt("receipt", "狀態", "草稿"));
        Ref(full, r["供應商"]).Should().Be(supplier);
        Ref(full, r["入庫倉"]).Should().Be(main);
        Ref(full, r["來源採購單"]).Should().Be(Id(po));
        var receiptLine = full.GetProperty("details").GetProperty(rig.Key("receipt-line")).EnumerateArray().Should().ContainSingle().Subject;
        Ref(receiptLine, (await rig.F("receipt-line"))["來源明細"]).Should().Be(Id(rows[0]));
        Num(receiptLine, (await rig.F("receipt-line"))["數量"]).Should().Be(10m);
    }

    [Fact]
    public async Task CancelPo_WithLiveReceipt_ConflictListsReceipt_ThenAllowed()   // s2e T-S12
    {
        var (rig, po, rows, _, _) = await ConfirmedPoAsync();
        var url = $"{Base}/records/{Id(po)}/conversions";
        async Task<decimal> RemainingAsync() => (await JsonOf(await _admin.GetAsync(url))).EnumerateArray()
            .Single(c => c.GetProperty("key").GetString() == Conversion).GetProperty("lines").EnumerateArray()
            .Single(l => l.GetProperty("lineId").GetInt64() == Id(rows[0])).GetProperty("remaining").GetDecimal();
        var r = await rig.F("receipt");
        var receipt = await PostOk(_admin, $"{url}/{Conversion}/convert", new
        {
            values = new Dictionary<string, object> { [r["入庫倉"]] = await rig.WarehouseAsync("WH-A", "主倉") },
            lines = new[] { new { sourceLineId = Id(rows[0]), quantity = 4 } }
        });
        (await RemainingAsync()).Should().Be(6m);

        var note = new Dictionary<string, object> { [(await rig.F("po"))["備註"]] = "供應商停產" };   // 取消要填備註
        var blocked = await rig.TransitionAsync(_admin, await rig.GetAsync(Id(po)), "po", "已取消", note);
        var body = await blocked.Content.ReadAsStringAsync();
        blocked.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        body.Should().Contain("還有下游單據，請先取消").And.Contain(receipt.GetProperty("title").GetString()!);

        await rig.TransitionOk(_admin, await rig.GetAsync(Id(receipt)), "receipt", "已取消");
        (await RemainingAsync()).Should().Be(10m);
        var cancelled = await rig.TransitionAsync(_admin, await rig.GetAsync(Id(po)), "po", "已取消", note);
        cancelled.StatusCode.Should().Be(HttpStatusCode.OK, await cancelled.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task PoToReceipt_SupplierNoLongerASupplier_RejectedAndSaysWhy()
    {
        // #178 RGB-04：供應商是必填，守衛不符時留白後整個轉換擋下，同一個欄位先說明為什麼是空的
        var (rig, po, rows, supplier, _) = await ConfirmedPoAsync();
        var r = await rig.F("receipt");
        var url = $"{Base}/records/{Id(po)}/conversions";
        var keeper = _app.AsUser(Keeper);
        var main = await rig.WarehouseAsync("WH-A", "主倉");
        object Body() => new
        {
            values = new Dictionary<string, object> { [r["入庫倉"]] = main },
            lines = new[] { new { sourceLineId = Id(rows[0]), quantity = 10 } }
        };
        await SetPartnerRoleAsync(supplier, "客戶");
        var before = await ReceiptCountAsync(rig);

        var blocked = await keeper.PostAsJsonAsync($"{url}/{Conversion}/convert", Body());

        blocked.StatusCode.Should().Be(HttpStatusCode.BadRequest, await blocked.Content.ReadAsStringAsync());
        var errors = (await JsonOf(blocked)).GetProperty("errors").EnumerateObject().Should().ContainSingle().Subject;
        errors.Name.Should().Be(r["供應商"]);
        errors.Value.EnumerateArray().Select(e => e.GetString()).Should().Equal("供應商甲供應商目前的狀態不能選，沒有帶到進貨單", "此欄位必填");
        (await ReceiptCountAsync(rig)).Should().Be(before);
        (await JsonOf(await keeper.GetAsync(url))).EnumerateArray().Single(c => c.GetProperty("key").GetString() == Conversion)
            .GetProperty("lines")[0].GetProperty("remaining").GetDecimal().Should().Be(10m);

        await SetPartnerRoleAsync(supplier, "供應商");
        var converted = await PostOk(keeper, $"{url}/{Conversion}/convert", Body());

        converted.GetProperty("notices").GetArrayLength().Should().Be(0);
        Ref(await rig.GetAsync(Id(converted)), r["供應商"]).Should().Be(supplier);
    }

    private async Task SetPartnerRoleAsync(long partner, string role)
    {
        var field = (await JsonOf(await _admin.GetAsync($"{Base}/modules/{BuiltInMasterTests.Partner}"))).GetProperty("blocks").EnumerateArray()
            .SelectMany(b => b.GetProperty("fields").EnumerateArray()).Single(f => Zh(f.GetProperty("label")) == "角色");
        var option = field.GetProperty("options").EnumerateArray().Single(o => Zh(o.GetProperty("label")) == role).GetProperty("value").GetString()!;
        var current = await JsonOf(await _admin.GetAsync($"{Base}/records/{partner}"));
        var res = await _admin.PutAsJsonAsync($"{Base}/records/{partner}", new
        {
            values = new Dictionary<string, object> { [field.GetProperty("key").GetString()!] = option },
            rowVersion = current.GetProperty("rowVersion").GetString()
        });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task PoPrint_HasNoWarehouse()
    {
        // PB3-05 後端
        await OpenAsync(_admin, inventory: false, assignMembers: false);

        var res = await _admin.GetAsync($"{Apps}/purchase/export");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var sheet = JsonNode.Parse(await res.Content.ReadAsStringAsync())!["printTemplates"]!.AsArray()
            .Single(t => (string?)t!["code"] == "inv-po-sheet")!;
        var text = sheet["body"]!.GetValue<string>();
        text.Should().NotContain("warehouse").And.NotContain("入庫倉").And.Contain("{{expectedDate}}");
    }

    [Fact]
    public async Task PurchaseClosed_ConversionGone_TraceKept()
    {
        // PB3-08
        var (rig, po, rows, _, _) = await ConfirmedPoAsync();
        var r = await rig.F("receipt");
        var rl = await rig.F("receipt-line");
        var url = $"{Base}/records/{Id(po)}/conversions/{Conversion}/convert";
        var receipt = await PostOk(_admin, url, new
        {
            values = new Dictionary<string, object> { [r["入庫倉"]] = await rig.WarehouseAsync("WH-A", "主倉") },
            lines = new[] { new { sourceLineId = Id(rows[0]), quantity = 4 } }
        });

        (await _admin.PostAsJsonAsync($"{Apps}/purchase/close", new { cascade = false })).StatusCode.Should().Be(HttpStatusCode.OK);

        StatusOf("inventory", "fromPurchase").Should().Be(IntegrationStatus.Suspended);
        var full = await rig.GetAsync(Id(receipt));
        Ref(full, r["來源採購單"]).Should().Be(Id(po));
        Ref(full.GetProperty("details").GetProperty(rig.Key("receipt-line"))[0], rl["來源明細"]).Should().Be(Id(rows[0]));
        var receipts = await ReceiptCountAsync(rig);
        (await _admin.PostAsJsonAsync(url, new
        {
            values = new Dictionary<string, object> { [r["入庫倉"]] = Ref(full, r["入庫倉"])! },
            lines = new[] { new { sourceLineId = Id(rows[0]), quantity = 1 } }
        })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ReceiptCountAsync(rig)).Should().Be(receipts, "轉換不存在，沒有建出進貨單");
    }

    [Fact]
    public async Task PoLine_Qty_ThreeDecimals()
    {
        // PB3-27 後端
        var rig = await OpenAsync(_admin, inventory: false);
        var supplier = await rig.SupplierAsync("甲供應商");
        var a100 = await ApiTestKit.ItemAsync(_admin, "六角螺絲", no: "A-100", price: 100, cost: 80, unit: "kg");
        var l = await rig.F("po-line");

        var saved = await rig.PoDraftAsync(supplier, a100, 2.125m);
        Num(saved.GetProperty("details").GetProperty(rig.Key("po-line"))[0], l["數量"]).Should().Be(2.125m);

        var h = await rig.F("po");
        var blocked = await _admin.PostAsJsonAsync($"{Base}/modules/{rig.Key("po")}/records", new
        {
            values = new Dictionary<string, object> { [h["供應商"]] = supplier },
            details = new Dictionary<string, object[]>
            {
                [rig.Key("po-line")] = [new { values = new Dictionary<string, object> { [l["品項"]] = a100, [l["數量"]] = 2.1255m } }]
            }
        });
        var body = System.Text.RegularExpressions.Regex.Unescape(await blocked.Content.ReadAsStringAsync());
        blocked.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("小數最多 3 位");
    }

    [Fact]
    public async Task NegativeStock_SeesThirdDecimal()
    {
        // PB3-28
        var rig = await OpenAsync(_admin, purchase: false);
        var main = await rig.WarehouseAsync("WH-A", "主倉");
        var a100 = await rig.ItemAsync("六角螺絲", unit: "kg");
        var customer = await rig.CustomerAsync("晨曦機械");
        await rig.TransitionOk(_admin, await rig.AdjustDraftAsync(main, a100, 1.5m), "adjust", "已過帳");
        var s = await rig.F("shipment");
        var sl = await rig.F("shipment-line");

        var draft = await rig.ShipmentDraftAsync(customer, main, a100, 1.501m);
        var blocked = await rig.TransitionAsync(_admin, draft, "shipment", "已出貨");
        var body = System.Text.RegularExpressions.Regex.Unescape(await blocked.Content.ReadAsStringAsync());
        blocked.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("庫存不足，不能出庫");
        var still = await rig.GetAsync(Id(draft));
        Str(still, s["狀態"]).Should().Be(await rig.Opt("shipment", "狀態", "草稿"));

        var line = still.GetProperty("details").GetProperty(rig.Key("shipment-line"))[0];
        var put = await _admin.PutAsJsonAsync($"{Base}/records/{Id(still)}", new
        {
            values = new Dictionary<string, object>(),
            details = new Dictionary<string, object[]>
            {
                [rig.Key("shipment-line")] =
                [
                    new { id = Id(line), values = new Dictionary<string, object> { [sl["數量"]] = 1.5m }, rowVersion = line.GetProperty("rowVersion").GetString() }
                ]
            },
            rowVersion = still.GetProperty("rowVersion").GetString()
        });
        put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
        await rig.TransitionOk(_admin, await rig.GetAsync(Id(draft)), "shipment", "已出貨");
        (await rig.BalanceAsync(a100, main)).Should().Be(0m);
    }

    [Fact]
    public async Task InventoryHasNoContactDependency()
    {
        var packages = (await JsonOf(await _admin.GetAsync($"{Apps}/packages"))).EnumerateArray().ToList();
        var inventory = packages.Single(p => p.GetProperty("id").GetString() == "inventory");

        inventory.GetProperty("requires").GetProperty("masters").EnumerateArray().Select(m => m.GetProperty("id").GetString())
            .Should().NotContain("contact").And.Contain(["partner", "item"]);
        packages.Single(p => p.GetProperty("id").GetString() == "purchase").GetProperty("requires").GetProperty("masters")
            .EnumerateArray().Select(m => m.GetProperty("id").GetString()).Should().BeEquivalentTo(["partner", "contact", "item", "tax", "currency"]);
    }
}
