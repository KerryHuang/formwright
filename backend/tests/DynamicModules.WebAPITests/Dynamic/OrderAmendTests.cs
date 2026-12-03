using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 內建銷售訂單「變更中」與生產「訂單確認建工令」的變更調和（s2f 設計 §6.2、§9.2）。
/// </summary>
public class OrderAmendTests : OrderWorkorderKit
{
    private async Task<string> StatusValueAsync(string label) => await _sales.OptionAsync(R.Order, "狀態", label);

    /// <summary>把訂單轉成變更中（帶變更原因）；回傳回應。</summary>
    protected async Task<HttpResponseMessage> EnterChangingAsync(long order, string reason = "客戶要求", HttpClient? c = null)
    {
        var current = await _sales.GetAsync(order);
        return await (c ?? _admin).PutAsJsonAsync($"{Base}/records/{order}", new
        {
            values = new Dictionary<string, object> { [(await _sales.KeysAsync(R.Order))["狀態"]] = await StatusValueAsync("變更中") },
            rowVersion = current.GetProperty("rowVersion").GetString(),
            amendReason = reason,
        });
    }

    /// <summary>變更中的訂單再確認；回傳回應。</summary>
    protected async Task<HttpResponseMessage> ReconfirmAsync(long order, HttpClient? c = null) => await ConfirmAsync(order, c);

    private async Task<string> OrderStateAsync(long order) =>
        (await _sales.GetAsync(order)).GetProperty("values").GetProperty((await _sales.KeysAsync(R.Order))["狀態"]).GetString()!;

    private static async Task<string> CodeAsync(HttpResponseMessage res) =>
        (await JsonOf(res)).TryGetProperty("code", out var c) ? c.GetString() ?? "" : "";

    [Fact]
    public async Task ChangingState_Exists_ReasonRequired()
    {
        await OpenAsync();
        var (order, _) = await DraftOrderAsync(new Line(null, 2, "驅動軸"));
        (await ConfirmAsync(order)).StatusCode.Should().Be(HttpStatusCode.OK);
        var sales = _app.AsUser("sales01");

        var blank = await EnterChangingAsync(order, "  ", sales);
        blank.StatusCode.Should().Be(HttpStatusCode.BadRequest, await blank.Content.ReadAsStringAsync());
        (await CodeAsync(blank)).Should().Be("AmendReasonRequired");

        var ok = await EnterChangingAsync(order, c: sales);
        ok.StatusCode.Should().Be(HttpStatusCode.OK, await ok.Content.ReadAsStringAsync());
        (await OrderStateAsync(order)).Should().Be(await StatusValueAsync("變更中"));
        var amendment = (await _sales.GetAsync(order)).GetProperty("amendment");
        amendment.GetProperty("reason").GetString().Should().Be("客戶要求");

        (await ReconfirmAsync(order, sales)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await OrderStateAsync(order)).Should().Be(await StatusValueAsync("已確認"));
    }

    [Fact]
    public async Task ShippedOrder_EnterChanging_Ok()
    {
        await OpenAsync();
        var (order, lines) = await DraftOrderAsync(new Line(null, 2, "驅動軸"));
        (await ConfirmAsync(order)).StatusCode.Should().Be(HttpStatusCode.OK);
        // 手打列記滿已出貨量 → 自動轉已出貨
        var current = await _sales.GetAsync(order);
        var line = current.GetProperty("details").GetProperty(R.OrderLine).EnumerateArray().Single();
        (await _admin.PutAsJsonAsync($"{Base}/records/{order}", new
        {
            values = new Dictionary<string, object>(),
            details = new Dictionary<string, object[]>
            {
                [R.OrderLine] = [new { id = lines[0], values = new Dictionary<string, object> { [(await _sales.KeysAsync(R.OrderLine))["已出貨量"]] = 2 },
                    rowVersion = line.GetProperty("rowVersion").GetString() }]
            },
            rowVersion = current.GetProperty("rowVersion").GetString()
        })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await OrderStateAsync(order)).Should().Be(await StatusValueAsync("已出貨"));

        var res = await EnterChangingAsync(order, c: _app.AsUser("sales01"));
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        (await OrderStateAsync(order)).Should().Be(await StatusValueAsync("變更中"));
    }
}
