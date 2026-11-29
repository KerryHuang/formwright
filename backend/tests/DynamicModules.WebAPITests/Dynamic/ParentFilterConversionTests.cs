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

    private async Task Seed(bool lines = false)
    {
        await _rig.Open(ParentFilterRig.Package(lines: lines));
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

    [Fact]
    public async Task CopiedDetailRows_FollowTheHeader()
    {
        await Seed(lines: true);
        var receiver = await _rig.Key("pick-row", "收件人");
        var note = await _rig.Key("pick-row", "品項說明");
        var quantity = await _rig.Key("pick-row", "訂量");
        object Row(string text, long person) => new { values = new Dictionary<string, object?> { [note] = text, [receiver] = person, [quantity] = 2 } };
        var created = await _rig.Post("pick-order", await _rig.Order("明細", _alpha, null),
            new Dictionary<string, object> { ["pick-row"] = new[] { Row("一", _a1), Row("二", _a2) } });
        await Is(HttpStatusCode.Created, created);
        var order = await JsonOf(created);
        await Move(_a2, _beta);
        var lines = order.GetProperty("details").GetProperty("pick-row").EnumerateArray()
            .Select(r => new { sourceLineId = r.GetProperty("id").GetInt64(), quantity = 2 }).ToArray();

        var res = await Convert(order.GetProperty("id").GetInt64(), new { lines });

        await Is(HttpStatusCode.Created, res);
        var body = await JsonOf(res);
        Notices(body).Should().Equal("提貨收件人甲二已不屬於甲公司，沒有帶到提貨單");
        var target = await _rig.Key("pick-pickrow", "提貨收件人");
        body.GetProperty("details").GetProperty("pick-pickrow").EnumerateArray()
            .Select(r => Ref(r.GetProperty("values"), target)).Should().BeEquivalentTo(new long?[] { _a1, null });
    }

    [Theory]
    [InlineData(false, "提貨客戶")] // 看不到上層欄位：上層沒有被複製
    [InlineData(true, null)]        // 讀不到下層記錄所在的模組：不能點名那筆
    public async Task Notice_NamesNothingTheOperatorCannotSee(bool noPersonAccess, string? hidden)
    {
        await Seed();
        var order = await NewOrder(_a1);
        await Move(_a1, _beta);
        await _rig.GrantSales("pick-firm");
        await _rig.GrantSales("pick-order");
        await _rig.GrantSales("pick-pickup", hidden is null ? [] : [hidden]);
        if (!noPersonAccess) await _rig.GrantSales("pick-person");

        var res = await Convert(order, client: _rig.App.AsUser("sales01"));

        await Is(HttpStatusCode.Created, res);
        var body = await JsonOf(res);
        Notices(body).Should().Equal(Generic);
        Ref(body.GetProperty("values"), await _rig.Key("pick-pickup", "提貨人")).Should().BeNull();
    }
}
