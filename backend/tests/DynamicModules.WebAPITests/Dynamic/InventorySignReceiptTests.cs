using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.InventoryRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// fl1 T-AN19（Q4）：庫存出貨單的「簽收單已回收」「簽收日期」標入帳後仍可補。
/// 已出貨（唯讀、非取消類，I-07 B'）後照樣能補，改出貨數量照擋；已取消的出貨單不能補。
/// 出廠檢視「簽收單未回收」＝已出貨且簽收單已回收不是「是」（沒填也算），清單 SQL 與記憶體判斷同一結果（審查建議 5）。
/// </summary>
public class InventorySignReceiptTests : IDisposable
{
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public InventorySignReceiptTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private static async Task<HttpResponseMessage> PutAsync(HttpClient c, InventoryRig rig, long id, Dictionary<string, object?> values, object? details = null) =>
        await c.PutAsJsonAsync($"{Base}/records/{id}", new { values, details, rowVersion = (await rig.GetAsync(id)).GetProperty("rowVersion").GetString() });

    [Fact]
    public async Task T_AN19_ShippedCanFillSignReceipt_QtyStaysLocked_CancelledIsBlocked()
    {
        var rig = await OpenAsync(_admin);
        var item = await rig.ItemAsync("軸承");
        var wh = await rig.WarehouseAsync("A", "成品倉");
        var customer = await rig.CustomerAsync("立新機械");
        await rig.OpeningAsync(wh, item, 20);
        var h = await rig.F("shipment");
        var l = await rig.F("shipment-line");

        var shipped = await rig.TransitionOk(_admin, await rig.ShipmentDraftAsync(customer, wh, item, 3), "shipment", "已出貨");
        var id = Id(shipped);
        var signed = await PutAsync(_admin, rig, id, new() { [h["簽收單已回收"]] = true, [h["簽收日期"]] = "2026-12-20" });
        signed.StatusCode.Should().Be(HttpStatusCode.OK, await signed.Content.ReadAsStringAsync());
        var after = await rig.GetAsync(id);
        after.GetProperty("values").GetProperty(h["簽收單已回收"]).GetBoolean().Should().BeTrue();
        Str(after, h["簽收日期"]).Should().Be("2026-12-20");

        var row = after.GetProperty("details").GetProperty(rig.Key("shipment-line"))[0];
        var qty = await PutAsync(_admin, rig, id, new(), new Dictionary<string, object[]>
        {
            [rig.Key("shipment-line")] = [new { id = Id(row), values = new Dictionary<string, object> { [l["數量"]] = 5 }, rowVersion = row.GetProperty("rowVersion").GetString() }]
        });
        qty.StatusCode.Should().Be(HttpStatusCode.Conflict, await qty.Content.ReadAsStringAsync());
        Num((await rig.GetAsync(id)).GetProperty("details").GetProperty(rig.Key("shipment-line"))[0], l["數量"]).Should().Be(3m);

        var cancelled = await rig.TransitionOk(_app.AsUser(Manager),
            await rig.TransitionOk(_admin, await rig.ShipmentDraftAsync(customer, wh, item, 2), "shipment", "已出貨"), "shipment", "已取消");
        var blocked = await PutAsync(_admin, rig, Id(cancelled), new() { [h["簽收單已回收"]] = true });
        var blockedBody = await blocked.Content.ReadAsStringAsync();
        blocked.StatusCode.Should().Be(HttpStatusCode.BadRequest, blockedBody);
        blockedBody.Should().Contain("已取消的單據不能補註記欄位");
        (await rig.GetAsync(Id(cancelled))).GetProperty("values").GetProperty(h["簽收單已回收"]).ValueKind.Should().NotBe(JsonValueKind.True);
    }

    /// <summary>出廠檢視「簽收單未回收」：已出貨、簽收單已回收為否或沒填的列出；已回收、草稿不列（布林 ne 的 SQL 結果，記憶體對照在 ConditionEvaluator 單元測試）。</summary>
    [Fact]
    public async Task T_AN19_FactoryView_ListsShippedWithoutReturnedReceipt()
    {
        var rig = await OpenAsync(_admin);
        var item = await rig.ItemAsync("軸承");
        var wh = await rig.WarehouseAsync("A", "成品倉");
        var customer = await rig.CustomerAsync("立新機械");
        await rig.OpeningAsync(wh, item, 20);
        var h = await rig.F("shipment");

        async Task<long> ShippedAsync(object? returned)
        {
            var s = await rig.TransitionOk(_admin, await rig.ShipmentDraftAsync(customer, wh, item, 1), "shipment", "已出貨");
            if (returned is not null)
                (await PutAsync(_admin, rig, Id(s), new() { [h["簽收單已回收"]] = returned })).StatusCode.Should().Be(HttpStatusCode.OK);
            return Id(s);
        }
        var no = await ShippedAsync(false);
        var yes = await ShippedAsync(true);
        var blank = await ShippedAsync(null);
        var noneYet = await ShippedAsync(JsonDocument.Parse("null").RootElement);
        var draft = Id(await rig.ShipmentDraftAsync(customer, wh, item, 1));

        var views = await JsonOf(await _admin.GetAsync($"{Base}/modules/{rig.Key("shipment")}/views"));
        var view = views.EnumerateArray().Single(v => v.GetProperty("name").ToString().Contains("簽收單未回收"));
        var filter = view.GetProperty("filter").GetRawText();
        var res = await _admin.GetAsync($"{Base}/modules/{rig.Key("shipment")}/records/paged?currentPage=1&pagesSize=50&filter={Uri.EscapeDataString(filter)}");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var ids = (await JsonOf(res)).GetProperty("items").EnumerateArray().Select(Id).ToList();
        ids.Should().Contain([no, blank, noneYet]).And.NotContain(yes).And.NotContain(draft);
    }
}
