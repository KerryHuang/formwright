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

    private async Task<JsonObject> EventAsync(string key) =>
        JsonNode.Parse(await (await _admin.GetAsync($"{Base}/events/{key}")).Content.ReadAsStringAsync())!.AsObject();

    /// <summary>s2g4 審查 R6：claim 的結構鍵（keyFieldId、amount、keyFrom、altRatio）沒帶保留、帶不同拒絕；onShort 是政策可改。</summary>
    [Fact]
    public async Task R6_DesignerSave_AllocationKeys_OmittedKept_ChangedRejected_OnShortEditable()
    {
        await SetupAsync();
        var stored = await EventAsync("tal-claim");
        var claim = stored["definition"]!["effects"]![0]!.AsObject();
        var key = claim["keyFieldId"]!.GetValue<long>();
        var amount = claim["amount"]!.ToJsonString();

        var omitted = (JsonObject)stored.DeepClone();
        var fx = omitted["definition"]!["effects"]![0]!.AsObject();
        fx.Remove("keyFieldId");
        fx.Remove("amount");
        fx["onShort"] = "partial";
        omitted["active"] = false;
        var ok = await _admin.PutAsJsonAsync($"{Base}/events/tal-claim", omitted);
        ok.StatusCode.Should().Be(HttpStatusCode.OK, await Body(ok));
        var after = (await EventAsync("tal-claim"))["definition"]!["effects"]![0]!.AsObject();
        after["keyFieldId"]!.GetValue<long>().Should().Be(key);
        after["amount"]!.ToJsonString().Should().Be(amount);
        after["onShort"]!.GetValue<string>().Should().Be("partial", "onShort 是業務政策，設計器可改");

        var changedAmount = (JsonObject)stored.DeepClone();
        var expr = changedAmount["definition"]!["effects"]![0]!["amount"]!["expr"]!.GetValue<string>();
        changedAmount["definition"]!["effects"]![0]!["amount"]!["expr"] = $"({expr}) * 2";
        var rejected = await _admin.PutAsJsonAsync($"{Base}/events/tal-claim", changedAmount);
        rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest, await Body(rejected));

        var changedKey = (JsonObject)stored.DeepClone();
        changedKey["definition"]!["effects"]![0]!["keyFieldId"] = key + 1;
        (await _admin.PutAsJsonAsync($"{Base}/events/tal-claim", changedKey)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await EventAsync("tal-claim"))["definition"]!["effects"]![0]!["amount"]!["expr"]!.GetValue<string>().Should().Be(expr);
    }

    /// <summary>複審 R6：受保護的 claim／release 效果不能靠改效果代碼換成新效果，也不能刪掉。</summary>
    [Fact]
    public async Task R6_DesignerSave_AllocationEffectRenamedOrRemoved_Rejected()
    {
        await SetupAsync();
        var stored = await EventAsync("tal-claim");
        var expr = stored["definition"]!["effects"]![0]!["amount"]!["expr"]!.GetValue<string>();

        var renamedAndChanged = (JsonObject)stored.DeepClone();
        renamedAndChanged["definition"]!["effects"]![0]!["code"] = "claim-two";
        renamedAndChanged["definition"]!["effects"]![0]!["amount"]!["expr"] = $"({expr}) * 2";
        var res = await _admin.PutAsJsonAsync($"{Base}/events/tal-claim", renamedAndChanged);
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, "改代碼不能繞過數量公式的鎖：" + await Body(res));

        var renamed = (JsonObject)stored.DeepClone();
        renamed["definition"]!["effects"]![0]!["code"] = "claim-two";
        (await _admin.PutAsJsonAsync($"{Base}/events/tal-claim", renamed)).StatusCode.Should().Be(HttpStatusCode.BadRequest, "效果代碼是冪等鍵，換掉等於刪舊效果");

        var replaced = (JsonObject)stored.DeepClone();
        var release = replaced["definition"]!["effects"]![0]!.DeepClone().AsObject();
        release["code"] = "let-go";
        release["kind"] = "release";
        release.Remove("onShort");
        replaced["definition"]!["effects"] = new JsonArray(release);
        (await _admin.PutAsJsonAsync($"{Base}/events/tal-claim", replaced)).StatusCode.Should().Be(HttpStatusCode.BadRequest, "刪掉受保護的佔用效果");

        var after = (await EventAsync("tal-claim"))["definition"]!["effects"]!.AsArray();
        after.Should().ContainSingle();
        after[0]!["code"]!.GetValue<string>().Should().Be("claim");
        after[0]!["amount"]!["expr"]!.GetValue<string>().Should().Be(expr);
    }

    /// <summary>
    /// 二次複審 F2：鎖只保護既有佔用／釋放效果的身分與結構；客戶自建的事件保留原效果、追加獨立代碼的效果照一般驗證可存。
    /// 改代碼、刪除仍拒絕，訊息不說「由積木包定義」。
    /// </summary>
    [Fact]
    public async Task F2_CustomClaimEvent_AppendIndependentRelease_Ok_RenameOrDelete_Rejected()
    {
        await SetupAsync();
        var custom = (JsonObject)(await EventAsync("tal-claim")).DeepClone();
        custom["key"] = "my-claim";
        custom["name"] = new JsonObject { ["zh-TW"] = "自建佔用" };
        var made = await _admin.PostAsJsonAsync($"{Base}/events", custom);
        made.StatusCode.Should().BeOneOf([HttpStatusCode.OK, HttpStatusCode.Created], await Body(made));
        var stored = await EventAsync("my-claim");

        var appended = (JsonObject)stored.DeepClone();
        var release = appended["definition"]!["effects"]![0]!.DeepClone().AsObject();
        release["code"] = "my-release";
        release["kind"] = "release";
        release.Remove("onShort");
        release["set"] = new JsonArray();   // 釋放的對應不能寫維度（一般驗證）
        appended["definition"]!["effects"]!.AsArray().Add(release);
        var ok = await _admin.PutAsJsonAsync($"{Base}/events/my-claim", appended);
        ok.StatusCode.Should().Be(HttpStatusCode.OK, "保留原效果、追加獨立代碼的釋放效果：" + await Body(ok));
        (await EventAsync("my-claim"))["definition"]!["effects"]!.AsArray().Select(x => x!["code"]!.GetValue<string>()).Should().Equal("claim", "my-release");

        var current = await EventAsync("my-claim");
        var renamed = (JsonObject)current.DeepClone();
        renamed["definition"]!["effects"]![0]!["code"] = "claim-two";
        var r1 = await _admin.PutAsJsonAsync($"{Base}/events/my-claim", renamed);
        var b1 = await Body(r1);
        r1.StatusCode.Should().Be(HttpStatusCode.BadRequest, "既有佔用效果不能改代碼：" + b1);
        b1.Should().NotContain("積木包", "客戶自建的事件不能說由積木包定義");

        var removed = (JsonObject)current.DeepClone();
        removed["definition"]!["effects"]!.AsArray().RemoveAt(1);
        var r2 = await _admin.PutAsJsonAsync($"{Base}/events/my-claim", removed);
        r2.StatusCode.Should().Be(HttpStatusCode.BadRequest, "既有釋放效果不能刪：" + await Body(r2));
        (await EventAsync("my-claim"))["definition"]!["effects"]!.AsArray().Should().HaveCount(2);
    }
}
