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
}
