using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s2g5 第一輪審查必修（R3、R4、R10）的反例：沿用 <see cref="SubLineCoreTests.Package"/>（單據 → 明細 → 分配），
/// 另加記錄模組（單據新增時事件建一筆，讓單據「已記帳」）與明細的公式欄位「分配兩倍」。操作者是非管理員 sales01（群組 sales）。全部虛構。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class SubLineReviewFixTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private const string Doc = "tsl-doc", Line = "tsl-line", Alloc = "tsl-alloc";
    private readonly TestApp _app = new();
    private readonly HttpClient _admin, _sales;

    public SubLineReviewFixTests()
    {
        _admin = _app.AsUser();
        _sales = _app.AsUser("sales01");
    }

    public void Dispose() => _app.Dispose();

    private const string LogModule = """
        ,
            { "code": "sl-log", "key": "tsl-log", "name": { "zh-TW": "記錄" }, "kind": "standalone", "titleField": "no",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "no", "type": "text", "label": { "zh-TW": "單號" } } ] } ] }
        """;

    private const string LogEvent = """
        ,
          "events": [ { "code": "tsl-log-on-create", "name": { "zh-TW": "新增時記錄" }, "active": true, "source": "sl-doc",
            "trigger": { "on": "create" }, "when": null,
            "effects": [ { "code": "log", "kind": "create", "target": "sl-log",
              "set": [ { "to": "sl-log.no", "from": { "side": "header", "field": "sl-doc.no" } } ] } ] } ]
        """;

    private const string AllocQtyStart = "{ \"code\": \"allocQty\", ";
    private const string FormulaField = "{ \"code\": \"allocDouble\", \"type\": \"formula\", \"label\": { \"zh-TW\": \"分配兩倍\" }, "
        + "\"config\": { \"formula\": \"{allocQty} * 2\", \"resultType\": \"number\", \"scale\": 3 } },\n                ";

    private static async Task<string> Body(HttpResponseMessage res) => SalesRig.Text(await res.Content.ReadAsStringAsync());

    private async Task SetupAsync(bool withEvent = false, bool canAdd = true)
    {
        var json = SubLineCoreTests.Package(extraModules: withEvent ? LogModule : "", events: withEvent ? LogEvent : "")
            .Replace(AllocQtyStart, FormulaField + AllocQtyStart);
        var imported = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(json, Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await Body(imported));
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/test-subline/open", new { groupMap = new Dictionary<string, object>() });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await Body(opened));
        var granted = await _admin.PutAsJsonAsync($"{Base}/modules/{Doc}/permissions", new
        {
            groups = new[] { new { groupId = DashboardTestKit.GroupId(_app, "sales"),
                privileges = new { read = true, add = canAdd, edit = true, delete = true, printExport = true, pricing = true, approve = false }, scope = "all" } },
            users = Array.Empty<object>(), fields = Array.Empty<object>(), options = Array.Empty<object>()
        });
        granted.StatusCode.Should().Be(HttpStatusCode.OK, await Body(granted));
    }

    private static object AllocRow(Dictionary<string, string> a, string code, decimal qty) =>
        new { values = new Dictionary<string, object> { [a["代號"]] = code, [a["數量"]] = qty } };

    private async Task<JsonElement> CreateAsync(HttpClient c, decimal allocQty)
    {
        var d = await FieldsByLabel(_admin, Doc);
        var l = await FieldsByLabel(_admin, Line);
        var a = await FieldsByLabel(_admin, Alloc);
        var res = await c.PostAsJsonAsync($"{Base}/modules/{Doc}/records", new
        {
            values = new Dictionary<string, object> { [d["單號"]] = "RF-1" },
            details = new Dictionary<string, object[]>
            {
                [Line] = [new { values = new Dictionary<string, object> { [l["品名"]] = "甲", [l["數量"]] = 10m },
                    details = new Dictionary<string, object[]> { [Alloc] = [AllocRow(a, "A", allocQty)] } }]
            }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await Body(res));
        return await JsonOf(res);
    }

    private static JsonElement LineOf(JsonElement doc) => doc.GetProperty("details").GetProperty(Line)[0];

    private static JsonElement AllocOf(JsonElement line) => line.GetProperty("details").GetProperty(Alloc)[0];

    private async Task<HttpResponseMessage> ChangeAllocQtyAsync(JsonElement doc, decimal qty)
    {
        var a = await FieldsByLabel(_admin, Alloc);
        var line = LineOf(doc);
        var alloc = AllocOf(line);
        return await _sales.PutAsJsonAsync($"{Base}/records/{doc.GetProperty("id").GetInt64()}", new
        {
            values = new Dictionary<string, object>(), rowVersion = doc.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object[]>
            {
                [Line] = [new { id = line.GetProperty("id").GetInt64(), rowVersion = line.GetProperty("rowVersion").GetString(),
                    values = new Dictionary<string, object>(),
                    details = new Dictionary<string, object[]> { [Alloc] = [new { id = alloc.GetProperty("id").GetInt64(),
                        rowVersion = alloc.GetProperty("rowVersion").GetString(), values = new Dictionary<string, object> { [a["數量"]] = qty } }] } }]
            }
        });
    }

    /// <summary>R3：已記帳的單據，表頭與明細都沒改、只在巢狀子表改數量，事實鎖要擋下（409），子表維持原值。</summary>
    [Fact]
    public async Task R3_PostedByEvent_NestedSubLineChange_Rejected409()
    {
        await SetupAsync(withEvent: true);
        var doc = await CreateAsync(_sales, 4m);
        var res = await ChangeAllocQtyAsync(doc, 9m);
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, await Body(res));
        (await Body(res)).Should().Contain("已記帳");

        var a = await FieldsByLabel(_admin, Alloc);
        var reread = await JsonOf(await _admin.GetAsync($"{Base}/records/{doc.GetProperty("id").GetInt64()}"));
        AllocOf(LineOf(reread)).GetProperty("values").GetProperty(a["數量"]).GetDecimal().Should().Be(4m);
    }

    /// <summary>R4：只有編輯權、沒有新增權的使用者，在既有單據新增一列明細（明細模組底下有子表）照樣存得進去。</summary>
    [Fact]
    public async Task R4_EditWithoutAdd_NewLineOnExistingDoc_Allowed()
    {
        await SetupAsync(canAdd: false);
        var doc = await CreateAsync(_admin, 4m);
        var l = await FieldsByLabel(_admin, Line);
        var res = await _sales.PutAsJsonAsync($"{Base}/records/{doc.GetProperty("id").GetInt64()}", new
        {
            values = new Dictionary<string, object>(), rowVersion = doc.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object[]>
            {
                [Line] = [new { values = new Dictionary<string, object> { [l["品名"]] = "乙", [l["數量"]] = 3m } }]
            }
        });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await Body(res));
        (await JsonOf(res)).GetProperty("details").GetProperty(Line).GetArrayLength().Should().Be(2);

        // 沒有新增權：新增單據照樣被擋（確認權限確實沒有 Add）
        var d = await FieldsByLabel(_admin, Doc);
        var denied = await _sales.PostAsJsonAsync($"{Base}/modules/{Doc}/records",
            new { values = new Dictionary<string, object> { [d["單號"]] = "RF-2" } });
        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden, await Body(denied));
    }

    /// <summary>R10：改子表數量後，明細上引用彙總的公式用新的彙總值（4 → 15，兩倍 8 → 30）。</summary>
    [Fact]
    public async Task R10_SubLineChanged_LineFormulaUsesNewRollup()
    {
        await SetupAsync();
        var doc = await CreateAsync(_sales, 4m);
        var l = await FieldsByLabel(_admin, Line);
        LineOf(doc).GetProperty("values").GetProperty(l["分配兩倍"]).GetDecimal().Should().Be(8m, "非管理員看得到明細上的彙總與公式（S5）");

        var res = await ChangeAllocQtyAsync(doc, 15m);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await Body(res));
        var line = LineOf(await JsonOf(await _admin.GetAsync($"{Base}/records/{doc.GetProperty("id").GetInt64()}")));
        line.GetProperty("values").GetProperty(l["已分配"]).GetDecimal().Should().Be(15m);
        line.GetProperty("values").GetProperty(l["分配兩倍"]).GetDecimal().Should().Be(30m);
    }

    /// <summary>S5：非管理員讀單據，看得到明細上彙總子表的「已分配」；子表數量欄位隱藏時，彙總跟著隱藏（不外洩）。</summary>
    [Fact]
    public async Task S5_NonAdmin_SeesLineRollupOfSubLines_HiddenWhenSourceFieldHidden()
    {
        await SetupAsync();
        var doc = await CreateAsync(_admin, 4m);
        var l = await FieldsByLabel(_admin, Line);
        var url = $"{Base}/records/{doc.GetProperty("id").GetInt64()}";
        LineOf(await JsonOf(await _sales.GetAsync(url))).GetProperty("values").GetProperty(l["已分配"]).GetDecimal().Should().Be(4m);

        var a = await FieldsByLabel(_admin, Alloc);
        var qtyId = (await JsonOf(await _admin.GetAsync($"{Base}/modules/{Alloc}"))).GetProperty("blocks").EnumerateArray()
            .SelectMany(b => b.GetProperty("fields").EnumerateArray()).Single(f => f.GetProperty("key").GetString() == a["數量"]).GetProperty("id").GetInt64();
        var hide = await _admin.PutAsJsonAsync($"{Base}/modules/{Alloc}/permissions", new
        {
            groups = Array.Empty<object>(), users = Array.Empty<object>(),
            fields = new[] { new { fieldId = qtyId, groupId = DashboardTestKit.GroupId(_app, "sales"), access = "hidden" } },
            options = Array.Empty<object>()
        });
        hide.StatusCode.Should().Be(HttpStatusCode.OK, await Body(hide));
        var values = LineOf(await JsonOf(await _sales.GetAsync(url))).GetProperty("values");
        values.TryGetProperty(l["已分配"], out var v).Should().BeFalse($"子表數量隱藏時彙總不能露出：{v}");
        values.TryGetProperty(l["分配兩倍"], out _).Should().BeFalse("引用隱藏彙總的公式一併隱藏");
    }
}
