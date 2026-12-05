using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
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

    // ---- 複審 R2：停用中的公式改成引用隱藏欄位、再啟用 ----

    private async Task<long> AddDocFieldAsync(string label, string type, object config)
    {
        var blockId = (await JsonOf(await _admin.GetAsync($"{Base}/modules/{Doc}"))).GetProperty("blocks")[0].GetProperty("id").GetInt64();
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{Doc}/fields", new { blockId, type, label = new Dictionary<string, string> { ["zh-TW"] = label }, config });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await Body(res));
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    private async Task<HttpResponseMessage> SetFormulaAsync(long fieldId, string formula)
    {
        var f = await FieldAsync(Doc, "公式F");
        return await _admin.PutAsJsonAsync($"{Base}/fields/{fieldId}", new
        {
            type = "formula", label = new Dictionary<string, string> { ["zh-TW"] = "公式F" },
            config = new { formula, resultType = "number", scale = 0 }, blockId = f.GetProperty("blockId").GetInt64()
        });
    }

    /// <summary>建 H（隱藏）、F＝常數、新增 claim 的 amount 引用 F、停用 F。回 (F, H)。</summary>
    private async Task<(long F, long H)> InactiveFormulaUsedByAmountAsync()
    {
        await SetupAsync();
        var h = await AddDocFieldAsync("機密數", "decimal", new { scale = 0 });
        var group = await GroupWithViewerAsync();
        await GrantAsync(Doc, group, "all", "機密數");
        var f = await AddDocFieldAsync("公式F", "formula", new { formula = "5", resultType = "number", scale = 0 });

        var body = JsonNode.Parse(await (await _admin.GetAsync($"{Base}/events/tal-hold-now")).Content.ReadAsStringAsync())!.AsObject();
        body["key"] = "tal-by-formula";
        body["definition"]!["effects"]![0]!["amount"]!["expr"] = $"{{{f}}}";
        var created = await _admin.PostAsJsonAsync($"{Base}/events", body);
        created.StatusCode.Should().Be(HttpStatusCode.Created, await Body(created));

        (await _admin.PutAsJsonAsync($"{Base}/fields/{f}/status", new { status = "inactive" })).StatusCode.Should().Be(HttpStatusCode.OK);
        return (f, h);
    }

    [Fact]
    public async Task R2_InactiveFormula_ChangedToReadHiddenField_Rejected()
    {
        var (f, h) = await InactiveFormulaUsedByAmountAsync();
        var res = await SetFormulaAsync(f, $"{{{h}}}");
        res.IsSuccessStatusCode.Should().BeFalse("停用中的公式改成讀隱藏欄位，啟用後佔用量會帶出隱藏值：" + await Body(res));
        (await Body(res)).Should().Contain("tal-by-formula");
    }

    [Fact]
    public async Task R2_InactiveFormula_HiddenSourceViaDb_ReactivateRejected()
    {
        var (f, h) = await InactiveFormulaUsedByAmountAsync();
        // 繞過修改守衛（直接改庫，模擬舊資料）：啟用時也要重驗
        await using (var scope = _app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            var field = await db.Set<Field>().SingleAsync(x => x.Id == f);
            field.Config = field.Config with { Formula = $"{{{h}}}" };
            await db.SaveChangesAsync();
        }
        var res = await _admin.PutAsJsonAsync($"{Base}/fields/{f}/status", new { status = "active" });
        res.IsSuccessStatusCode.Should().BeFalse(await Body(res));
        (await Body(res)).Should().Contain("tal-by-formula");
        (await FieldAsync(Doc, "公式F")).GetProperty("status").GetString().Should().BeEquivalentTo("inactive");
    }
}
