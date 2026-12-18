using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.AccountingRig;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s3c4 會計銷項（設計 2026-12-05-s3c-accounting-design.md §7、§8、§17 s3c4；驗收 T-IN1～T-IN11、T-AL1～T-AL4、T-VA1 銷項、T-GL6 發票半段）：
/// 用真正的 apps/accounting.app.json、sales.app.json、inventory.app.json。今天固定為 2026-12-16。
/// 業務操作一律用管理者（群組權限另由 AccountingPackageTests 證明），會計動作用會計人員 buyer01、作廢用會計主管 ops01。
/// </summary>
public abstract partial class AccountingSalesInvoiceTests : IDisposable
{
    private const string Today = "2026-12-16";
    private const string OrderToShipment = "inv-order-to-shipment", ShipToReturn = "inv-shipment-to-sreturn";
    private const string ShipmentToInvoice = "acc-shipment-to-sinv", OrderToInvoice = "acc-order-to-sinv", ServiceToInvoice = "acc-order-service-to-sinv", ReturnToAllowance = "acc-sreturn-to-sallow";
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;
    private int _invoiceNo;

    public AccountingSalesInvoiceTests()
    {
        _app.Clock.Fixed = new DateTime(2026, 12, 16, 10, 0, 0);
        _admin = _app.AsUser();
    }

    public void Dispose() => _app.Dispose();

    private HttpClient As(string user) => _app.AsUser(user);

    private static async Task<string> BodyOf(HttpResponseMessage res) => await res.Content.ReadAsStringAsync();

    private sealed record World(AccountingRig Acc, R? Sales, InventoryRig? Inv, long Main, long Goods, long Customer);

    /// <summary>依序開銷售、庫存（不開採購）、會計；品項 A-100（單價 100）、主倉期初 50、客戶晨曦機械。</summary>
    private async Task<World> OpenAsync(bool sales = true, bool inventory = true)
    {
        R? s = null;
        if (sales) { s = new R(_app); await s.OpenAsync("sales"); }
        InventoryRig? inv = null;
        if (inventory) inv = await InventoryRig.OpenAsync(_admin, purchase: false);
        var acc = await AccountingRig.OpenAsync(_admin);
        var goods = await ItemAsync(_admin, "六角螺絲", no: "A-100", price: 100, cost: 80, unit: "盒", supply: "外購");
        long main = 0;
        if (inv is not null)
        {
            main = await inv.WarehouseAsync("WH-A", "主倉");
            await inv.OpeningAsync(main, goods, 50);
        }
        return new World(acc, s, inv, main, goods, await PartnerAsync(_admin, "晨曦機械"));
    }

    /// <summary>會計各整合的狀態（代號=狀態，有原因時附上）。</summary>
    private string IntegrationReport()
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicModules.Domain.Data.DynamicDbContext>();
        var appId = db.Set<DynamicModules.Domain.Entities.Dynamic.App>().Single(a => a.Key == "accounting").Id;
        return string.Join(";", db.Set<DynamicModules.Domain.Entities.Dynamic.AppIntegration>().Where(x => x.AppId == appId).OrderBy(x => x.Code).ToList()
            .Select(x => x.Reason is null ? $"{x.Code}={x.Status}" : $"{x.Code}={x.Status}（{x.Reason}）"));
    }

    private string NextInvoiceNo() => $"AB{++_invoiceNo:00000000}";

    // ---- 銷售與庫存 ----

    /// <summary>已確認的訂單，每列（品項、數量、單價）；回傳訂單與各列 Id（依建立順序）。</summary>
    private async Task<(long Order, List<long> Lines)> OrderAsync(World w, params (long Item, decimal Qty, decimal Price)[] lines)
    {
        var o = await w.Sales!.KeysAsync(R.Order);
        var ol = await w.Sales.KeysAsync(R.OrderLine);
        var created = await R.OkAsync(await _admin.PostAsJsonAsync($"{Base}/modules/{R.Order}/records", new
        {
            values = new Dictionary<string, object> { [o["客戶"]] = w.Customer },
            details = new Dictionary<string, object[]>
            {
                [R.OrderLine] = lines.Select(l => (object)new { values = new Dictionary<string, object> { [ol["品項"]] = l.Item, [ol["數量"]] = l.Qty, [ol["單價"]] = l.Price } }).ToArray()
            }
        }));
        await w.Sales.MoveAsync(R.Id(created), R.Order, "狀態", "已確認");
        var order = await w.Sales.GetAsync(R.Id(created));
        return (R.Id(created), order.GetProperty("details").GetProperty(R.OrderLine).EnumerateArray().Select(Id).OrderBy(x => x).ToList());
    }

    private async Task<decimal> OrderLineAsync(World w, long order, long line, string label)
    {
        var key = (await w.Sales!.KeysAsync(R.OrderLine))[label];
        return Num((await w.Sales.GetAsync(order)).GetProperty("details").GetProperty(R.OrderLine).EnumerateArray().Single(r => Id(r) == line), key) ?? 0m;   // 履約欄位還沒有來源時是空值
    }

    /// <summary>訂單轉出貨 <paramref name="qty"/> 並出貨；回傳出貨單 Id 與它的第 1 列。</summary>
    private async Task<(long Shipment, long Line)> ShipAsync(World w, long order, long line, decimal qty)
    {
        var inv = w.Inv!;
        var created = await R.OkAsync(await _admin.PostAsJsonAsync(R.ConvertUrl(order, OrderToShipment), new
        {
            values = new Dictionary<string, object> { [(await inv.F("shipment"))["出庫倉"]] = w.Main },
            lines = new[] { new { sourceLineId = line, quantity = qty } }
        }));
        var shipped = await inv.TransitionOk(_admin, await inv.GetAsync(Id(created)), "shipment", "已出貨");
        return (Id(shipped), Id((await inv.GetAsync(Id(shipped))).GetProperty("details").GetProperty(inv.Key("shipment-line"))[0]));
    }

    private async Task<decimal> ShipmentLineAsync(World w, long shipment, string label)
    {
        var key = (await w.Inv!.F("shipment-line"))[label];
        return Num((await w.Inv.GetAsync(shipment)).GetProperty("details").GetProperty(w.Inv.Key("shipment-line"))[0], key) ?? 0m;
    }

    // ---- 發票與折讓 ----

    private static async Task<HttpResponseMessage> ConvertAsync(HttpClient c, long source, string conversion, params (long Line, decimal Qty)[] lines) =>
        await c.PostAsJsonAsync(R.ConvertUrl(source, conversion), new { lines = lines.Select(l => new { sourceLineId = l.Line, quantity = l.Qty }).ToArray() });

    /// <summary>手開發票草稿：客戶與明細（品名、數量、單價）；<paramref name="header"/> 補表頭欄位（標籤 → 值），<paramref name="line"/> 補每列欄位。</summary>
    private async Task<HttpResponseMessage> PostInvoiceAsync(World w, Dictionary<string, object>? header, params Dictionary<string, object>[] lines)
    {
        var h = await w.Acc.F("sinv");
        var l = await w.Acc.F("sinv-line");
        var values = new Dictionary<string, object> { [h["客戶"]] = w.Customer };
        foreach (var (k, v) in header ?? []) values[h[k]] = v;
        return await _admin.PostAsJsonAsync($"{Base}/modules/{w.Acc.Key("sinv")}/records", new
        {
            values,
            details = new Dictionary<string, object[]>
            {
                [w.Acc.Key("sinv-line")] = lines.Select(x => (object)new { values = x.ToDictionary(kv => l[kv.Key], kv => kv.Value) }).ToArray()
            }
        });
    }

    private async Task<long> InvoiceDraftAsync(World w, Dictionary<string, object>? header, params Dictionary<string, object>[] lines)
    {
        var res = await PostInvoiceAsync(w, header, lines);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await BodyOf(res));
        return Id(await JsonOf(res));
    }

    private static Dictionary<string, object> Line(string name, decimal qty, decimal price) => new() { ["品名"] = name, ["數量"] = qty, ["單價"] = price };

    /// <summary>開立（同時填發票號碼，null 表示不填）；回傳原始回應。</summary>
    private async Task<HttpResponseMessage> IssueAsync(World w, long id, string? invoiceNo, HttpClient? c = null, string code = "sinv")
    {
        var f = await w.Acc.F(code);
        var current = await w.Acc.GetAsync(id);
        var values = new Dictionary<string, object> { [f["狀態"]] = await w.Acc.Opt(code, "狀態", "已開立") };
        if (invoiceNo is not null) values[f["發票號碼"]] = invoiceNo;
        return await (c ?? As(Clerk)).PutAsJsonAsync($"{Base}/records/{id}", new { values, rowVersion = current.GetProperty("rowVersion").GetString() });
    }

    private async Task<JsonElement> IssueOk(World w, long id, string? invoiceNo = "", string code = "sinv")
    {
        var res = await IssueAsync(w, id, invoiceNo == "" ? (code == "sinv" ? NextInvoiceNo() : null) : invoiceNo, code: code);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await BodyOf(res));
        return await w.Acc.GetAsync(id);
    }

    private async Task<HttpResponseMessage> VoidAsync(World w, long id, string code = "sinv")
    {
        var f = await w.Acc.F(code);
        var current = await w.Acc.GetAsync(id);
        return await As(Manager).PutAsJsonAsync($"{Base}/records/{id}", new
        {
            values = new Dictionary<string, object> { [f["狀態"]] = await w.Acc.Opt(code, "狀態", "已作廢"), [f["作廢原因"]] = "開錯客戶" },
            rowVersion = current.GetProperty("rowVersion").GetString()
        });
    }

    private async Task<decimal?> HeaderAsync(World w, long id, string label, string code = "sinv") => Num(await w.Acc.GetAsync(id), (await w.Acc.F(code))[label]);

    private List<JsonElement> Lines(World w, JsonElement record, string lineCode = "sinv-line") =>
        record.GetProperty("details").GetProperty(w.Acc.Key(lineCode)).EnumerateArray().OrderBy(Id).ToList();

    /// <summary>來源單號是這張單的傳票（不含沖銷傳票）。</summary>
    private async Task<List<JsonElement>> VouchersOfAsync(World w, long id, string code = "sinv")
    {
        var no = Str(await w.Acc.GetAsync(id), (await w.Acc.F(code))[code == "sinv" ? "內部單號" : "折讓單號"]);
        var v = await w.Acc.F("voucher");
        var list = new List<JsonElement>();
        foreach (var x in (await w.Acc.ListAsync("voucher")).Where(x => Str(x, v["來源單號"]) == no)) list.Add(await w.Acc.GetAsync(Id(x)));
        return list;
    }

    /// <summary>傳票分錄（科目 Id、借、貸）。</summary>
    private async Task<List<(long Account, decimal Debit, decimal Credit, JsonElement Row)>> EntriesAsync(World w, JsonElement voucher)
    {
        var l = await w.Acc.F("voucher-line");
        return w.Acc.VoucherLines(voucher).Select(r => ((long)Num(r, l["科目"])!.Value, Num(r, l["借方"]) ?? 0, Num(r, l["貸方"]) ?? 0, r)).ToList();
    }

    private async Task<long> TaxAsync(string name)
    {
        var f = await FieldsByLabel(_admin, "master-tax");
        var page = await JsonOf(await _admin.GetAsync($"{Base}/modules/master-tax/records/paged?currentPage=1&pagesSize=100"));
        return page.GetProperty("items").EnumerateArray().Single(r => r.GetProperty("values").GetProperty(f["名稱"]).GetString() == name).GetProperty("id").GetInt64();
    }

    private async Task<long> FormatAsync(World w, string code)
    {
        var f = await w.Acc.F("invoice-format");
        return Id((await w.Acc.ListAsync("invoice-format")).Single(r => Str(r, f["格式代號"]) == code));
    }

    private async Task SetItemPolicyAsync(long item, string policy)
    {
        var f = await FieldsByLabel(_admin, ItemModule);
        var module = await JsonOf(await _admin.GetAsync($"{Base}/modules/{ItemModule}"));
        var option = module.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(x => x.GetProperty("label").GetProperty("zh-TW").GetString() == "銷售開票依據").GetProperty("options").EnumerateArray()
            .Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == policy).GetProperty("value").GetString()!;
        var current = await JsonOf(await _admin.GetAsync($"{Base}/records/{item}"));
        var put = await _admin.PutAsJsonAsync($"{Base}/records/{item}", new
        {
            values = new Dictionary<string, object> { [f["銷售開票依據"]] = option }, rowVersion = current.GetProperty("rowVersion").GetString()
        });
        put.StatusCode.Should().Be(HttpStatusCode.OK, await BodyOf(put));
    }

    /// <summary>xUnit 同一類別內的測試依序跑；拆成巢狀類別才能和其他類別平行、分到不同 CI 分片（s3c6 CI 第 4 份逾時）。</summary>
    public sealed class Invoices : AccountingSalesInvoiceTests
    {
        // ---- 發票格式（§7.1） ----
        [Fact]
        public async Task InvoiceFormats_AreFactoryData_ElectronicIsTheSalesDefault()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var f = await w.Acc.F("invoice-format");
            var formats = await w.Acc.ListAsync("invoice-format");
            formats.Select(r => Str(r, f["格式代號"])).Should().BeEquivalentTo(["31", "32", "35", "99", "21", "22", "25", "28"]);
            var draft = await InvoiceDraftAsync(w, null, Line("顧問費", 1, 1000));
            Num(await w.Acc.GetAsync(draft), (await w.Acc.F("sinv"))["發票格式"]).Should().Be(await FormatAsync(w, "35"), "銷項預設是電子發票");

            var purchaseFormat = await PostInvoiceAsync(w, new() { ["發票格式"] = await FormatAsync(w, "21") }, Line("顧問費", 1, 1000));
            purchaseFormat.StatusCode.Should().Be(HttpStatusCode.BadRequest, "銷項發票只能選銷項格式");
        }

        // ---- T-IN1～T-IN5：三條開票路徑與計數 ----
        [Fact]
        public async Task T_IN1_ByDeliveredQty_ShipmentToInvoice_CountsBothLines_AndCapsAtShipped()
        {
            var w = await OpenAsync();
            IntegrationReport().Should().Be("fromInventory=Active;fromPurchase=Waiting（waiting: 等待 purchase）;fromReceipt=Active;fromReceiptPurchase=Waiting（waiting: 等待 purchase）;fromSales=Active;fromSalesInventory=Active",
                "三方整合要能解析會計對庫存整合加的出貨明細追溯；沒開採購時進項的採購整合等待");
            var (order, lines) = await OrderAsync(w, (w.Goods, 10, 100));
            var (shipment, shipLine) = await ShipAsync(w, order, lines[0], 6);

            var draft = await R.OkAsync(await ConvertAsync(_admin, shipment, ShipmentToInvoice, (shipLine, 6)));
            var sinvLine = Lines(w, await w.Acc.GetAsync(Id(draft)))[0];
            var l = await w.Acc.F("sinv-line");
            Num(sinvLine, l["出貨明細"]).Should().Be(shipLine);
            Num(sinvLine, l["出貨的訂單明細"]).Should().Be(lines[0], "訂單明細由出貨明細推得（格式 34：derivedFrom 讀夥伴模組欄位）");
            (await ShipmentLineAsync(w, shipment, "已開票量")).Should().Be(0, "草稿不計");

            await IssueOk(w, Id(draft));
            (await ShipmentLineAsync(w, shipment, "已開票量")).Should().Be(6);
            (await OrderLineAsync(w, order, lines[0], "已開票量")).Should().Be(6, "依出貨開票同時扣推得的訂單明細（資料模型 §3.3 規則 3）");

            var again = await ConvertAsync(_admin, shipment, ShipmentToInvoice, (shipLine, 1));
            again.StatusCode.Should().Be(HttpStatusCode.BadRequest, "出貨明細已全數開票（轉換超過剩餘量，平台回 400）：" + await BodyOf(again));

            // 手開一張再挑同一列：挑選的數量帳（含草稿）已滿，存草稿就被擋下
            var over = await PostInvoiceAsync(w, null, new Dictionary<string, object> { ["出貨明細"] = shipLine, ["品名"] = "六角螺絲", ["數量"] = 1, ["單價"] = 100 });
            over.StatusCode.Should().Be(HttpStatusCode.Conflict, "超過出貨明細的數量：" + await BodyOf(over));
        }

        [Fact]
        public async Task T_IN2_ByOrderedQty_OrderToInvoice_BeforeShipping()
        {
            var w = await OpenAsync();
            await SetItemPolicyAsync(w.Goods, "依訂購量");
            var (order, lines) = await OrderAsync(w, (w.Goods, 10, 100));

            var draft = await R.OkAsync(await ConvertAsync(_admin, order, OrderToInvoice, (lines[0], 10)));
            Num(await w.Acc.GetAsync(Id(draft)), (await w.Acc.F("sinv"))["來源訂單"]).Should().Be(order);
            await IssueOk(w, Id(draft));
            (await OrderLineAsync(w, order, lines[0], "已開票量")).Should().Be(10);
            (await OrderLineAsync(w, order, lines[0], "已出貨量")).Should().Be(0, "實物依訂購量開票不算交付");

            var again = await ConvertAsync(_admin, order, OrderToInvoice, (lines[0], 1));
            again.IsSuccessStatusCode.Should().BeFalse("沒有可轉的列：" + await BodyOf(again));
        }

        [Fact]
        public async Task T_IN2_DeliveredPolicyLines_AreNotOfferedByTheOrderConversion()
        {
            var w = await OpenAsync();
            var (order, lines) = await OrderAsync(w, (w.Goods, 10, 100));
            var res = await ConvertAsync(_admin, order, OrderToInvoice, (lines[0], 10));
            res.IsSuccessStatusCode.Should().BeFalse("依出貨量的實物列不能從訂單直接開票：" + await BodyOf(res));
        }

        [Fact]
        public async Task T_IN3_MonthlyInvoice_PicksLinesOfTwoShipments()
        {
            var w = await OpenAsync();
            var (order, lines) = await OrderAsync(w, (w.Goods, 10, 100));
            var (first, firstLine) = await ShipAsync(w, order, lines[0], 3);
            var (second, secondLine) = await ShipAsync(w, order, lines[0], 4);

            var sinv = await InvoiceDraftAsync(w, null,
                new Dictionary<string, object> { ["出貨明細"] = firstLine, ["數量"] = 3 },
                new Dictionary<string, object> { ["出貨明細"] = secondLine, ["數量"] = 4 });
            var record = await w.Acc.GetAsync(sinv);
            var l = await w.Acc.F("sinv-line");
            Lines(w, record).Select(r => Str(r, l["品名"])).Should().Equal("六角螺絲", "六角螺絲");
            Lines(w, record).Select(r => Num(r, l["單價"])).Should().Equal(100m, 100m);
            await IssueOk(w, sinv);
            (await ShipmentLineAsync(w, first, "已開票量")).Should().Be(3);
            (await ShipmentLineAsync(w, second, "已開票量")).Should().Be(4);
            (await OrderLineAsync(w, order, lines[0], "已開票量")).Should().Be(7);
            (await HeaderAsync(w, sinv, "含稅總計")).Should().Be(735, "700 外加 5%");
        }

        [Fact]
        public async Task T_IN4_InvoicedShipment_CannotBeCancelled_UntilTheInvoiceIsVoid()
        {
            var w = await OpenAsync();
            var (order, lines) = await OrderAsync(w, (w.Goods, 10, 100));
            var (shipment, shipLine) = await ShipAsync(w, order, lines[0], 6);
            var draft = await R.OkAsync(await ConvertAsync(_admin, shipment, ShipmentToInvoice, (shipLine, 6)));
            var issued = await IssueOk(w, Id(draft));
            var no = Str(issued, (await w.Acc.F("sinv"))["內部單號"]);

            var cancel = await w.Inv!.TransitionAsync(_admin, await w.Inv.GetAsync(shipment), "shipment", "已取消");
            cancel.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await BodyOf(cancel)).Should().Contain(no!, "列出擋住的發票");

            (await VoidAsync(w, Id(draft))).StatusCode.Should().Be(HttpStatusCode.OK);
            (await ShipmentLineAsync(w, shipment, "已開票量")).Should().Be(0, "作廢減回");
            var ok = await w.Inv.TransitionAsync(_admin, await w.Inv.GetAsync(shipment), "shipment", "已取消");
            ok.StatusCode.Should().Be(HttpStatusCode.OK, await BodyOf(ok));
        }

        [Fact]
        public async Task T_IN5_ServiceLine_InvoiceIsTheDelivery()
        {
            var w = await OpenAsync();
            var service = await ItemAsync(_admin, "安裝服務", no: "S-001", price: 3000, type: "服務");
            var (order, lines) = await OrderAsync(w, (service, 1, 3000));

            var draft = await R.OkAsync(await ConvertAsync(_admin, order, ServiceToInvoice, (lines[0], 1)));
            await IssueOk(w, Id(draft));
            (await OrderLineAsync(w, order, lines[0], "已出貨量")).Should().Be(1, "服務列的交付就是開票");
            (await OrderLineAsync(w, order, lines[0], "已開票量")).Should().Be(1);
            var status = (await w.Sales!.KeysAsync(R.Order))["狀態"];
            Str(await w.Sales.GetAsync(order), status).Should().Be(await w.Sales.OptionAsync(R.Order, "狀態", "已出貨"), "全部列都交付，訂單自動轉已出貨（結案照銷售既有流程）");

            var voided = await VoidAsync(w, Id(draft));
            if (voided.IsSuccessStatusCode)
                (await OrderLineAsync(w, order, lines[0], "已出貨量")).Should().Be(0, "作廢減回交付");
            else
                voided.StatusCode.Should().Be(HttpStatusCode.Conflict, "訂單已完成鎖住下游時，作廢要先重開訂單：" + await BodyOf(voided));
        }

        [Fact]
        public async Task T_IN6_AccountingOnly_ManualInvoice_TouchesNoCounters()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var sinv = await InvoiceDraftAsync(w, null, Line("顧問費", 2, 1500));
            await IssueOk(w, sinv);
            (await VouchersOfAsync(w, sinv)).Should().ContainSingle("只開會計也能開立入帳");
            var f = await w.Acc.F("sinv-line");
            f.Keys.Should().NotContain(["出貨明細", "訂單明細"], "夥伴沒開，整合欄位不出現");
        }

        [Fact]
        public async Task T_IN6_SalesWithoutAccounting_InvoicedQtyStaysZero_AndIsNotManual()
        {
            var s = new R(_app);
            await s.OpenAsync("sales");
            var item = await ItemAsync(_admin, "六角螺絲", no: "A-100", price: 100, unit: "盒", supply: "外購");
            var customer = await PartnerAsync(_admin, "晨曦機械");
            var o = await s.KeysAsync(R.Order);
            var ol = await s.KeysAsync(R.OrderLine);
            async Task<HttpResponseMessage> Post(decimal? invoiced)
            {
                var line = new Dictionary<string, object> { [ol["品項"]] = item, [ol["數量"]] = 5, [ol["單價"]] = 100 };
                if (invoiced is { } q) line[ol["已開票量"]] = q;
                return await _admin.PostAsJsonAsync($"{Base}/modules/{R.Order}/records", new
                {
                    values = new Dictionary<string, object> { [o["客戶"]] = customer },
                    details = new Dictionary<string, object[]> { [R.OrderLine] = [new { values = line }] }
                });
            }
            var manual = await Post(5);
            manual.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await BodyOf(manual)).Should().Contain("已開票量由系統依下游單據計算，不能手動修改");
            var created = await R.OkAsync(await Post(null));
            var row = (await s.GetAsync(R.Id(created))).GetProperty("details").GetProperty(R.OrderLine)[0];
            (Num(row, ol["已開票量"]) ?? 0).Should().Be(0, "沒開會計就沒有開票來源");
        }
    }
}
