using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.Mcp.McpTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// pb2 D-15、D-16：轉換複製來的下層參照不屬於本單上層時留白建立、回應附提示；使用者在轉換視窗自己選的值照驗。
/// 情境同 CRM 報價轉訂單帶聯絡人（虛構的訂貨單轉提貨單）。
/// </summary>
[Trait("Category", "Postgres")]
public class ParentFilterConversionTests : IDisposable
{
    private const string Generic = "有一個欄位的值已不屬於本單的上層，沒有帶到提貨單";

    private readonly ParentFilterRig _rig = new(NewApp());
    private long _alpha, _beta, _a1, _a2, _b1;

    public void Dispose() => _rig.Dispose();

    private async Task Seed(bool lines = false, Dictionary<string, string>? config = null)
    {
        await _rig.Open(ParentFilterRig.Package(filters: config, lines: lines));
        await _rig.SetStandardFilters();
        if (lines)
            await Is(HttpStatusCode.OK, await _rig.SetFilter("pick-pickrow", "提貨收件人",
                await _rig.Filter("pick-pickup", "提貨客戶", "pick-person", "所屬公司", "header")));
        _alpha = await _rig.CreateFirm("甲公司");
        _beta = await _rig.CreateFirm("乙公司");
        _a1 = await _rig.CreatePerson("甲一", _alpha);
        _a2 = await _rig.CreatePerson("甲二", _alpha);
        _b1 = await _rig.CreatePerson("乙一", _beta);
    }

    private static async Task Is(HttpStatusCode status, HttpResponseMessage res) =>
        res.StatusCode.Should().Be(status, await res.Content.ReadAsStringAsync());

    private async Task Move(long person, long firm) =>
        await Is(HttpStatusCode.OK, await _rig.Put(person, new() { [await _rig.Key("pick-person", "所屬公司")] = firm }));

    private Task<HttpResponseMessage> Convert(long order, object? body = null, HttpClient? client = null) =>
        (client ?? _rig.Admin).PostAsJsonAsync($"{Base}/records/{order}/conversions/pick-order-to-pickup/convert", body ?? new { });

    private static object Values(params (string Key, object? Value)[] values) =>
        new { values = values.ToDictionary(v => v.Key, v => v.Value) };

    private static string[] Notices(JsonElement body) =>
        body.GetProperty("notices").EnumerateArray().Select(x => x.GetString()!).ToArray();

    private static long? Ref(JsonElement values, string key) =>
        values.TryGetProperty(key, out var v) && v.ValueKind != JsonValueKind.Null ? v.GetInt64() : null;

    private async Task<long> NewOrder(long? contact) => await _rig.Create("pick-order", await _rig.Order("轉單", _alpha, contact));

    private async Task<int> PickupCount() =>
        (await JsonOf(await _rig.Admin.GetAsync($"{Base}/modules/pick-pickup/records/light"))).GetProperty("total").GetInt32();

    [Fact]
    public async Task CopiedChild_NoLongerBelonging_IsLeftBlank_WithANotice()
    {
        await Seed();
        var order = await NewOrder(_a1);
        await Move(_a1, _beta);

        var res = await Convert(order);

        await Is(HttpStatusCode.Created, res);
        var body = await JsonOf(res);
        Notices(body).Should().Equal("提貨人甲一已不屬於甲公司，沒有帶到提貨單");
        var stored = (await JsonOf(await _rig.Admin.GetAsync($"{Base}/records/{body.GetProperty("id").GetInt64()}"))).GetProperty("values");
        Ref(stored, await _rig.Key("pick-pickup", "提貨客戶")).Should().Be(_alpha);
        Ref(stored, await _rig.Key("pick-pickup", "提貨人")).Should().BeNull();
        stored.GetProperty(await _rig.Key("pick-pickup", "提貨主旨")).GetString().Should().Be("轉單");
    }

    [Fact]
    public async Task Notice_FollowsTheRequestLocale()
    {
        await Seed();
        var order = await NewOrder(_a1);
        await Move(_a1, _beta);
        var english = _rig.App.AsUser();
        english.DefaultRequestHeaders.Add("X-Locale", "en-US");

        var notice = Notices(await JsonOf(await Convert(order, client: english))).Single();

        notice.Should().Contain("甲一 no longer belongs to 甲公司");
    }

    [Fact]
    public async Task ValuePickedInTheDialog_IsStillChecked()
    {
        await Seed();
        var order = await NewOrder(_a1);
        await Move(_a1, _beta);
        var contact = await _rig.Key("pick-pickup", "提貨人");

        // 送的值和來源一樣也算使用者自己選的
        var blocked = await Convert(order, Values((contact, _a1)));
        await Is(HttpStatusCode.BadRequest, blocked);
        Regex.Unescape(await blocked.Content.ReadAsStringAsync()).Should().Contain("提貨人必須屬於本單的提貨客戶");
        (await PickupCount()).Should().Be(0);

        var ok = await Convert(order, Values((contact, _a2)));
        await Is(HttpStatusCode.Created, ok);
        var body = await JsonOf(ok);
        Notices(body).Should().BeEmpty();
        Ref(body.GetProperty("values"), contact).Should().Be(_a2);
    }

    [Fact]
    public async Task TheFinalParentValue_Decides()
    {
        await Seed();
        var customer = await _rig.Key("pick-pickup", "提貨客戶");
        var contact = await _rig.Key("pick-pickup", "提貨人");

        // 使用者在轉換視窗換了客戶
        var changed = await JsonOf(await Convert(await NewOrder(_a1), Values((customer, _beta))));
        Notices(changed).Should().Equal("提貨人甲一已不屬於乙公司，沒有帶到提貨單");
        Ref(changed.GetProperty("values"), customer).Should().Be(_beta);
        Ref(changed.GetProperty("values"), contact).Should().BeNull();

        // 清空客戶：沒有上層可點名
        var emptied = await JsonOf(await Convert(await NewOrder(_a1), Values((customer, null))));
        Notices(emptied).Should().Equal(Generic);
        Ref(emptied.GetProperty("values"), contact).Should().BeNull();

        // 聯絡人已換到乙公司，視窗改選乙公司：複製的值屬於最終的上層，照帶
        var order = await NewOrder(_a2);
        await Move(_a2, _beta);
        var follows = await JsonOf(await Convert(order, Values((customer, _beta))));
        Notices(follows).Should().BeEmpty();
        Ref(follows.GetProperty("values"), contact).Should().Be(_a2);
    }

    private static async Task<Dictionary<string, string[]>> Errors(HttpResponseMessage res)
    {
        await Is(HttpStatusCode.BadRequest, res);
        return (await JsonOf(res)).GetProperty("errors").EnumerateObject()
            .ToDictionary(e => e.Name, e => e.Value.EnumerateArray().Select(x => x.GetString()!).ToArray());
    }

    /// <summary>留白的欄位是必填：轉換照必填擋下，同一個欄位的錯誤先說明為什麼是空的。</summary>
    [Fact]
    public async Task ABlankedRequiredField_SaysWhy()
    {
        await Seed(config: new() { ["pickup.contact"] = "\"required\": true" });
        var order = await NewOrder(_a1);
        await Move(_a1, _beta);

        var errors = await Errors(await Convert(order));

        errors[await _rig.Key("pick-pickup", "提貨人")].Should().Equal("提貨人甲一已不屬於甲公司，沒有帶到提貨單", "此欄位必填");
        errors.Should().HaveCount(1);
        (await PickupCount()).Should().Be(0);
    }

    [Fact]
    public async Task ABlankedRequiredFieldOnADetailRow_SaysWhyOnThatRow()
    {
        await Seed(lines: true, config: new() { ["pickrow.receiver"] = "\"required\": true" });
        var (order, lines) = await OrderWithTwoRows();
        await Move(_a2, _beta);

        var errors = await Errors(await Convert(order, new { lines }));

        errors[$"details.pick-pickrow[1].{await _rig.Key("pick-pickrow", "提貨收件人")}"]
            .Should().Equal("提貨收件人甲二已不屬於甲公司，沒有帶到提貨單", "此欄位必填");
        errors.Should().HaveCount(1);
        (await PickupCount()).Should().Be(0);
    }

    /// <summary>訂貨單（甲公司）兩列明細，收件人依序是甲一、甲二；回傳全數轉換用的 lines。</summary>
    private async Task<(long Order, object[] Lines)> OrderWithTwoRows()
    {
        var receiver = await _rig.Key("pick-row", "收件人");
        var note = await _rig.Key("pick-row", "品項說明");
        var quantity = await _rig.Key("pick-row", "訂量");
        object Row(string text, long person) => new { values = new Dictionary<string, object?> { [note] = text, [receiver] = person, [quantity] = 2 } };
        var created = await _rig.Post("pick-order", await _rig.Order("明細", _alpha, null),
            new Dictionary<string, object> { ["pick-row"] = new[] { Row("一", _a1), Row("二", _a2) } });
        await Is(HttpStatusCode.Created, created);
        var order = await JsonOf(created);
        var lines = order.GetProperty("details").GetProperty("pick-row").EnumerateArray()
            .Select(r => (object)new { sourceLineId = r.GetProperty("id").GetInt64(), quantity = 2 }).ToArray();
        return (order.GetProperty("id").GetInt64(), lines);
    }

    [Fact]
    public async Task CopiedDetailRows_FollowTheHeader()
    {
        await Seed(lines: true);
        var (order, lines) = await OrderWithTwoRows();
        await Move(_a2, _beta);

        var res = await Convert(order, new { lines });

        await Is(HttpStatusCode.Created, res);
        var body = await JsonOf(res);
        Notices(body).Should().Equal("提貨收件人甲二已不屬於甲公司，沒有帶到提貨單");
        var target = await _rig.Key("pick-pickrow", "提貨收件人");
        body.GetProperty("details").GetProperty("pick-pickrow").EnumerateArray()
            .Select(r => Ref(r.GetProperty("values"), target)).Should().BeEquivalentTo(new long?[] { _a1, null });
    }

    /// <summary>連鎖（客戶 → 提貨人 → 提貨品項）：提貨人留白後，依提貨人過濾的品項也留白（#170）。</summary>
    [Fact]
    public async Task BlankingAParent_AlsoBlanksTheGrandchild()
    {
        await _rig.Open(ParentFilterRig.Package(chain: true));
        await _rig.SetStandardFilters();
        await Is(HttpStatusCode.OK, await _rig.SetFilter("pick-pickup", "提貨品項",
            await _rig.Filter("pick-pickup", "提貨人", "pick-goods", "保管人")));
        _alpha = await _rig.CreateFirm("甲公司");
        _beta = await _rig.CreateFirm("乙公司");
        _a1 = await _rig.CreatePerson("甲一", _alpha);
        var goods = await _rig.Create("pick-goods", new()
        {
            [await _rig.Key("pick-goods", "品名")] = "墊片", [await _rig.Key("pick-goods", "保管人")] = _a1
        });
        var values = await _rig.Order("連鎖", _alpha, _a1);
        values[await _rig.Key("pick-order", "訂貨品項")] = goods;
        var order = await _rig.Create("pick-order", values);
        // 品項仍屬於甲一；只有甲一不再屬於甲公司
        await Move(_a1, _beta);

        var res = await Convert(order);

        await Is(HttpStatusCode.Created, res);
        var body = await JsonOf(res);
        // 品項的上層（提貨人）這時已經是空的，沒有記錄可以點名
        Notices(body).Should().Equal("提貨人甲一已不屬於甲公司，沒有帶到提貨單", Generic);
        var stored = (await JsonOf(await _rig.Admin.GetAsync($"{Base}/records/{body.GetProperty("id").GetInt64()}"))).GetProperty("values");
        Ref(stored, await _rig.Key("pick-pickup", "提貨人")).Should().BeNull();
        Ref(stored, await _rig.Key("pick-pickup", "提貨品項")).Should().BeNull();
    }

    /// <summary>過濾設定失效（比對欄位停用）：不留白，整個轉換照舊被擋（#170）。</summary>
    [Fact]
    public async Task BrokenFilter_IsNotBlanked_TheConversionIsRejected()
    {
        await Seed();
        var order = await NewOrder(_a1);
        await Is(HttpStatusCode.OK, await _rig.Admin.PutAsJsonAsync($"{Base}/fields/{await _rig.Id("pick-person", "所屬公司")}/status",
            new { status = "inactive" }));

        var errors = await Errors(await Convert(order));

        errors[await _rig.Key("pick-pickup", "提貨人")].Should().ContainSingle().Which.Should().Contain("上層過濾設定已失效");
        (await PickupCount()).Should().Be(0);
    }

    /// <summary>
    /// 看得到上層欄位、讀不到上層記錄所在的模組：複製的客戶本身就過不了參照檢查，轉換不會成功，
    /// 所以讓下層必填，從錯誤裡看提示用的是不點名的句子。
    /// </summary>
    [Fact]
    public async Task Notice_NamesNoParentRecordTheOperatorCannotRead()
    {
        await Seed(config: new() { ["pickup.contact"] = "\"required\": true" });
        var order = await NewOrder(_a1);
        await Move(_a1, _beta);
        foreach (var module in new[] { "pick-person", "pick-order", "pick-pickup" }) await _rig.GrantSales(module);

        var res = await Convert(order, client: _rig.App.AsUser("sales01"));

        var errors = await Errors(res);
        errors[await _rig.Key("pick-pickup", "提貨人")].Should().Equal(Generic, "此欄位必填");
        System.Text.RegularExpressions.Regex.Unescape(await res.Content.ReadAsStringAsync()).Should().NotContain("甲公司").And.NotContain("甲一");
    }

    [Theory]
    [InlineData("提貨客戶", null)]    // 看不到上層欄位：上層沒有被複製
    [InlineData(null, "pick-person")] // 讀不到下層記錄所在的模組：不能點名那筆
    public async Task Notice_NamesNothingTheOperatorCannotSee(string? hidden, string? unreadable)
    {
        await Seed();
        var order = await NewOrder(_a1);
        await Move(_a1, _beta);
        foreach (var module in new[] { "pick-firm", "pick-person" }.Where(m => m != unreadable)) await _rig.GrantSales(module);
        await _rig.GrantSales("pick-order");
        await _rig.GrantSales("pick-pickup", hidden is null ? [] : [hidden]);

        var res = await Convert(order, client: _rig.App.AsUser("sales01"));

        await Is(HttpStatusCode.Created, res);
        var body = await JsonOf(res);
        Notices(body).Should().Equal(Generic);
        Ref(body.GetProperty("values"), await _rig.Key("pick-pickup", "提貨人")).Should().BeNull();
    }
}
