using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>s2g4 審查 R5：HTTP 呼叫端不能自稱積木包寫入來清掉餘額與佔用定義（套件來源只走內部 request）。</summary>
public sealed partial class AllocationCoreTests
{
    [Theory]
    [InlineData(Stock, "balance")]
    [InlineData(Hold, "allocation")]
    public async Task R5_DesignerSave_FromPackageInBody_Ignored_DefinitionKept(string module, string part)
    {
        await SetupAsync();
        var current = JsonNode.Parse(await (await _admin.GetAsync($"{Base}/modules/{module}/ledger")).Content.ReadAsStringAsync())!.AsObject();
        current[part].Should().NotBeNull();
        var body = new JsonObject
        {
            ["reversalFieldId"] = current["reversalFieldId"]!.DeepClone(), ["negate"] = current["negate"]!.DeepClone(),
            ["swap"] = current["swap"]!.DeepClone(), ["confirmFreeze"] = false, ["fromPackage"] = true
        };
        var res = await _admin.PutAsJsonAsync($"{Base}/modules/{module}/ledger", body);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await Body(res));
        var after = JsonNode.Parse(await (await _admin.GetAsync($"{Base}/modules/{module}/ledger")).Content.ReadAsStringAsync())!.AsObject();
        after[part].Should().NotBeNull("設計器存檔不能清掉 " + part);
        after[part]!.ToJsonString().Should().Be(current[part]!.ToJsonString());
    }
}
