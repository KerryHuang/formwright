using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s2g4 審查 R1：可用量 API（單點與報表）套用帳的資料範圍、欄位遮罩與維度參照記錄的讀取權，fail closed。
/// </summary>
public sealed partial class AllocationCoreTests
{
    private const string Viewer = "sales01";

    private async Task<long> GroupWithViewerAsync()
    {
        var res = await _admin.PostAsJsonAsync($"{Base}/admin/groups", new { name = "可用量檢視", locale = "zh-TW" });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        var id = (await JsonOf(res)).GetProperty("id").GetInt64();
        (await _admin.PutAsJsonAsync($"{Base}/admin/groups/{id}/members", new { userIds = new[] { Viewer } })).EnsureSuccessStatusCode();
        return id;
    }

    private async Task GrantAsync(string module, long group, string scope = "all", params string[] hiddenLabels)
    {
        var res = await PutGrantAsync(module, group, scope, hiddenLabels);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    private async Task<HttpResponseMessage> PutGrantAsync(string module, long group, string scope, params string[] hiddenLabels)
    {
        var keys = await FieldsByLabel(_admin, module);
        var schema = await JsonOf(await _admin.GetAsync($"{Base}/modules/{module}"));
        var ids = schema.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .ToDictionary(f => f.GetProperty("key").GetString()!, f => f.GetProperty("id").GetInt64());
        return await _admin.PutAsJsonAsync($"{Base}/modules/{module}/permissions", new
        {
            groups = new[] { new { groupId = group, privileges = new { read = true, add = false, edit = false, delete = false, printExport = false, pricing = false, approve = false }, scope } },
            users = Array.Empty<object>(),
            fields = hiddenLabels.Select(l => (object)new { fieldId = ids[keys[l]], groupId = group, access = "hidden" }).ToArray(),
            options = Array.Empty<object>()
        });
    }

    private Task<HttpResponseMessage> ViewerAvailableAsync(long thing) => _app.AsUser(Viewer).GetAsync($"{Base}/allocations/{Hold}/available?dims={thing}");
    private Task<HttpResponseMessage> ViewerReportAsync() => _app.AsUser(Viewer).GetAsync($"{Base}/allocations/{Hold}/availability");

    [Fact]
    public async Task R1_FullScopeAndVisibleFields_Ok_DimTitleNeedsReadOnTarget()
    {
        var thing = await SetupAsync();
        var group = await GroupWithViewerAsync();
        await GrantAsync(Stock, group);
        await GrantAsync(Hold, group);
        await GrantAsync(Hold2, group);

        var single = await ViewerAvailableAsync(thing);
        single.StatusCode.Should().Be(HttpStatusCode.Forbidden, "看不到物件主檔，不能查它的可用量");

        var report = await ViewerReportAsync();
        report.StatusCode.Should().Be(HttpStatusCode.OK, await Body(report));
        var row = (await JsonOf(report)).GetProperty("rows").EnumerateArray().Single();
        row.GetProperty("available").GetDecimal().Should().Be(10m);
        var dim = row.GetProperty("dims")[0];
        dim.GetProperty("id").GetInt64().Should().Be(thing);
        (dim.TryGetProperty("title", out var title) ? title.ValueKind : JsonValueKind.Null).Should().Be(JsonValueKind.Null, "沒有物件主檔的讀取權，不給標題");
        (await Body(report)).Should().NotContain("測試物件");

        await GrantAsync(Thing, group);
        (await ViewerAvailableAsync(thing)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await JsonOf(await ViewerReportAsync())).GetProperty("rows")[0].GetProperty("dims")[0].GetProperty("title").GetString().Should().Be("測試物件");
    }

    /// <summary>#251：單點可用量帶維度記錄標題；沒有讀取權或不在資料範圍照舊 403，不洩漏名稱。</summary>
    [Theory]
    [InlineData("all")]
    [InlineData("own")]
    [InlineData("unreadable")]
    public async Task T251_SingleAvailable_DimTitleOnlyForReadableRecord(string thingAccess)
    {
        var thing = await SetupAsync();
        var group = await GroupWithViewerAsync();
        foreach (var m in new[] { Stock, Hold, Hold2 }) await GrantAsync(m, group);
        if (thingAccess != "unreadable") await GrantAsync(Thing, group, thingAccess);

        var res = await ViewerAvailableAsync(thing);

        var body = await Body(res);
        if (thingAccess == "all")
        {
            res.StatusCode.Should().Be(HttpStatusCode.OK, body);
            var dim = (await JsonOf(res)).GetProperty("dims").EnumerateArray().Single();
            (dim.GetProperty("id").GetInt64(), dim.GetProperty("title").GetString()).Should().Be((thing, "測試物件"));
        }
        else
        {
            res.StatusCode.Should().Be(HttpStatusCode.Forbidden, body);
            body.Should().NotContain("測試物件");
        }
    }

    /// <summary>物件加「單位」參照（單位主檔），餘額定義宣告單位欄位（審查 R1b）。</summary>
    private static string UnitPackage() => Package
        .Replace("{ \"code\": \"paused\", \"type\": \"boolean\", \"label\": { \"zh-TW\": \"暫停\" }, \"config\": {} } ] } ] },",
            "{ \"code\": \"paused\", \"type\": \"boolean\", \"label\": { \"zh-TW\": \"暫停\" }, \"config\": {} },"
            + " { \"code\": \"unit\", \"type\": \"reference\", \"label\": { \"zh-TW\": \"單位\" }, \"config\": { \"refTarget\": { \"kind\": \"module\", \"key\": \"a-unit\" } } } ] } ] },"
            + " { \"code\": \"a-unit\", \"key\": \"tal-unit\", \"name\": { \"zh-TW\": \"單位\" }, \"kind\": \"standalone\", \"titleField\": \"name\","
            + " \"blocks\": [ { \"code\": \"main\", \"label\": { \"zh-TW\": \"基本\" }, \"fields\": ["
            + " { \"code\": \"name\", \"type\": \"text\", \"label\": { \"zh-TW\": \"名稱\" }, \"config\": { \"required\": true } } ] } ] },")
        .Replace("\"balance\": { \"qty\": \"a-stock.qty\", \"dims\": [\"a-stock.thing\"],",
            "\"balance\": { \"qty\": \"a-stock.qty\", \"dims\": [\"a-stock.thing\"], \"unit\": \"a-thing.unit\",");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task R1b_UnitFieldHiddenOnDimRecord_NoUnitName(bool hidden)
    {
        UnitPackage().Should().Contain("a-thing.unit").And.Contain("tal-unit");
        await SetupAsync(UnitPackage());
        var box = await CreateAsync("tal-unit", ("名稱", "箱子"));
        var thing = await CreateAsync(Thing, ("名稱", "有單位的物件"), ("單位", box));
        await CreateAsync(Stock, ("物件", thing), ("數量", 5), ("說明", "期初"));
        var group = await GroupWithViewerAsync();
        await GrantAsync(Thing, group, "all", hidden ? ["單位"] : []);
        await GrantAsync("tal-unit", group);
        foreach (var m in new[] { Stock, Hold, Hold2 }) await GrantAsync(m, group);

        var single = await ViewerAvailableAsync(thing);
        single.StatusCode.Should().Be(HttpStatusCode.OK, await Body(single));
        var report = await ViewerReportAsync();
        report.StatusCode.Should().Be(HttpStatusCode.OK, await Body(report));
        var unit = (await JsonOf(single)).TryGetProperty("unit", out var u) ? u.GetString() : null;
        var row = (await JsonOf(report)).GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("dims")[0].GetProperty("id").GetInt64() == thing);
        var rowUnit = row.TryGetProperty("unit", out var ru) ? ru.GetString() : null;
        if (hidden)
        {
            unit.Should().BeNull("物件上的單位欄位被隱藏");
            rowUnit.Should().BeNull();
            (await Body(report)).Should().NotContain("箱子");
        }
        else
        {
            unit.Should().Be("箱子");
            rowUnit.Should().Be("箱子");
        }
    }

    /// <summary>
    /// 二次複審 F3：合計是否同單位以單位記錄身分判斷，不看遮罩後的名稱；有單位卻看不到名稱就無法證明相同，不合計（保守），
    /// 也不從合計推出隱藏的單位是否相同。
    /// </summary>
    [Theory]
    [InlineData("same-visible", false)]
    [InlineData("mixed-visible", true)]
    [InlineData("mixed-hidden", true)]
    [InlineData("same-hidden", true)]
    public async Task F3_ReportTotals_UnitIdentityNotMaskedName(string scenario, bool noTotals)
    {
        var a = await SetupAsync(UnitPackage());   // 期初 10
        var bottle = await CreateAsync("tal-unit", ("名稱", "瓶"));
        var kilo = await CreateAsync("tal-unit", ("名稱", "公斤"));
        var keys = await FieldsByLabel(_admin, Thing);
        var current = await JsonOf(await _admin.GetAsync($"{Base}/records/{a}"));
        var set = await _admin.PutAsJsonAsync($"{Base}/records/{a}", new
        {
            values = new Dictionary<string, object?> { [keys["單位"]] = bottle }, rowVersion = current.GetProperty("rowVersion").GetString()
        });
        set.StatusCode.Should().Be(HttpStatusCode.OK, await Body(set));
        var b = await CreateAsync(Thing, ("名稱", "物件乙"), ("單位", scenario.StartsWith("mixed") ? kilo : bottle));
        await CreateAsync(Stock, ("物件", b), ("數量", 5), ("說明", "期初"));
        var group = await GroupWithViewerAsync();
        await GrantAsync(Thing, group, "all", scenario.EndsWith("hidden") ? ["單位"] : []);
        await GrantAsync("tal-unit", group);
        foreach (var m in new[] { Stock, Hold, Hold2 }) await GrantAsync(m, group);

        var res = await ViewerReportAsync();
        var body = await Body(res);
        res.StatusCode.Should().Be(HttpStatusCode.OK, body);
        var totals = (await JsonOf(res)).GetProperty("totals");
        JsonValueKind Kind(string key) => totals.TryGetProperty(key, out var v) ? v.ValueKind : JsonValueKind.Null;
        totals.GetProperty("mixedUnits").GetBoolean().Should().Be(noTotals, scenario);
        if (noTotals)
            foreach (var key in new[] { "onHand", "excluded", "allocated", "available", "unit" })
                Kind(key).Should().Be(JsonValueKind.Null, $"{scenario} 不合計 {key}");
        else
            (totals.GetProperty("onHand").GetDecimal(), totals.GetProperty("unit").GetString()).Should().Be((15m, "瓶"));
        if (scenario.EndsWith("hidden")) body.Should().NotContain("公斤").And.NotContain("\"瓶\"");
    }

    /// <summary>二次複審 F3：沒宣告單位欄位的通用帳照常合計、不帶單位。</summary>
    [Fact]
    public async Task F3_ReportTotals_LedgerWithoutUnitField_SumsWithoutUnit()
    {
        await SetupAsync();   // 期初 10
        var b = await CreateAsync(Thing, ("名稱", "物件乙"));
        await CreateAsync(Stock, ("物件", b), ("數量", 5), ("說明", "期初"));
        var group = await GroupWithViewerAsync();
        foreach (var m in new[] { Thing, Stock, Hold, Hold2 }) await GrantAsync(m, group);

        var res = await ViewerReportAsync();
        res.StatusCode.Should().Be(HttpStatusCode.OK, await Body(res));
        var totals = (await JsonOf(res)).GetProperty("totals");
        (totals.GetProperty("mixedUnits").GetBoolean(), totals.GetProperty("onHand").GetDecimal()).Should().Be((false, 15m));
        (totals.TryGetProperty("unit", out var u) ? u.ValueKind : JsonValueKind.Null).Should().Be(JsonValueKind.Null);
    }

    [Theory]
    [InlineData("stock-own")]
    [InlineData("hold-own")]
    [InlineData("stock-qty-hidden")]
    [InlineData("hold-dim-hidden")]
    [InlineData("hold2-unreadable")]
    [InlineData("hold2-own")]
    [InlineData("hold2-qty-hidden")]
    public async Task R1_RestrictedScopeOrHiddenField_Forbidden_NoNumbers(string restriction)
    {
        var thing = await SetupAsync();
        var group = await GroupWithViewerAsync();
        await GrantAsync(Thing, group);
        await GrantAsync(Stock, group, restriction == "stock-own" ? "own" : "all", restriction == "stock-qty-hidden" ? ["數量"] : []);
        await GrantAsync(Hold, group, restriction == "hold-own" ? "own" : "all", restriction == "hold-dim-hidden" ? ["物件"] : []);
        // 第二本佔用帳也參與加總（審查 N1）：不能讀、範圍不是全部、數量被隱藏都要 403
        if (restriction != "hold2-unreadable")
            await GrantAsync(Hold2, group, restriction == "hold2-own" ? "own" : "all", restriction == "hold2-qty-hidden" ? ["數量"] : []);

        foreach (var res in new[] { await ViewerAvailableAsync(thing), await ViewerReportAsync() })
        {
            var body = await Body(res);
            res.StatusCode.Should().Be(HttpStatusCode.Forbidden, body);
            body.Should().Contain("AvailabilityRestricted").And.NotContain("\"available\"");
        }
    }
}
