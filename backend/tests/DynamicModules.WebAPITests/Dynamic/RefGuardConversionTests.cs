using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Data;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.Mcp.McpTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// #178（設計 2026-11-30-conversion-ref-guard-blank-design.md）：轉換複製來的參照值不符目標欄位的參照守衛時留白建立、回應附提示。
/// 情境是虛構的訂貨單轉提貨單：提貨收件人限在職人員、提貨客戶限往來中的公司。
/// </summary>
[Trait("Category", "Postgres")]
public class RefGuardConversionTests : IDisposable
{
    private const string Dropped = "提貨收件人甲二目前的狀態不能選，沒有帶到提貨單";

    private readonly ParentFilterRig _rig = new(NewApp());
    private long _alpha, _a1, _a2;

    public void Dispose() => _rig.Dispose();

    private async Task Seed(Dictionary<string, string> config, bool lines = false)
    {
        await _rig.Open(ParentFilterRig.Package(filters: config, lines: lines, states: true));
        _alpha = await _rig.CreateFirm("甲公司", states: true);
        _a1 = await _rig.CreatePerson("甲一", _alpha, states: true);
        _a2 = await _rig.CreatePerson("甲二", _alpha, states: true);
    }

    private static Dictionary<string, string> Receiver(bool required = false) =>
        new() { ["pickrow.receiver"] = ParentFilterRig.Guard("person") + (required ? ", \"required\": true" : "") };

    private Task<HttpResponseMessage> Convert(long order, object? body = null) =>
        _rig.Admin.PostAsJsonAsync($"{Base}/records/{order}/conversions/pick-order-to-pickup/convert", body ?? new { });

    private static async Task<JsonElement> Created(HttpResponseMessage res)
    {
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private static string[] Notices(JsonElement body) =>
        body.GetProperty("notices").EnumerateArray().Select(x => x.GetString()!).ToArray();

    private static long? Ref(JsonElement values, string key) =>
        values.TryGetProperty(key, out var v) && v.ValueKind != JsonValueKind.Null ? v.GetInt64() : null;

    private async Task<int> PickupCount() =>
        (await JsonOf(await _rig.Admin.GetAsync($"{Base}/modules/pick-pickup/records/light"))).GetProperty("total").GetInt32();

    /// <summary>訂貨單（甲公司）兩列明細，收件人依序是甲一、甲二；回傳全數轉換用的 lines。</summary>
    private async Task<(long Order, object[] Lines)> OrderWithTwoRows()
    {
        var receiver = await _rig.Key("pick-row", "收件人");
        var note = await _rig.Key("pick-row", "品項說明");
        var quantity = await _rig.Key("pick-row", "訂量");
        object Row(string text, long person) => new { values = new Dictionary<string, object?> { [note] = text, [receiver] = person, [quantity] = 2 } };
        var order = await Created(await _rig.Post("pick-order", await _rig.Order("明細", _alpha, null),
            new Dictionary<string, object> { ["pick-row"] = new[] { Row("一", _a1), Row("二", _a2) } }));
        var lines = order.GetProperty("details").GetProperty("pick-row").EnumerateArray()
            .Select(r => (object)new { sourceLineId = r.GetProperty("id").GetInt64(), quantity = 2 }).ToArray();
        return (order.GetProperty("id").GetInt64(), lines);
    }

    /// <summary>RGB-05</summary>
    [Fact]
    public async Task CopiedDetailValue_NotAllowedByTheGuard_IsLeftBlank_WithANotice()
    {
        await Seed(Receiver(), lines: true);
        var (order, lines) = await OrderWithTwoRows();
        await _rig.Disable("pick-person", _a2);

        var body = await Created(await Convert(order, new { lines }));

        Notices(body).Should().Equal(Dropped);
        var target = await _rig.Key("pick-pickrow", "提貨收件人");
        var note = await _rig.Key("pick-pickrow", "提貨說明");
        body.GetProperty("details").GetProperty("pick-pickrow").EnumerateArray()
            .Select(r => (r.GetProperty("values").GetProperty(note).GetString(), Ref(r.GetProperty("values"), target)))
            .Should().BeEquivalentTo(new (string?, long?)[] { ("一", _a1), ("二", null) });
    }

    /// <summary>RGB-06</summary>
    [Fact]
    public async Task ABlankedRequiredFieldOnADetailRow_SaysWhyOnThatRow()
    {
        await Seed(Receiver(required: true), lines: true);
        var (order, lines) = await OrderWithTwoRows();
        await _rig.Disable("pick-person", _a2);

        var res = await Convert(order, new { lines });

        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await res.Content.ReadAsStringAsync());
        var error = (await JsonOf(res)).GetProperty("errors").EnumerateObject().Should().ContainSingle().Subject;
        error.Name.Should().Be($"details.pick-pickrow[1].{await _rig.Key("pick-pickrow", "提貨收件人")}");
        error.Value.EnumerateArray().Select(e => e.GetString()).Should().Equal(Dropped, "此欄位必填");
        (await PickupCount()).Should().Be(0);
    }

    /// <summary>RGB-07：解析不到標題時不點名。</summary>
    [Fact]
    public async Task NoTitle_TheNoticeNamesNothing()
    {
        await Seed(Receiver(), lines: true);
        var (order, lines) = await OrderWithTwoRows();
        await _rig.Disable("pick-person", _a2);
        await ClearTitle(_a2, await _rig.Key("pick-person", "姓名"));

        var body = await Created(await Convert(order, new { lines }));

        Notices(body).Should().Equal("有一個欄位的值目前的狀態不能選，沒有帶到提貨單");
    }

    /// <summary>
    /// VG-27（#554-4）：讀者看不到那筆的狀態時仍然留白，提示不提單據、狀態與欄位；標題也看不到時相同。
    /// 目標欄位必填時整筆 400、內容是「不存在或無權選取」。讀者看不到那一筆時照舊由新增驗證擋下，回應也是同一句。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VG27_HiddenState_StillBlanked_WithAGenericNotice(bool required)
    {
        await Seed(Receiver(required), lines: true);
        var (order, lines) = await OrderWithTwoRows();
        await _rig.Disable("pick-person", _a2);
        foreach (var m in new[] { "pick-order", "pick-pickup", "pick-firm" }) await _rig.GrantSales(m);
        var state = (await _rig.Module("pick-person")).GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("type").GetString() == "enum").GetProperty("label").GetProperty("zh-TW").GetString()!;
        await _rig.GrantSales("pick-person", state);
        var sales = _rig.App.AsUser("sales01");

        var res = await sales.PostAsJsonAsync($"{Base}/records/{order}/conversions/pick-order-to-pickup/convert", new { lines });

        var body = await res.Content.ReadAsStringAsync();
        if (required)
        {
            res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
            var error = JsonDocument.Parse(body).RootElement.GetProperty("errors").EnumerateObject().Should().ContainSingle().Subject;
            error.Name.Should().Be($"details.pick-pickrow[1].{await _rig.Key("pick-pickrow", "提貨收件人")}");
            error.Value.EnumerateArray().Select(e => e.GetString()).Should().Equal("參照的資料不存在或無權選取", "此欄位必填");
            (await PickupCount()).Should().Be(0);
            return;
        }
        res.StatusCode.Should().Be(HttpStatusCode.Created, body);
        var created = JsonDocument.Parse(body).RootElement;
        Notices(created).Should().Equal("有參照資料沒有帶過去，請檢查後自行填寫");
        body.Should().NotContain("狀態不能選");
        var target = await _rig.Key("pick-pickrow", "提貨收件人");
        created.GetProperty("details").GetProperty("pick-pickrow").EnumerateArray()
            .Select(r => Ref(r.GetProperty("values"), target)).Should().BeEquivalentTo(new long?[] { _a1, null });
    }

    /// <summary>姓名是必填，畫面存不出空標題，直接改資料庫模擬既有資料。</summary>
    private async Task ClearTitle(long id, string nameKey)
    {
        using var scope = _rig.App.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var record = await db.Set<Record>().SingleAsync(r => r.Id == id);
        var values = JsonNode.Parse(record.ValuesJson)!.AsObject();
        values.Remove(nameKey);
        record.ValuesJson = values.ToJsonString();
        record.Title = "";
        await db.SaveChangesAsync();
    }

    /// <summary>RGB-09：守衛留白的欄位是另一欄上層過濾的上層時，下層跟著留白；提示守衛的在前。</summary>
    [Fact]
    public async Task BlankedByTheGuard_AlsoBlanksTheFilteredChild()
    {
        await Seed(new() { ["pickup.customer"] = ParentFilterRig.Guard("firm") });
        await _rig.SetStandardFilters();
        var order = await _rig.Create("pick-order", await _rig.Order("連鎖", _alpha, _a1));
        await _rig.Disable("pick-firm", _alpha);

        var body = await Created(await Convert(order));

        Notices(body).Should().Equal("提貨客戶甲公司目前的狀態不能選，沒有帶到提貨單", "有一個欄位的值已不屬於本單的上層，沒有帶到提貨單");
        Ref(body.GetProperty("values"), await _rig.Key("pick-pickup", "提貨客戶")).Should().BeNull();
        Ref(body.GetProperty("values"), await _rig.Key("pick-pickup", "提貨人")).Should().BeNull();
        body.GetProperty("values").GetProperty(await _rig.Key("pick-pickup", "提貨主旨")).GetString().Should().Be("連鎖");
    }
}
