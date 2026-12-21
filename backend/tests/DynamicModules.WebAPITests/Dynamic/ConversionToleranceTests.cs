using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.InventoryRig;
using P = DynamicModules.WebAPITests.Dynamic.AppTestPackagesConversion;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>轉換超轉容許測試共用：設計器改比例、讀可轉清單。</summary>
internal static class ToleranceKit
{
    public const string RangeMessage = "允許超轉比例必須介於 0 到 100，小數最多兩位";
    public const string OverLimit = "轉換數量超過剩餘量加允許超轉的上限";
    public const string OverRemaining = "轉換數量超過剩餘量";

    public static async Task<JsonObject> ConversionAsync(HttpClient admin, string key)
    {
        var res = await admin.GetAsync($"{Base}/conversions");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return JsonNode.Parse(await res.Content.ReadAsStringAsync())!.AsArray()
            .Single(c => (string?)c!["key"] == key)!.AsObject();
    }

    /// <summary>照設計器：讀出現值、只改比例、整份存回。</summary>
    public static async Task<HttpResponseMessage> PutToleranceAsync(HttpClient admin, string key, decimal? percent)
    {
        var current = await ConversionAsync(admin, key);
        current["definition"]!["lines"]!["tolerancePercent"] = percent;
        return await admin.PutAsync($"{Base}/conversions/{key}", new StringContent(current.ToJsonString(), Encoding.UTF8, "application/json"));
    }

    public static async Task SetAsync(HttpClient admin, string key, decimal? percent)
    {
        var res = await PutToleranceAsync(admin, key, percent);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    /// <summary>目前存的比例（沒設是 null）。</summary>
    public static async Task<decimal?> StoredAsync(HttpClient admin, string key) =>
        (decimal?)(await ConversionAsync(admin, key))["definition"]!["lines"]!["tolerancePercent"];

    public static async Task<JsonElement> AvailabilityAsync(HttpClient client, long sourceId, string key)
    {
        var res = await client.GetAsync($"{Base}/records/{sourceId}/conversions");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).EnumerateArray().Single(c => c.GetProperty("key").GetString() == key);
    }

    public static (decimal Converted, decimal Remaining, decimal Max) Line(JsonElement availability, int index = 0)
    {
        var line = availability.GetProperty("lines")[index];
        return (line.GetProperty("converted").GetDecimal(), line.GetProperty("remaining").GetDecimal(), line.GetProperty("maxQuantity").GetDecimal());
    }

    public static async Task FieldErrorAsync(HttpResponseMessage res, string field, string expected)
    {
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        JsonDocument.Parse(body).RootElement.GetProperty("errors").GetProperty(field)[0].GetString().Should().Be(expected);
    }
}

/// <summary>超轉容許（設計 2026-11-30-conversion-tolerance-design.md）：用自建四模組驗範圍、比例 0 不變、調低不溯及既有、取消釋放與無權訊息。</summary>
[Trait("Category", "Postgres")]
public class ConversionToleranceStageTests : IClassFixture<TestApp>
{
    private readonly TestApp _app;
    private readonly ConversionQuantityRig _rig;

    public ConversionToleranceStageTests(TestApp app)
    {
        _app = app;
        _rig = new ConversionQuantityRig(app);
    }

    private string ConvertUrl(ConversionQuantityRig.Source s, string key) => $"{Base}/records/{s.Id}/conversions/{key}/convert";

    private Task<HttpResponseMessage> TryConvertAsync(ConversionQuantityRig.Source s, string key, decimal qty, HttpClient? client = null) =>
        (client ?? _rig.Admin).PostAsJsonAsync(ConvertUrl(s, key), new { lines = new[] { new { sourceLineId = s.LineId, quantity = qty } } });

    [Fact]
    public async Task Tol02_PercentOutOfRange_400_AndUnchanged()
    {
        var c = await _rig.SetupAsync();
        var key = await _rig.DefineAsync(c, tolerance: 5);

        foreach (var bad in new[] { 101m, 2.555m, -1m })
            await ToleranceKit.FieldErrorAsync(await _rig.SetToleranceAsync(c, key, bad), "definition.lines.tolerancePercent", ToleranceKit.RangeMessage);

        (await ToleranceKit.StoredAsync(_rig.Admin, key)).Should().Be(5m);
        foreach (var good in new[] { 0m, 2.55m, 100m })
            await ConversionQuantityRig.OkAsync(await _rig.SetToleranceAsync(c, key, good));
    }

    [Fact]
    public async Task Tol02_RangeMessage_FollowsRequestLocale()
    {
        var c = await _rig.SetupAsync();
        var key = await _rig.DefineAsync(c);
        var english = _app.AsUser("admin");
        english.DefaultRequestHeaders.Add("X-Locale", "en-US");

        await ToleranceKit.FieldErrorAsync(await ToleranceKit.PutToleranceAsync(english, key, 101),
            "definition.lines.tolerancePercent", "The over-conversion tolerance must be between 0 and 100, with at most two decimal places");
    }

    [Fact]
    public async Task Tol05_OverLimitFieldError_FollowsRequestLocale()
    {
        var c = await _rig.SetupAsync();
        var key = await _rig.DefineAsync(c, tolerance: 5);
        var s = await _rig.NewSourceAsync(c, "PO-T05L", 100);
        var english = _app.AsUser("admin");
        english.DefaultRequestHeaders.Add("X-Locale", "en-US");

        await ToleranceKit.FieldErrorAsync(await TryConvertAsync(s, key, 106, english), "lines[0].quantity",
            "The quantity exceeds the remaining quantity plus the allowed over-conversion");
    }

    [Fact]
    public async Task Tol05_SameLineTwiceInOneRequest_SharesTheLimit()
    {
        var c = await _rig.SetupAsync();
        var key = await _rig.DefineAsync(c, tolerance: 5);
        var s = await _rig.NewSourceAsync(c, "PO-T05B", 100);

        var res = await _rig.Admin.PostAsJsonAsync(ConvertUrl(s, key), new
        {
            lines = new[] { new { sourceLineId = s.LineId, quantity = 100m }, new { sourceLineId = s.LineId, quantity = 6m } }
        });
        await ToleranceKit.FieldErrorAsync(res, "lines[1].quantity", ToleranceKit.OverLimit);
        await _rig.ConvertAsync(s, key, (s.LineId, 100), (s.LineId, 5));
    }

    [Fact]
    public async Task Tol05_LimitIsNotRounded()
    {
        // D-04：數量 10、比例 5% 的上限是 10.5
        var c = await _rig.SetupAsync();
        var key = await _rig.DefineAsync(c, tolerance: 5);
        var s = await _rig.NewSourceAsync(c, "PO-T05C", 10);

        ToleranceKit.Line(await ToleranceKit.AvailabilityAsync(_rig.Admin, s.Id, key)).Max.Should().Be(10.5m);
        await ToleranceKit.FieldErrorAsync(await TryConvertAsync(s, key, 10.51m), "lines[0].quantity", ToleranceKit.OverLimit);
        await _rig.ConvertAsync(s, key, (s.LineId, 10.5m));
    }

    [Fact]
    public async Task Tol08_ReaderCannotSeeSource_409WithoutAnyNumbers()
    {
        var c = await _rig.SetupAsync(sourceDeniedGroup: ConversionQuantityRig.WarehouseGroup);
        var key = await _rig.DefineAsync(c, tolerance: 5);
        var s = await _rig.NewSourceAsync(c, "PO-T07", 100);
        var rc = await _rig.ConvertAsync(s, key, (s.LineId, 100));
        await ConversionQuantityRig.OkAsync(await _rig.SetTargetQtyAsync(_rig.Keeper, c, rc, 0, 105));

        var message = await ConversionQuantityRig.ConflictAsync(await _rig.SetTargetQtyAsync(_rig.Keeper, c, rc, 0, 106),
            "超過來源明細的數量（你無權檢視該單據）");
        message.Should().NotContain("PO-T07").And.NotContain("100").And.NotContain("105").And.NotContain("5%");
    }

    [Fact]
    public async Task Tol09_SourceReduction_SharesTheTolerance()
    {
        // 內建採購單確認後被簽核鎖定，改量用自建模組驗（同一個數量階段）
        var c = await _rig.SetupAsync();
        var key = await _rig.DefineAsync(c, tolerance: 5);
        var s = await _rig.NewSourceAsync(c, "PO-T09", 100);
        await _rig.ConvertAsync(s, key, (s.LineId, 100));

        await ConversionQuantityRig.ConflictAsync(await _rig.SetSourceQtyAsync(c, s, 95),
            "已轉出 100，數量改成 95 會超過允許超轉 5% 的上限");
        (await _rig.SourceQtyAsync(c, s)).Should().Be(100m);
        await ConversionQuantityRig.OkAsync(await _rig.SetSourceQtyAsync(c, s, 96));
        (await _rig.SourceQtyAsync(c, s)).Should().Be(96m);
    }

    [Fact]
    public async Task Tol10_ZeroPercent_BehavesAsBefore()
    {
        var c = await _rig.SetupAsync();
        var key = await _rig.DefineAsync(c, tolerance: 0);
        var s = await _rig.NewSourceAsync(c, "PO-T10", 10);
        var rc = await _rig.ConvertAsync(s, key, (s.LineId, 8));

        await ToleranceKit.FieldErrorAsync(await TryConvertAsync(s, key, 3), "lines[0].quantity", ToleranceKit.OverRemaining);
        await ConversionQuantityRig.ConflictAsync(await _rig.SetTargetQtyAsync(_rig.Sales, c, rc, 0, 11),
            "超過來源明細的數量：PO-T10 第 1 列共 10，轉出合計會是 11");
        await ConversionQuantityRig.ConflictAsync(await _rig.SetSourceQtyAsync(c, s, 5), "數量不能小於已轉出的 8");
        var listed = await ToleranceKit.AvailabilityAsync(_rig.Admin, s.Id, key);
        ToleranceKit.Line(listed).Should().Be((8m, 2m, 2m));
        listed.GetProperty("tolerancePercent").GetDecimal().Should().Be(0m);
    }

    [Fact]
    public async Task Tol10_PercentNotSet_ReportsZero()
    {
        var c = await _rig.SetupAsync();
        var key = await _rig.DefineAsync(c);
        var s = await _rig.NewSourceAsync(c, "PO-T10B", 10);

        var listed = await ToleranceKit.AvailabilityAsync(_rig.Admin, s.Id, key);
        listed.GetProperty("tolerancePercent").GetDecimal().Should().Be(0m);
        ToleranceKit.Line(listed).Should().Be((0m, 10m, 10m));
    }

    [Fact]
    public async Task Tol12_LoweringPercent_NotRetroactive()
    {
        var c = await _rig.SetupAsync();
        var key = await _rig.DefineAsync(c, tolerance: 5);
        var s = await _rig.NewSourceAsync(c, "PO-T12", 100);
        var rc = await _rig.ConvertAsync(s, key, (s.LineId, 105));
        await ConversionQuantityRig.OkAsync(await _rig.SetToleranceAsync(c, key, 0));

        // 剩餘量已是負的、上限用完：可轉清單的 maxQuantity 是 0，不是負數
        ToleranceKit.Line(await ToleranceKit.AvailabilityAsync(_rig.Admin, s.Id, key)).Should().Be((105m, -5m, 0m));
        await ConversionQuantityRig.OkAsync(await _rig.SetTargetLineTitleAsync(c, rc, 0, "改備註"));
        await ConversionQuantityRig.OkAsync(await _rig.SetTargetQtyAsync(_rig.Sales, c, rc, 0, 104));
        await ConversionQuantityRig.ConflictAsync(await _rig.SetTargetQtyAsync(_rig.Sales, c, rc, 0, 106),
            "超過來源明細的數量：PO-T12 第 1 列共 100，轉出合計會是 106");
    }

    [Fact]
    public async Task Tol13_CancelledOverReceipt_ReleasesTolerance()
    {
        var c = await _rig.SetupAsync();
        var key = await _rig.DefineAsync(c, tolerance: 5);
        var s = await _rig.NewSourceAsync(c, "PO-T13", 100);
        var a = await _rig.ConvertAsync(s, key, (s.LineId, 105));
        await ConversionQuantityRig.OkAsync(await _rig.SetStatusAsync(c, a, c.Void));
        var b = await _rig.ConvertAsync(s, key, (s.LineId, 100));

        await ConversionQuantityRig.OkAsync(await _rig.SetTargetQtyAsync(_rig.Sales, c, b, 0, 105));
        var message = await ConversionQuantityRig.ConflictAsync(await _rig.SetStatusAsync(c, a, c.Draft), null);
        message.Should().StartWith("超過來源明細的數量");
        (await _rig.StatusAsync(c, a)).Should().Be($"opt_{c.Void}");
    }
}

/// <summary>超轉容許走內建積木包的兩個用途：採購轉進貨（超收）、訂單轉出貨（超交），以及整合暫停／恢復保留比例。</summary>
public class ConversionToleranceInventoryTests : IDisposable
{
    private const string PoToReceipt = "inv-po-to-receipt", OrderToShipment = "inv-order-to-shipment";

    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public ConversionToleranceInventoryTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private sealed record Po(InventoryRig Rig, long Warehouse, JsonElement Record, string No)
    {
        public long LineId => Id(Record.GetProperty("details").GetProperty(Rig.Key("po-line"))[0]);
    }

    /// <summary>開採購與庫存、比例設成 <paramref name="percent"/>，建一張已確認、第 1 列數量 100 的採購單。</summary>
    private async Task<Po> PoAsync(decimal? percent = 5)
    {
        var rig = await InventoryRig.OpenAsync(_admin);
        if (percent is not null) await ToleranceKit.SetAsync(_admin, PoToReceipt, percent);
        var warehouse = await rig.WarehouseAsync("WH-A", "主倉");
        var supplier = await rig.SupplierAsync("晨曦供應");
        var item = await rig.ItemAsync("六角螺絲", price: 10);
        var po = await rig.ConfirmPoAsync(_admin, await rig.PoDraftAsync(supplier, item, 100), _admin, "admin");
        return new Po(rig, warehouse, po, Str(po, (await rig.F("po"))["採購單號"])!);
    }

    private async Task<HttpResponseMessage> ReceiveAsync(Po po, decimal qty) =>
        await _admin.PostAsJsonAsync($"{Base}/records/{Id(po.Record)}/conversions/{PoToReceipt}/convert", new
        {
            values = new Dictionary<string, object> { [(await po.Rig.F("receipt"))["入庫倉"]] = po.Warehouse },
            lines = new[] { new { sourceLineId = po.LineId, quantity = qty } }
        });

    private async Task<long> ReceiveOkAsync(Po po, decimal qty)
    {
        var res = await ReceiveAsync(po, qty);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    /// <summary>改某張單第 1 列的數量。</summary>
    private async Task<HttpResponseMessage> SetQtyAsync(InventoryRig rig, long id, string lineCode, decimal qty, string lineModule)
    {
        var record = await rig.GetAsync(id);
        var line = record.GetProperty("details").GetProperty(lineModule)[0];
        var key = (await rig.F(lineCode))["數量"];
        return await _admin.PutAsJsonAsync($"{Base}/records/{id}", new
        {
            values = new { }, rowVersion = record.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object[]>
            {
                [lineModule] = [new { id = Id(line), rowVersion = line.GetProperty("rowVersion").GetString(),
                    values = new Dictionary<string, object> { [key] = qty } }]
            }
        });
    }

    private Task<HttpResponseMessage> SetReceiptQtyAsync(Po po, long receipt, decimal qty) =>
        SetQtyAsync(po.Rig, receipt, "receipt-line", qty, po.Rig.Key("receipt-line"));

    private async Task<decimal?> QtyAsync(InventoryRig rig, long id, string lineCode) =>
        Num((await rig.GetAsync(id)).GetProperty("details").GetProperty(rig.Key(lineCode))[0], (await rig.F(lineCode))["數量"]);

    private static async Task ConflictAsync(HttpResponseMessage res, string expected) => await ConversionQuantityRig.ConflictAsync(res, expected);

    [Fact]
    public async Task Tol01_Designer_SavesAndReturnsPercent()
    {
        var po = await PoAsync(percent: null);
        (await ToleranceKit.StoredAsync(_admin, PoToReceipt)).Should().BeNull("內建積木包不帶比例（D-10）");

        await ToleranceKit.SetAsync(_admin, PoToReceipt, 5);

        (await ToleranceKit.StoredAsync(_admin, PoToReceipt)).Should().Be(5m);
        (await ToleranceKit.AvailabilityAsync(_admin, Id(po.Record), PoToReceipt)).GetProperty("tolerancePercent").GetDecimal().Should().Be(5m);
    }

    [Fact]
    public async Task Tol03_OverReceiptWithinTolerance_Converts()
    {
        var po = await PoAsync();
        var before = await ToleranceKit.AvailabilityAsync(_admin, Id(po.Record), PoToReceipt);
        before.GetProperty("tolerancePercent").GetDecimal().Should().Be(5m);
        ToleranceKit.Line(before).Should().Be((0m, 100m, 105m));

        var receipt = await ReceiveOkAsync(po, 105);

        (await QtyAsync(po.Rig, receipt, "receipt-line")).Should().Be(105m);
        ToleranceKit.Line(await ToleranceKit.AvailabilityAsync(_admin, Id(po.Record), PoToReceipt)).Should().Be((105m, -5m, 0m));
    }

    [Fact]
    public async Task Tol04_Tol05_OverTolerance_400_NothingCreated()
    {
        var po = await PoAsync();
        ToleranceKit.Line(await ToleranceKit.AvailabilityAsync(_admin, Id(po.Record), PoToReceipt)).Max.Should().Be(105m);

        await ToleranceKit.FieldErrorAsync(await ReceiveAsync(po, 106), "lines[0].quantity", ToleranceKit.OverLimit);

        ToleranceKit.Line(await ToleranceKit.AvailabilityAsync(_admin, Id(po.Record), PoToReceipt)).Converted.Should().Be(0m);
        await ReceiveOkAsync(po, 105);
    }

    [Fact]
    public async Task Tol06_FullyReceivedLine_CanStillTakeTheTolerance()
    {
        var po = await PoAsync();
        await ReceiveOkAsync(po, 100);
        ToleranceKit.Line(await ToleranceKit.AvailabilityAsync(_admin, Id(po.Record), PoToReceipt)).Should().Be((100m, 0m, 5m));

        var more = await ReceiveOkAsync(po, 5);

        (await QtyAsync(po.Rig, more, "receipt-line")).Should().Be(5m);
    }

    [Fact]
    public async Task Tol07_DraftReceiptEdit_WithinPasses_OverBlocked()
    {
        var po = await PoAsync();
        var receipt = await ReceiveOkAsync(po, 100);

        await ConversionQuantityRig.OkAsync(await SetReceiptQtyAsync(po, receipt, 105));
        await ConflictAsync(await SetReceiptQtyAsync(po, receipt, 106),
            $"超過來源明細的數量：{po.No} 第 1 列共 100（允許超轉 5%，上限 105），轉出合計會是 106");

        (await QtyAsync(po.Rig, receipt, "receipt-line")).Should().Be(105m);
    }

    [Fact]
    public async Task Tol11_OrderToShipment_OverDelivery()
    {
        var sales = new R(_app);
        await sales.OpenAsync("sales");
        var rig = await InventoryRig.OpenAsync(_admin, purchase: false);
        await ToleranceKit.SetAsync(_admin, OrderToShipment, 5);
        var warehouse = await rig.WarehouseAsync("WH-A", "主倉");
        var item = await ApiTestKit.ItemAsync(_admin, "六角螺絲", no: "A-100", price: 100, cost: 80, unit: "盒");
        var customer = await PartnerAsync(_admin, "晨曦機械");
        var o = await sales.KeysAsync(R.Order);
        var ol = await sales.KeysAsync(R.OrderLine);
        var order = await R.OkAsync(await _admin.PostAsJsonAsync($"{Base}/modules/{R.Order}/records", new
        {
            values = new Dictionary<string, object> { [o["客戶"]] = customer },
            details = new Dictionary<string, object[]>
            {
                [R.OrderLine] = [new { values = new Dictionary<string, object> { [ol["品項"]] = item, [ol["數量"]] = 20, [ol["單價"]] = 120 } }]
            }
        }));
        await sales.MoveAsync(R.Id(order), R.Order, "狀態", "已確認");
        var lineId = Id((await sales.GetAsync(R.Id(order))).GetProperty("details").GetProperty(R.OrderLine)[0]);
        var shipHeader = await rig.F("shipment");
        Task<HttpResponseMessage> ShipAsync(decimal qty) => _admin.PostAsJsonAsync(R.ConvertUrl(R.Id(order), OrderToShipment), new
        {
            values = new Dictionary<string, object> { [shipHeader["出庫倉"]] = warehouse },
            lines = new[] { new { sourceLineId = lineId, quantity = qty } }
        });

        await ToleranceKit.FieldErrorAsync(await ShipAsync(22), "lines[0].quantity", ToleranceKit.OverLimit);
        var shipped = await R.OkAsync(await ShipAsync(21));
        (await QtyAsync(rig, R.Id(shipped), "shipment-line")).Should().Be(21m);

        var current = await sales.GetAsync(R.Id(order));
        var line = current.GetProperty("details").GetProperty(R.OrderLine)[0];
        var reduce = await _admin.PutAsJsonAsync($"{Base}/records/{R.Id(order)}", new
        {
            values = new { }, rowVersion = current.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object[]>
            {
                [R.OrderLine] = [new { id = lineId, rowVersion = line.GetProperty("rowVersion").GetString(),
                    values = new Dictionary<string, object> { [ol["數量"]] = 19 } }]
            }
        });
        await ConflictAsync(reduce, "已轉出 21，數量改成 19 會超過允許超轉 5% 的上限");
    }

    private (string Status, string? Reason) Integration(string appKey, string code)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var appId = db.Set<App>().AsNoTracking().Single(a => a.Key == appKey).Id;
        var row = db.Set<AppIntegration>().AsNoTracking().Single(x => x.AppId == appId && x.Code == code);
        return (row.Status, row.Reason);
    }

    private bool IsActive(string conversion)
    {
        using var scope = _app.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<DynamicDbContext>().Set<Conversion>().AsNoTracking().Single(c => c.Key == conversion).Active;
    }

    [Fact]
    public async Task Tol14_CustomerPercent_SurvivesReconcileSuspendAndResume()
    {
        await InventoryRig.OpenAsync(_admin);
        await ToleranceKit.SetAsync(_admin, PoToReceipt, 5);

        var retry = await _admin.PostAsync($"{Apps}/inventory/integrations/fromPurchase/retry", null);
        retry.StatusCode.Should().Be(HttpStatusCode.OK, await retry.Content.ReadAsStringAsync());
        Integration("inventory", "fromPurchase").Should().Be((IntegrationStatus.Active, (string?)null));
        (await ToleranceKit.StoredAsync(_admin, PoToReceipt)).Should().Be(5m);

        (await _admin.PostAsJsonAsync($"{Apps}/purchase/close", new { cascade = false })).StatusCode.Should().Be(HttpStatusCode.OK);
        IsActive(PoToReceipt).Should().BeFalse("整合暫停時轉換停用");
        var reopened = await _admin.PostAsync($"{Apps}/purchase/reopen", null);
        reopened.StatusCode.Should().Be(HttpStatusCode.OK, await reopened.Content.ReadAsStringAsync());

        Integration("inventory", "fromPurchase").Status.Should().Be(IntegrationStatus.Active);
        IsActive(PoToReceipt).Should().BeTrue();
        (await ToleranceKit.StoredAsync(_admin, PoToReceipt)).Should().Be(5m);
    }
}

/// <summary>套件格式 14 的 <c>lines.tolerancePercent</c>（超轉容許設計 D-08、D-11、TD-02、TD-03；TOL-15、TOL-16）：一般與整合轉換。</summary>
[Trait("Category", "Postgres")]
public class ConversionTolerancePackageTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private const string General = "sales-quote-to-order", GeneralApp = "sales-flow";
    private const string LineCopy = "\"copy\": [ { \"from\": \"quote-line.item\", \"to\": \"order-line.item\" } ] } } ]";

    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public ConversionTolerancePackageTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private static string GeneralPackage(int formatVersion = 14, string? percent = null, string version = "1.0.0", bool copy = true)
    {
        var json = AppTestPackagesV3.Sales(formatVersion: formatVersion);
        json.Should().Contain(LineCopy);
        var lines = copy ? LineCopy[..^6] : "\"copy\": []";
        json = json.Replace(LineCopy, lines + (percent is null ? "" : $", \"tolerancePercent\": {percent}") + " } } ]");
        return json.Replace("\"version\": \"1.0.0\"", $"\"version\": \"{version}\"");
    }

    private static string IntegrationPackage(int formatVersion = 14, string? percent = null, string version = "1.0.0", bool copy = true)
    {
        var conversion = P.ConversionJson();
        const string itemCopy = "\"copy\": [ { \"from\": \"test-partner/p-doc-line.item\", \"to\": \"t-doc-line.item\" } ]";
        conversion.Should().Contain(itemCopy);
        conversion = conversion.Replace(itemCopy, (copy ? itemCopy : "\"copy\": []") + (percent is null ? "" : $", \"tolerancePercent\": {percent}"));
        return P.OwnerPackage(formatVersion: formatVersion, conversions: $"[ {conversion} ]", version: version);
    }

    private Task<HttpResponseMessage> ImportAsync(string json) =>
        _admin.PostAsync($"{Apps}/packages/import", new StringContent(json, Encoding.UTF8, "application/json"));

    private async Task ImportOkAsync(string json, HttpStatusCode expected = HttpStatusCode.Created)
    {
        var res = await ImportAsync(json);
        res.StatusCode.Should().Be(expected, await res.Content.ReadAsStringAsync());
    }

    private async Task<string> RejectedAsync(string json)
    {
        var res = await ImportAsync(json);
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        return body;
    }

    private async Task OpenAsync(string id, params string[] groups)
    {
        var res = await _admin.PostAsJsonAsync($"{Apps}/packages/{id}/open",
            new { groupMap = groups.ToDictionary(g => g, _ => (object)new { mode = "create" }) });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
    }

    private async Task OpenGeneralAsync(string json)
    {
        await ImportOkAsync(json);
        await OpenAsync(GeneralApp, "sales", "lead");
    }

    private async Task OpenIntegrationAsync(string json)
    {
        await ImportOkAsync(P.PartnerPackage());
        await ImportOkAsync(json);
        await OpenAsync(P.Partner);
        await OpenAsync(P.Owner);
        var res = await _admin.PutAsJsonAsync($"{Apps}/{P.Owner}/integrations/{P.Integration}", new { enabled = true });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        IntegrationRow().Status.Should().Be(IntegrationStatus.Active, IntegrationRow().Reason);
    }

    private AppIntegration IntegrationRow()
    {
        using var scope = _app.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<DynamicDbContext>().Set<AppIntegration>().AsNoTracking().Single(x => x.Code == P.Integration);
    }

    private async Task<JsonNode> ExportAsync(string app)
    {
        var res = await _admin.GetAsync($"{Apps}/{app}/export");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return JsonNode.Parse(await res.Content.ReadAsStringAsync())!;
    }

    private static JsonObject ExportedLines(JsonNode package, bool integration) =>
        (integration ? package["integrations"]![0]!["conversions"]![0]! : package["conversions"]![0]!)["lines"]!.AsObject();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Tol16_Format13_Rejected_Format14_InstallsAndExports(bool integration)
    {
        string Build(int format) => integration ? IntegrationPackage(format, "5") : GeneralPackage(format, "5");
        var (app, key) = integration ? (P.Owner, P.Conversion) : (GeneralApp, General);

        (await RejectedAsync(Build(13))).Should().Contain("formatVersion 14 才支援 lines.tolerancePercent");

        if (integration) await OpenIntegrationAsync(Build(14));
        else await OpenGeneralAsync(Build(14));
        (await ToleranceKit.StoredAsync(_admin, key)).Should().Be(5m);

        var exported = await ExportAsync(app);
        exported["formatVersion"]!.GetValue<int>().Should().Be(AppPackageData.CurrentFormatVersion);
        ((decimal?)ExportedLines(exported, integration)["tolerancePercent"]).Should().Be(5m);

        await ToleranceKit.SetAsync(_admin, key, 0);
        ExportedLines(await ExportAsync(app), integration).ContainsKey("tolerancePercent").Should().BeFalse("比例 0 不寫出（D-11）");
    }

    [Fact]
    public async Task Tol16_UninstalledIntegration_DeclaredZero_NotExported()
    {
        // 審查建議（codex 第一輪）：夥伴沒開、整合未安裝時照宣告匯出，宣告的 0 也不寫出（D-11）
        await ImportOkAsync(IntegrationPackage(percent: "0"));
        await OpenAsync(P.Owner);
        ExportedLines(await ExportAsync(P.Owner), integration: true).ContainsKey("tolerancePercent").Should().BeFalse("比例 0 不寫出（D-11）");
    }

    [Theory]
    [InlineData("101")]
    [InlineData("2.555")]
    [InlineData("-1")]
    public async Task Tol16_OutOfRangeInPackage_Rejected(string percent)
    {
        (await RejectedAsync(GeneralPackage(percent: percent))).Should().Contain(ToleranceKit.RangeMessage);
        (await RejectedAsync(IntegrationPackage(percent: percent))).Should().Contain(ToleranceKit.RangeMessage);
    }

    private async Task<(JsonElement Item, string Token)> PreviewAsync(string app, string itemId)
    {
        var res = await _admin.PostAsJsonAsync($"{Apps}/{app}/upgrade/preview", new { });
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.OK, body);
        var preview = JsonDocument.Parse(body).RootElement.Clone();
        return (preview.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == itemId),
            preview.GetProperty("token").GetString()!);
    }

    private async Task ApplyAsync(string app, string token, string itemId)
    {
        var res = await _admin.PostAsJsonAsync($"{Apps}/{app}/upgrade", new { token, items = new[] { itemId } });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    private Conversion Stored(string key)
    {
        using var scope = _app.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<DynamicDbContext>().Set<Conversion>().AsNoTracking().Single(c => c.Key == key);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("10")]
    public async Task Tol15_Upgrade_KeepsCustomerPercent(string? newPackagePercent)
    {
        // 新版不論帶不帶比例，都不比也不覆寫（D-08）
        await OpenGeneralAsync(GeneralPackage());
        await ToleranceKit.SetAsync(_admin, General, 5);
        await ImportOkAsync(GeneralPackage(percent: newPackagePercent, version: "1.1.0", copy: false), HttpStatusCode.OK);

        var (item, token) = await PreviewAsync(GeneralApp, $"conversion:{General}");
        item.GetProperty("category").GetString().Should().Be("newOnly", item.GetRawText());
        item.GetProperty("applicable").GetBoolean().Should().BeTrue(item.GetRawText());
        await ApplyAsync(GeneralApp, token, $"conversion:{General}");

        var lines = Stored(General).Definition.Lines!;
        lines.Copy.Should().BeEmpty();
        lines.TolerancePercent.Should().Be(5m);
    }

    [Fact]
    public async Task Tol15_CustomerOnlyPercent_IsNotADifference()
    {
        await OpenGeneralAsync(GeneralPackage());
        await ToleranceKit.SetAsync(_admin, General, 5);
        // 新版只改別的東西（列印範本名稱），轉換沒有任何差異
        await ImportOkAsync(GeneralPackage(version: "1.1.0").Replace("\"name\": { \"zh-TW\": \"報價單\" }", "\"name\": { \"zh-TW\": \"報價單 v2\" }"),
            HttpStatusCode.OK);

        var res = await _admin.PostAsJsonAsync($"{Apps}/{GeneralApp}/upgrade/preview", new { });
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.OK, body);
        JsonDocument.Parse(body).RootElement.GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("id").GetString()).Should().NotContain($"conversion:{General}");
    }

    [Fact]
    public async Task Tol15_NewVersionOnlyChangesPercent_IsNotADifference()
    {
        // D-08：新版只改宣告的比例，一般轉換與整合都不列成差異
        await OpenGeneralAsync(GeneralPackage(percent: "5"));
        await OpenIntegrationAsync(IntegrationPackage(percent: "5"));
        await ImportOkAsync(GeneralPackage(percent: "20", version: "1.1.0"), HttpStatusCode.OK);
        await ImportOkAsync(IntegrationPackage(percent: "20", version: "1.1.0"), HttpStatusCode.OK);

        foreach (var (app, itemId) in new[] { (GeneralApp, $"conversion:{General}"), (P.Owner, $"integration:{P.Integration}") })
        {
            var res = await _admin.PostAsJsonAsync($"{Apps}/{app}/upgrade/preview", new { });
            var body = await res.Content.ReadAsStringAsync();
            if (res.StatusCode == HttpStatusCode.Conflict) continue; // 整個積木包沒有可更新的東西
            res.StatusCode.Should().Be(HttpStatusCode.OK, body);
            JsonDocument.Parse(body).RootElement.GetProperty("items").EnumerateArray()
                .Select(i => i.GetProperty("id").GetString()).Should().NotContain(itemId);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("10")]
    public async Task Tol15_IntegrationUpgrade_KeepsCustomerPercent(string? newPackagePercent)
    {
        await OpenIntegrationAsync(IntegrationPackage());
        await ToleranceKit.SetAsync(_admin, P.Conversion, 5);
        await ImportOkAsync(IntegrationPackage(percent: newPackagePercent, version: "1.1.0", copy: false), HttpStatusCode.OK);

        var itemId = $"integration:{P.Integration}";
        var (item, token) = await PreviewAsync(P.Owner, itemId);
        item.GetProperty("applicable").GetBoolean().Should().BeTrue(item.GetRawText());
        await ApplyAsync(P.Owner, token, itemId);

        var row = IntegrationRow();
        row.Status.Should().Be(IntegrationStatus.Active, row.Reason);
        var lines = Stored(P.Conversion).Definition.Lines!;
        lines.Copy.Should().BeEmpty();
        lines.TolerancePercent.Should().Be(5m);
    }
}
