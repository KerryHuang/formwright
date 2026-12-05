using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>s2g4 審查 R2：佔用的 amount、altRatio 公式和 set[].formula 一樣受隱藏來源保護（建立時與事後隱藏）。</summary>
public sealed partial class AllocationCoreTests
{
    [Fact]
    public async Task R2_HideFieldUsedByClaimAmount_Rejected()
    {
        await SetupAsync();
        var group = await GroupWithViewerAsync();
        var res = await PutGrantAsync(Doc, group, "all", "數量");
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, "佔用量公式讀這個欄位，隱藏後會被搬到看得到的佔用帳");
        (await Body(res)).Should().Contain("tal-");
    }

    [Fact]
    public async Task R2_CreateClaim_AmountFromHiddenField_Rejected()
    {
        await SetupAsync();
        var body = JsonNode.Parse(await (await _admin.GetAsync($"{Base}/events/tal-hold-now")).Content.ReadAsStringAsync())!.AsObject();
        foreach (var key in new[] { "tal-claim", "tal-hold-now", "tal-hold2-now" })
            (await _admin.DeleteAsync($"{Base}/events/{key}")).IsSuccessStatusCode.Should().BeTrue();
        body["key"] = "tal-copy";
        var ok = await _admin.PostAsJsonAsync($"{Base}/events", body);
        ok.StatusCode.Should().Be(HttpStatusCode.Created, await Body(ok));
        (await _admin.DeleteAsync($"{Base}/events/tal-copy")).IsSuccessStatusCode.Should().BeTrue();

        var group = await GroupWithViewerAsync();
        await GrantAsync(Doc, group, "all", "數量");
        var res = await _admin.PostAsJsonAsync($"{Base}/events", body);
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await Body(res));
        (await Body(res)).Should().Contain("amount");
    }

    [Fact]
    public async Task R2_ImportPackage_ClaimAmountFromHiddenField_Rejected()
    {
        var top = Package.IndexOf("\"groups\": []", StringComparison.Ordinal);
        var json = (Package[..top] + "\"groups\": [ { \"code\": \"lead\", \"name\": { \"zh-TW\": \"測試主管\" } } ]" + Package[(top + "\"groups\": []".Length)..])
            .Replace("\"workflows\":", "\"fieldAccess\": [ { \"field\": \"a-doc.qty\", \"group\": \"lead\", \"access\": \"hidden\" } ],\n  \"workflows\":");
        json.Should().Contain("fieldAccess").And.Contain("lead");
        var res = await _admin.PostAsync($"{Apps}/packages/import", new System.Net.Http.StringContent(json, System.Text.Encoding.UTF8, "application/json"));
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain("a-doc.qty").And.Contain("佔用");
    }
}
