using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using T = DynamicModules.WebAPITests.Dynamic.AppTestPackagesTolerance;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 逐列容許比例（s2f 設計 §8，驗收 T-F21～T-F23、T-F26、T-F27a 的欄位部分）：toleranceField、defaultChain 的宣告、驗證、依賴保護、範圍守衛，
/// 帶值求值，與轉換、履約守衛讀逐列比例。
/// </summary>
public class LineToleranceTests : PartnerEventTestKit
{
    private async Task SetupAsync(decimal? conversionPercent = 0, bool outChain = false)
    {
        await ImportOkAsync(T.OwnerPackage());
        await ImportOkAsync(T.PartnerPackage(conversionPercent, outChain));
        await OpenAsync(T.Owner);
        await OpenAsync(T.Partner);
        await SetIntegrationAsync(T.Partner, T.Integration, true);
        Grant(T.Party, T.Thing, T.Doc, T.Line, T.Out, T.OutLine);
    }

    private async Task<long> FieldIdAsync(string module, string label) => long.Parse((await FieldsByLabel(Admin, module))[label][2..]);

    private async Task<HttpResponseMessage> AddFieldAsync(string module, string type, object config)
    {
        var block = (await JsonOf(await Admin.GetAsync($"{Base}/modules/{module}"))).GetProperty("blocks")[0].GetProperty("id").GetInt64();
        return await Admin.PostAsJsonAsync($"{Base}/modules/{module}/fields", new
        {
            blockId = block, type, label = new Dictionary<string, string> { ["zh-TW"] = "新欄" }, config,
        });
    }

    private static async Task<string> BadAsync(HttpResponseMessage res)
    {
        var body = SalesRig.Text(await res.Content.ReadAsStringAsync());
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        return body;
    }

    // ---- Task 11：宣告、驗證、依賴保護、範圍守衛 ----

    [Fact]
    public async Task ToleranceField_NotPercent_400()   // T-F26a 第 1 步
    {
        await SetupAsync();
        var body = await BadAsync(await AddFieldAsync(T.Line, "decimal", new { scale = 3, toleranceFieldId = await FieldIdAsync(T.Line, "qty") }));
        body.Should().Contain("容許比例欄位必須是同一個模組的百分比欄位");
        var ok = await AddFieldAsync(T.Line, "decimal", new { scale = 3, toleranceFieldId = await FieldIdAsync(T.Line, "pct") });
        ok.StatusCode.Should().Be(HttpStatusCode.Created, await ok.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ToleranceField_OtherModule_400()
    {
        await SetupAsync();
        var body = await BadAsync(await AddFieldAsync(T.Line, "decimal", new { scale = 3, toleranceFieldId = await FieldIdAsync(T.Party, "pct") }));
        body.Should().Contain("容許比例欄位必須是同一個模組的百分比欄位");
    }

    private static object Link(long refFieldId, long fieldId, bool parent = false) => new { refFieldId, parent, fieldId };

    [Fact]
    public async Task DefaultChain_ParentOnHeaderModule_400()   // T-F26a 第 2 步
    {
        await SetupAsync();
        var body = await BadAsync(await AddFieldAsync(T.Doc, "percent",
            new { scale = 2, defaultChain = new[] { Link(await FieldIdAsync(T.Doc, "party"), await FieldIdAsync(T.Party, "pct"), parent: true) } }));
        body.Should().Contain("「$parent」只能用在明細模組");
    }

    [Fact]
    public async Task DefaultChain_TypeMismatch_400()   // T-F26a 第 3 步
    {
        await SetupAsync();
        var body = await BadAsync(await AddFieldAsync(T.Line, "percent",
            new { scale = 2, defaultChain = new[] { Link(await FieldIdAsync(T.Line, "thing"), await FieldIdAsync(T.Thing, "name")) } }));
        body.Should().Contain("的型別與本欄位不相容");
    }

    [Fact]
    public async Task DefaultChain_RefNotReference_400()
    {
        await SetupAsync();
        var notRef = await BadAsync(await AddFieldAsync(T.Line, "percent",
            new { scale = 2, defaultChain = new[] { Link(await FieldIdAsync(T.Line, "qty"), await FieldIdAsync(T.Thing, "pct")) } }));
        notRef.Should().Contain("必須是本模組的參照欄位");
        var otherTarget = await BadAsync(await AddFieldAsync(T.Line, "percent",
            new { scale = 2, defaultChain = new[] { Link(await FieldIdAsync(T.Line, "thing"), await FieldIdAsync(T.Party, "pct")) } }));
        otherTarget.Should().Contain("必須屬於參照的目標模組");
        var ok = await AddFieldAsync(T.Line, "percent", new
        {
            scale = 2,
            defaultChain = new[]
            {
                Link(await FieldIdAsync(T.Doc, "party"), await FieldIdAsync(T.Party, "pct"), parent: true),
                Link(await FieldIdAsync(T.Line, "thing"), await FieldIdAsync(T.Thing, "pct")),
            }
        });
        ok.StatusCode.Should().Be(HttpStatusCode.Created, await ok.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task DisableOrDelete_ReferencedField_Blocked()   // T-F26a 第 4 步
    {
        await SetupAsync();
        foreach (var (module, label) in new[] { (T.Line, "pct"), (T.Party, "pct"), (T.Thing, "pct"), (T.Line, "thing") })
        {
            var res = await Admin.PutAsJsonAsync($"{Base}/fields/{await FieldIdAsync(module, label)}/status", new { status = "Inactive" });
            (await BadAsync(res)).Should().Contain("容許比例設定引用", $"{module}.{label}");
        }
        (await Admin.GetStringAsync($"{Base}/fields/{await FieldIdAsync(T.Line, "pct")}/delete-check")).Should().Contain("toleranceField");
        (await Admin.GetStringAsync($"{Base}/fields/{await FieldIdAsync(T.Party, "pct")}/delete-check")).Should().Contain("defaultChain");
    }

    [Fact]
    public async Task Format17_WithToleranceField_Rejected()   // T-F27a
    {
        var json = AppTestPackagesTraceTotal.Swap(T.OwnerPackage(formatVersion: 17),
            """, "defaultChain": [ { "ref": "$parent.party", "field": "party.pct" }, { "ref": "thing", "field": "thing.pct" } ]""", "");
        (await RejectedAsync(json)).Should().Contain("formatVersion 18 才支援 config.toleranceField");
    }

    [Fact]
    public async Task Format17_WithDefaultChain_Rejected()   // T-F27a
    {
        var json = AppTestPackagesTraceTotal.Swap(T.OwnerPackage(formatVersion: 17), """, "toleranceField": "pct" """.TrimEnd(), "");
        (await RejectedAsync(json)).Should().Contain("formatVersion 18 才支援 config.defaultChain");
    }

    private async Task<HttpResponseMessage> PostAsync(string module, Dictionary<string, object?> byLabel, string? child = null,
        Dictionary<string, object?>? line = null)
    {
        var f = await FieldsByLabel(Admin, module);
        var body = new Dictionary<string, object?> { ["values"] = byLabel.ToDictionary(kv => f[kv.Key], kv => kv.Value) };
        if (child is not null && line is not null)
        {
            var cf = await FieldsByLabel(Admin, child);
            body["details"] = new Dictionary<string, object[]> { [child] = [new { values = line.ToDictionary(kv => cf[kv.Key], kv => kv.Value) }] };
        }
        return await Admin.PostAsJsonAsync($"{Base}/modules/{module}/records", body);
    }

    [Fact]
    public async Task TolerancePercent_OutOfRange_400()
    {
        await SetupAsync();
        (await BadAsync(await PostAsync(T.Doc, new() { ["no"] = "D-1" }, T.Line, new() { ["qty"] = 10, ["pct"] = 100.5m })))
            .Should().Contain("必須介於 0 到 100，小數最多兩位");
        (await BadAsync(await PostAsync(T.Party, new() { ["name"] = "甲", ["pct"] = -1 }))).Should().Contain("必須介於 0 到 100");
        (await PostAsync(T.Doc, new() { ["no"] = "D-2" }, T.Line, new() { ["qty"] = 10, ["pct"] = 5.555m })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        foreach (var ok in new[] { 100m, 0m, 5.25m })
        {
            var res = await PostAsync(T.Doc, new() { ["no"] = $"D-{ok}" }, T.Line, new() { ["qty"] = 10, ["pct"] = ok });
            res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        }
        (await PostAsync(T.Thing, new() { ["name"] = "乙", ["pct"] = 100 })).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task Package_RoundTrip_KeepsToleranceAndChain()
    {
        await SetupAsync();
        var exported = JsonNode.Parse(await Admin.GetStringAsync($"{Apps}/{T.Owner}/export"))!;
        var package = exported["package"] ?? exported;
        var line = package["modules"]!.AsArray().Single(m => (string?)m!["code"] == "line")!;
        var fields = line["blocks"]!.AsArray().SelectMany(b => b!["fields"]!.AsArray()).ToDictionary(f => (string)f!["code"]!, f => f!);
        ((string?)fields["qty"]["config"]!["toleranceField"]).Should().Be("pct");
        var chain = fields["pct"]["config"]!["defaultChain"]!.AsArray();
        chain.Select(c => ((string?)c!["ref"], (string?)c!["field"])).Should().Equal(("$parent.party", "party.pct"), ("thing", "thing.pct"));
    }
}
