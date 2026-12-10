using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using L = DynamicModules.WebAPITests.Dynamic.AppTestPackagesLookup;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>#277（格式 24）：查表只寫 activeField 時只做啟用過濾；指向本主檔與外部主檔都可以，匯出再匯入形狀不變。</summary>
public sealed class LookupActiveOnlyTests : PartnerEventTestKit
{
    private static string Master()
    {
        var node = L.Node(L.Master(24));
        L.FieldOf(node, "measure", "parentMeasure")["config"]!["lookup"] = JsonNode.Parse("""{ "activeField": "measure.active" }""");
        return node.ToJsonString();
    }

    private static string Doc()
    {
        var node = L.Node(L.DocApp(24));
        L.FieldOf(node, "log", "measure")["config"]!["lookup"] = JsonNode.Parse($$"""{ "activeField": "{{L.MasterId}}/measure.active" }""");
        return node.ToJsonString();
    }

    private static async Task<List<long>> PickableAsync(HttpClient admin, string module)
    {
        var field = (await FieldsByLabel(admin, module))[module == L.Log ? "measure" : "parentMeasure"];
        var light = await JsonOf(await admin.GetAsync($"{Base}/modules/{L.Measure}/records/light?size=100&sourceModule={module}&sourceField={field}"));
        return light.GetProperty("items").EnumerateArray().Select(i => long.Parse(i.GetProperty("key").GetString()!)).ToList();
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient admin, string module, Dictionary<string, object?> byLabel)
    {
        var f = await FieldsByLabel(admin, module);
        return await admin.PostAsJsonAsync($"{Base}/modules/{module}/records",
            new { values = byLabel.ToDictionary(kv => f[kv.Key], kv => kv.Value) });
    }

    private static async Task<long> MeasureAsync(HttpClient admin, string code, bool? active)
    {
        var res = await PostAsync(admin, L.Measure, new() { ["code"] = code, ["name"] = code, ["places"] = 0, ["active"] = active });
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.Created, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("id").GetInt64();
    }

    private static async Task AssertFilteredAsync(HttpClient admin)
    {
        long on = await MeasureAsync(admin, "ON", true), blank = await MeasureAsync(admin, "BLANK", null),
            off = await MeasureAsync(admin, "OFF", false);

        foreach (var module in new[] { L.Log, L.Measure })
            (await PickableAsync(admin, module)).Should().Contain([on, blank], module).And.NotContain(off, module);
        foreach (var (id, status) in new[] { (on, HttpStatusCode.Created), (blank, HttpStatusCode.Created), (off, HttpStatusCode.BadRequest) })
        {
            var res = await PostAsync(admin, L.Log, new() { ["measure"] = id });
            res.StatusCode.Should().Be(status, await res.Content.ReadAsStringAsync());
        }
    }

    private async Task<JsonObject> ExportAsync(string app)
    {
        var res = await Admin.GetAsync($"{Apps}/{app}/export");
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return L.Node(body);
    }

    [Fact]
    public async Task ActiveFieldOnly_FiltersPickerAndWrites_ExportReimportKeepsShape()
    {
        await L.ImportBothAsync(Admin, Master(), Doc());
        var stored = (await JsonOf(await Admin.GetAsync($"{Base}/modules/{L.Log}"))).GetProperty("blocks")[0].GetProperty("fields")
            .EnumerateArray().Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == "measure");
        stored.GetProperty("config").GetProperty("lookup").GetProperty("activeFieldId").GetInt64().Should().BePositive();
        // 表單拿到帶來源的挑選網址，下拉才會過濾
        var schema = await (await Admin.GetAsync($"{Base}/modules/{L.Log}/schema")).Content.ReadAsStringAsync();
        schema.Should().Contain($"sourceModule={L.Log}");
        await AssertFilteredAsync(Admin);

        var master = await ExportAsync(L.MasterId);
        var doc = await ExportAsync(L.DocId);

        ((int)master["formatVersion"]!).Should().Be(24);
        L.FieldOf(master, "measure", "parentMeasure")["config"]!["lookup"]!.ToJsonString().Should().Be("""{"activeField":"measure.active"}""");
        L.FieldOf(doc, "log", "measure")["config"]!["lookup"]!.ToJsonString().Should().Be($$"""{"activeField":"{{L.MasterId}}/measure.active"}""");

        using var empty = new TestApp();
        var admin = empty.AsUser();
        await L.ImportBothAsync(admin, master.ToJsonString(), doc.ToJsonString());
        await AssertFilteredAsync(admin);
    }

    [Fact]
    public async Task ActiveFieldOnly_DefaultChain_DoesNotBringAnInactiveRecord()
    {
        var node = L.Node(Doc());
        L.FieldOf(node, "log", "measure")["config"]!["defaultChain"] =
            JsonNode.Parse($$"""[ { "ref": "thing", "field": "{{L.MasterId}}/thing.baseMeasure" } ]""");
        await L.ImportBothAsync(Admin, Master(), node.ToJsonString());
        var unit = await MeasureAsync(Admin, "U", true);
        var thing = await CreateAsync(L.Thing, new() { ["name"] = "X", ["baseMeasure"] = unit });
        var measureKey = await KeyAsync(L.Log, "measure");

        async Task<JsonElement> LogAsync()
        {
            var res = await PostAsync(Admin, L.Log, new() { ["thing"] = thing });
            var body = await res.Content.ReadAsStringAsync();
            res.StatusCode.Should().Be(HttpStatusCode.Created, body);
            var id = JsonDocument.Parse(body).RootElement.GetProperty("id").GetInt64();
            return (await RecordAsync(id)).GetProperty("values");
        }

        (await LogAsync()).GetProperty(measureKey).GetInt64().Should().Be(unit);
        var off = await UpdateAsync(unit, new() { ["active"] = false }, L.Measure);
        off.StatusCode.Should().Be(HttpStatusCode.OK, await off.Content.ReadAsStringAsync());
        var after = await LogAsync();
        (after.TryGetProperty(measureKey, out var value) && value.ValueKind != JsonValueKind.Null).Should().BeFalse("停用的記錄不帶出，欄位留空");
    }
}
