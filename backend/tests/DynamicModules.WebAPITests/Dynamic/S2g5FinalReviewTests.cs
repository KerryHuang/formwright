using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.InventoryRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>s2g5 最終審查必修（F契2、F契3 等 HTTP 入口的契約）。資料虛構。</summary>
public sealed class S2g5FinalReviewTests : IDisposable
{
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public S2g5FinalReviewTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    /// <summary>F契3：分錄 HTTP 入口送 balance.suggest.fill: [null] 回驗證錯誤（400），不是例外。</summary>
    [Fact]
    public async Task FC3_LedgerSave_SuggestFillNullElement_ValidationError()
    {
        var rig = await OpenAsync(_admin);
        var module = rig.Key("move");
        var current = JsonNode.Parse(await (await _admin.GetAsync($"{Base}/modules/{module}/ledger")).Content.ReadAsStringAsync())!.AsObject();
        var body = (JsonObject)current.DeepClone();
        body["balance"]!["suggest"]!["fill"] = new JsonArray((JsonNode?)null);
        var res = await _admin.PutAsJsonAsync($"{Base}/modules/{module}/ledger", body);
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await res.Content.ReadAsStringAsync());
    }

    /// <summary>F契2：設計器明確送 "onEnter": null、"subLines": null 是變更（清掉），依 D-130 回 400，原值保留。</summary>
    [Fact]
    public async Task FC2_DesignerSave_ExplicitNullOnEnterOrSubLines_Rejected_Kept()
    {
        await OpenAsync(_admin);
        var check = (await JsonOf(await _admin.GetAsync($"{Base}/checks"))).EnumerateArray()
            .First(c => c.GetProperty("definition").TryGetProperty("onEnter", out var e) && e.ValueKind == System.Text.Json.JsonValueKind.Object);
        var key = check.GetProperty("key").GetString()!;
        var original = check.GetProperty("definition").GetProperty("onEnter").GetRawText();
        var body = JsonNode.Parse(check.GetRawText())!.AsObject();
        body.Remove("notices");
        body["definition"]!["onEnter"] = null;
        var res = await _admin.PutAsJsonAsync($"{Base}/checks/{key}", body);
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await res.Content.ReadAsStringAsync());
        (await JsonOf(await _admin.GetAsync($"{Base}/checks/{key}"))).GetProperty("definition").GetProperty("onEnter").GetRawText().Should().Be(original);

        var conversion = (await JsonOf(await _admin.GetAsync($"{Base}/conversions"))).EnumerateArray()
            .First(c => c.GetProperty("definition").TryGetProperty("lines", out var l) && l.ValueKind == System.Text.Json.JsonValueKind.Object
                && l.TryGetProperty("subLines", out var sl) && sl.ValueKind == System.Text.Json.JsonValueKind.Object);
        var ckey = conversion.GetProperty("key").GetString()!;
        var subLines = conversion.GetProperty("definition").GetProperty("lines").GetProperty("subLines").GetRawText();
        var conv = JsonNode.Parse(conversion.GetRawText())!.AsObject();
        conv.Remove("id");
        conv["definition"]!["lines"]!["subLines"] = null;
        var cres = await _admin.PutAsJsonAsync($"{Base}/conversions/{ckey}", conv);
        cres.StatusCode.Should().Be(HttpStatusCode.BadRequest, await cres.Content.ReadAsStringAsync());
        (await JsonOf(await _admin.GetAsync($"{Base}/conversions/{ckey}"))).GetProperty("definition").GetProperty("lines").GetProperty("subLines").GetRawText()
            .Should().Be(subLines);
    }

    /// <summary>
    /// 複審 G3：路徑上有大小寫不分的重複鍵（葉層或中間層、null 在前或在後）時，偵測與 MVC 繫結可能取到不同的值，一律回 400，原值保留。
    /// </summary>
    [Theory]
    [InlineData("leaf")]
    [InlineData("leafNullFirst")]
    [InlineData("middle")]
    public async Task G3_DesignerSave_DuplicateKeysOnPath_Rejected_Kept(string where)
    {
        await OpenAsync(_admin);
        var check = (await JsonOf(await _admin.GetAsync($"{Base}/checks"))).EnumerateArray()
            .First(c => c.GetProperty("definition").TryGetProperty("onEnter", out var e) && e.ValueKind == System.Text.Json.JsonValueKind.Object);
        var key = check.GetProperty("key").GetString()!;
        var original = check.GetProperty("definition").GetProperty("onEnter").GetRawText();
        var body = JsonNode.Parse(check.GetRawText())!.AsObject();
        body.Remove("notices");
        var def = body["definition"]!.AsObject();
        var res = await PutRawAsync($"{Base}/checks/{key}", Dup(body, "definition", def, "onEnter", where));
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await res.Content.ReadAsStringAsync());
        (await JsonOf(await _admin.GetAsync($"{Base}/checks/{key}"))).GetProperty("definition").GetProperty("onEnter").GetRawText().Should().Be(original);

        var conversion = (await JsonOf(await _admin.GetAsync($"{Base}/conversions"))).EnumerateArray()
            .First(c => c.GetProperty("definition").TryGetProperty("lines", out var l) && l.ValueKind == System.Text.Json.JsonValueKind.Object
                && l.TryGetProperty("subLines", out var sl) && sl.ValueKind == System.Text.Json.JsonValueKind.Object);
        var ckey = conversion.GetProperty("key").GetString()!;
        var subLines = conversion.GetProperty("definition").GetProperty("lines").GetProperty("subLines").GetRawText();
        var conv = JsonNode.Parse(conversion.GetRawText())!.AsObject();
        conv.Remove("id");
        var cdef = conv["definition"]!.AsObject();
        var lines = cdef["lines"]!.AsObject();
        var cdefRaw = Dup(cdef, "lines", lines, "subLines", where);
        var cres = await PutRawAsync($"{Base}/conversions/{ckey}", Replace(conv, "definition", cdefRaw));
        cres.StatusCode.Should().Be(HttpStatusCode.BadRequest, await cres.Content.ReadAsStringAsync());
        (await JsonOf(await _admin.GetAsync($"{Base}/conversions/{ckey}"))).GetProperty("definition").GetProperty("lines").GetProperty("subLines").GetRawText()
            .Should().Be(subLines);
    }

    /// <summary>
    /// 複審 H2：MVC 接受 UTF-16 本文（轉成 UTF-8 再繫結），重讀本文也要依 Content-Type 的 charset 解碼：
    /// UTF-16 的重複鍵（同值）與明確 null 一樣回 400、原值保留；沒有重複也沒清掉的 UTF-16 本文照常成功（對照組）。
    /// </summary>
    [Theory]
    [InlineData("duplicateSame", HttpStatusCode.BadRequest)]
    [InlineData("explicitNull", HttpStatusCode.BadRequest)]
    [InlineData("unchanged", HttpStatusCode.OK)]
    public async Task H2_DesignerSave_Utf16Body_SameVerdictAsUtf8(string kind, HttpStatusCode expected)
    {
        await OpenAsync(_admin);
        var check = (await JsonOf(await _admin.GetAsync($"{Base}/checks"))).EnumerateArray()
            .First(c => c.GetProperty("definition").TryGetProperty("onEnter", out var e) && e.ValueKind == System.Text.Json.JsonValueKind.Object);
        var key = check.GetProperty("key").GetString()!;
        var original = check.GetProperty("definition").GetProperty("onEnter").GetRawText();
        var body = JsonNode.Parse(check.GetRawText())!.AsObject();
        body.Remove("notices");
        var def = body["definition"]!.AsObject();
        var json = kind switch
        {
            "duplicateSame" => Replace(body, "definition", def.ToJsonString()[..^1] + $",\"OnEnter\":{original}}}"),
            "explicitNull" => Replace(body, "definition", Nulled(def, "onEnter")),
            _ => body.ToJsonString(),
        };
        var res = await PutUtf16Async($"{Base}/checks/{key}", json);
        res.StatusCode.Should().Be(expected, await res.Content.ReadAsStringAsync());
        (await JsonOf(await _admin.GetAsync($"{Base}/checks/{key}"))).GetProperty("definition").GetProperty("onEnter").GetRawText().Should().Be(original);

        var conversion = (await JsonOf(await _admin.GetAsync($"{Base}/conversions"))).EnumerateArray()
            .First(c => c.GetProperty("definition").TryGetProperty("lines", out var l) && l.ValueKind == System.Text.Json.JsonValueKind.Object
                && l.TryGetProperty("subLines", out var sl) && sl.ValueKind == System.Text.Json.JsonValueKind.Object);
        var ckey = conversion.GetProperty("key").GetString()!;
        var subLines = conversion.GetProperty("definition").GetProperty("lines").GetProperty("subLines").GetRawText();
        var conv = JsonNode.Parse(conversion.GetRawText())!.AsObject();
        conv.Remove("id");
        var cdef = conv["definition"]!.AsObject();
        var lines = cdef["lines"]!.AsObject();
        var cjson = kind switch
        {
            "duplicateSame" => Replace(conv, "definition", Replace(cdef, "lines", lines.ToJsonString()[..^1] + $",\"SubLines\":{subLines}}}")),
            "explicitNull" => Replace(conv, "definition", Replace(cdef, "lines", Nulled(lines, "subLines"))),
            _ => conv.ToJsonString(),
        };
        var cres = await PutUtf16Async($"{Base}/conversions/{ckey}", cjson);
        cres.StatusCode.Should().Be(expected, await cres.Content.ReadAsStringAsync());
        (await JsonOf(await _admin.GetAsync($"{Base}/conversions/{ckey}"))).GetProperty("definition").GetProperty("lines").GetProperty("subLines").GetRawText()
            .Should().Be(subLines);
    }

    private static string Nulled(JsonObject o, string key)
    {
        var copy = (JsonObject)o.DeepClone();
        copy[key] = null;
        return copy.ToJsonString();
    }

    private Task<HttpResponseMessage> PutUtf16Async(string url, string json)
    {
        var content = new ByteArrayContent(System.Text.Encoding.Unicode.GetBytes(json));
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json") { CharSet = "utf-16" };
        return _admin.PutAsync(url, content);
    }

    private Task<HttpResponseMessage> PutRawAsync(string url, string json) =>
        _admin.PutAsync(url, new StringContent(json, System.Text.Encoding.UTF8, "application/json"));

    /// <summary>把 parent[childKey] 換成原文 raw（JSON 字串），其餘照序列化。</summary>
    private static string Replace(JsonObject parent, string childKey, string raw)
    {
        var copy = (JsonObject)parent.DeepClone();
        copy[childKey] = "__RAW__";
        return copy.ToJsonString().Replace("\"__RAW__\"", raw);
    }

    /// <summary>
    /// 造出 parent 內含重複鍵的 JSON：leaf＝child 內先原值、後大寫開頭的 leafKey: null；leafNullFirst＝先 null 後原值；
    /// middle＝parent 內先原 child、後大寫開頭的 childKey（裡面 leafKey 是 null）。
    /// </summary>
    private static string Dup(JsonObject parent, string childKey, JsonObject child, string leafKey, string where)
    {
        static string Upper(string k) => char.ToUpperInvariant(k[0]) + k[1..];
        var nulled = (JsonObject)child.DeepClone();
        nulled[leafKey] = null;
        var childRaw = where switch
        {
            "leaf" => child.ToJsonString()[..^1] + $",\"{Upper(leafKey)}\":null}}",
            "leafNullFirst" => $"{{\"{Upper(leafKey)}\":null," + child.ToJsonString()[1..],
            _ => child.ToJsonString(),
        };
        var parentRaw = Replace(parent, childKey, childRaw);
        return where == "middle" ? parentRaw[..^1] + $",\"{Upper(childKey)}\":{nulled.ToJsonString()}}}" : parentRaw;
    }
}
