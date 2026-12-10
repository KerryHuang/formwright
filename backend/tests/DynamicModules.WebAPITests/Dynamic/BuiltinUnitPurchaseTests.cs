using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.TestSupport;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>s2g1 內建積木包：採購、進貨明細選單位（只開採購也能用；轉進貨沿用採購當下的換算率）。</summary>
public sealed class BuiltinUnitPurchaseTests : IDisposable
{
    private const string Po = "pur-po", PoLine = "pur-po-line", ReceiptLine = "inv-receipt-line";
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;
    private long _bottle, _box, _pallet;

    public BuiltinUnitPurchaseTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    /// <summary>開採購（與需要時的庫存）；單位「瓶」「箱」，另建「棧板」。</summary>
    private async Task<InventoryRig?> SetupAsync(bool inventory = false)
    {
        InventoryRig? rig = null;
        if (inventory) rig = await InventoryRig.OpenAsync(_admin);
        else await R.OkAsync(await _admin.PostAsJsonAsync($"{R.Apps}/packages/purchase/open", new { groupMap = new Dictionary<string, object>() }));
        _bottle = await UnitIdAsync(_admin, "BTL");
        _box = await UnitIdAsync(_admin, "BOX");
        _pallet = R.Id(await R.OkAsync(await _admin.PostAsJsonAsync($"{Base}/modules/master-unit/records",
            new { values = await ByKeyAsync("master-unit", ("代碼", "PLT"), ("名稱", "棧板"), ("小數位", 0)) })));
        return rig;
    }

    private async Task<Dictionary<string, object?>> ByKeyAsync(string module, params (string Label, object? Value)[] values)
    {
        var f = await FieldsByLabel(_admin, module);
        return values.ToDictionary(v => f[v.Label], v => v.Value);
    }

    /// <summary>氣泡水：庫存單位瓶；箱＝24、棧板＝1440；採購單位棧板、進價 25920。</summary>
    private async Task<long> WaterAsync()
    {
        var values = await ByKeyAsync(ItemModule, ("品號", "W-1"), ("名稱", "氣泡水"), ("庫存單位", _bottle), ("進價（每預設採購單位）", 25920), ("預設採購單位", _pallet));
        var uom = new object[]
        {
            new { values = await ByKeyAsync("master-item-uom", ("單位", _box), ("換算率", 24)) },
            new { values = await ByKeyAsync("master-item-uom", ("單位", _pallet), ("換算率", 1440)) }
        };
        return R.Id(await R.OkAsync(await _admin.PostAsJsonAsync($"{Base}/modules/{ItemModule}/records",
            new { values, details = new Dictionary<string, object[]> { ["master-item-uom"] = uom } })));
    }

    private async Task<HttpResponseMessage> NewPoAsync(params (string Label, object? Value)[] line) =>
        await _admin.PostAsJsonAsync($"{Base}/modules/{Po}/records", new
        {
            values = await ByKeyAsync(Po, ("供應商", await PartnerAsync(_admin, "甲供應商" + Guid.NewGuid().ToString("N")[..4], "供應商"))),
            details = new Dictionary<string, object[]> { [PoLine] = [new { values = await ByKeyAsync(PoLine, line) }] }
        });

    private async Task<long> PoAsync(params (string Label, object? Value)[] line) => R.Id(await R.OkAsync(await NewPoAsync(line)));

    private async Task<JsonElement> RecordAsync(long id) => await R.OkAsync(await _admin.GetAsync($"{Base}/records/{id}"), HttpStatusCode.OK);

    private async Task<JsonElement> LineAsync(long id, string module = PoLine) => (await RecordAsync(id)).GetProperty("details").GetProperty(module)[0];

    private async Task<decimal> NumAsync(long id, string label, string module = PoLine) =>
        (await LineAsync(id, module)).GetProperty("values").GetProperty((await FieldsByLabel(_admin, module))[label]).GetDecimal();

    private async Task<HttpResponseMessage> EditLineAsync(long id, string module, params (string Label, object? Value)[] values)
    {
        var current = await RecordAsync(id);
        var row = current.GetProperty("details").GetProperty(module)[0];
        return await _admin.PutAsJsonAsync($"{Base}/records/{id}", new
        {
            values = new Dictionary<string, object>(),
            rowVersion = current.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object[]>
            {
                [module] = [new { id = R.Id(row), rowVersion = row.GetProperty("rowVersion").GetString(), values = await ByKeyAsync(module, values) }]
            }
        });
    }

    [Fact]
    public async Task PoLine_DefaultsPallet_Ratio1440()
    {
        await SetupAsync();
        var po = await PoAsync(("品項", await WaterAsync()), ("數量", 1));

        (await NumAsync(po, "單位")).Should().Be(_pallet);
        (await NumAsync(po, "換算率")).Should().Be(1440);
        (await NumAsync(po, "庫存單位數量")).Should().Be(1440);
        (await NumAsync(po, "單價")).Should().Be(25920);
    }

    [Fact]
    public async Task PoLine_PalletToBox_Price432()
    {
        await SetupAsync();
        var po = await PoAsync(("品項", await WaterAsync()), ("數量", 1));

        await R.OkAsync(await EditLineAsync(po, PoLine, ("單位", _box)), HttpStatusCode.OK);

        (await NumAsync(po, "單價")).Should().Be(432);
    }

    [Fact]
    public async Task PoLine_Bottle_Qty1_5_400()
    {
        await SetupAsync();
        var res = await NewPoAsync(("品項", await WaterAsync()), ("單位", _bottle), ("數量", 1.5m));

        var body = System.Text.RegularExpressions.Regex.Unescape(await res.Content.ReadAsStringAsync());
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("小數最多 0 位");
    }

    [Fact]
    public async Task PurchaseOnly_Works()
    {
        await SetupAsync();
        var po = await PoAsync(("品名", "手打品"), ("品項", await WaterAsync()), ("單位", _box), ("數量", 2));

        (await NumAsync(po, "庫存單位數量")).Should().Be(48);
    }

    private async Task<(long Po, long Receipt)> ConvertAsync(InventoryRig rig, long item, Func<Task>? beforeConvert = null)
    {
        var warehouse = await rig.WarehouseAsync("W1", "原料倉");
        var po = await PoAsync(("品項", item), ("數量", 1));
        await rig.ConfirmPoAsync(_admin, await RecordAsync(po), _app.AsUser(InventoryRig.Manager), InventoryRig.Manager);
        if (beforeConvert is not null) await beforeConvert();
        var line = R.Id(await LineAsync(po));
        var receipt = R.Id(await R.OkAsync(await _admin.PostAsJsonAsync(R.ConvertUrl(po, "inv-po-to-receipt"), new
        {
            values = await ByKeyAsync(rig.Key("receipt"), ("入庫倉", warehouse)),
            lines = new[] { new { sourceLineId = line, quantity = 1 } }
        })));
        return (po, receipt);
    }

    [Fact]
    public async Task PoToReceipt_MasterRatioChanged_KeepsPoLineRatio()
    {
        var rig = (await SetupAsync(inventory: true))!;
        var item = await WaterAsync();

        var (_, receipt) = await ConvertAsync(rig, item, async () =>
        {
            var record = await RecordAsync(item);
            var key = (await FieldsByLabel(_admin, "master-item-uom"))["單位"];
            var row = record.GetProperty("details").GetProperty("master-item-uom").EnumerateArray()
                .Single(r => r.GetProperty("values").GetProperty(key).GetInt64() == _pallet);
            await R.OkAsync(await _admin.PutAsJsonAsync($"{Base}/records/{item}", new
            {
                values = new Dictionary<string, object>(), rowVersion = record.GetProperty("rowVersion").GetString(),
                details = new Dictionary<string, object[]>
                {
                    ["master-item-uom"] = [new { id = R.Id(row), rowVersion = row.GetProperty("rowVersion").GetString(), values = await ByKeyAsync("master-item-uom", ("換算率", 1200)) }]
                }
            }), HttpStatusCode.OK);
        });

        (await NumAsync(receipt, "單位", ReceiptLine)).Should().Be(_pallet);
        (await NumAsync(receipt, "換算率", ReceiptLine)).Should().Be(1440);
        (await NumAsync(receipt, "庫存單位數量", ReceiptLine)).Should().Be(1440);
    }

    [Fact]
    public async Task PoToReceipt_ChangeUnit_400()
    {
        var rig = (await SetupAsync(inventory: true))!;
        var (_, receipt) = await ConvertAsync(rig, await WaterAsync());

        var res = await EditLineAsync(receipt, ReceiptLine, ("單位", _box));

        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await res.Content.ReadAsStringAsync());
    }
}
