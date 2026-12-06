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
}
