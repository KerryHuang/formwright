using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.TestSupport;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 格式 35 的 K-07 表頭模式（s3c5）：表頭追溯欄位可以手選，候選是目標記錄本身（不是明細列）。會計用途是收款明細挑發票（AccountingReceiptTests）；
/// 這裡用和會計不相干的第二用途證明（鐵則 3）：維修工單的明細挑設備，一次多選、只列同客戶且狀態是「使用中」的設備、選入時帶保固剩餘天數，
/// 寫入時不符的設備 400，推得（derive）把設備的型號寫進明細，34 以下整份拒絕。
/// </summary>
public class HeaderPickTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private const string AppId = "test-hpick";

    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public HeaderPickTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private static string Field(string code, string type, string config = "{}", string options = "") =>
        $$"""{ "code": "{{code}}", "type": "{{type}}", "label": { "zh-TW": "{{code}}" }, "config": {{config}}{{(options == "" ? "" : $", \"options\": [{options}]")}} }""";

    private static string Module(string code, string titleField, params string[] fields) => $$"""
        { "code": "{{code}}", "key": "hp-{{code}}", "name": { "zh-TW": "{{code}}" }, "kind": "standalone", "titleField": "{{titleField}}",
          "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [ {{string.Join(", ", fields)}} ] } ] }
        """;

    private static string Package(int formatVersion = 35) => $$"""
        {
          "format": "formwright-app", "formatVersion": {{formatVersion}},
          "manifest": { "id": "{{AppId}}", "version": "1.0.0", "name": { "zh-TW": "表頭挑選（測試）" } },
          "groups": [],
          "modules": [
            {{Module("equip", "serial", Field("serial", "text"), Field("cust", "text"), Field("model", "text"), Field("warrantyDays", "integer"),
                Field("status", "enum", """{ "required": true, "defaultValue": "opt_active" }""",
                    """{ "code": "active", "label": { "zh-TW": "active" } }, { "code": "retired", "label": { "zh-TW": "retired" } }"""))}},
            {{Module("job", "no", Field("no", "text"), Field("cust", "text"))}},
            {{Module("jline", "memo", Field("job", "reference", """{ "refTarget": { "kind": "module", "key": "job" }, "relation": "detail" }"""),
                Field("memo", "text"), Field("days", "integer"), Field("model", "text", """{ "readOnly": true }"""),
                Field("equip", "reference", """
                  { "refTarget": { "kind": "module", "key": "equip" }, "relation": "headerTrace",
                    "linePick": { "headerGuard": { "field": "equip.status", "in": ["active"] }, "pickerFields": ["serial", "model"], "multiple": true,
                      "match": [ { "field": "equip.cust", "eq": "job.cust" } ],
                      "defaults": [ { "from": "equip.warrantyDays", "to": "jline.days" } ] },
                    "derive": [ { "from": "equip.model", "to": "jline.model" } ] }
                  """))}}
          ]
        }
        """;

    private async Task<HttpResponseMessage> Import(string json) =>
        await _admin.PostAsync($"{Apps}/packages/import", new StringContent(json, System.Text.Encoding.UTF8, "application/json"));

    private async Task ImportAndOpen()
    {
        var imported = await Import(Package());
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await imported.Content.ReadAsStringAsync());
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/{AppId}/open", new { groupMap = new Dictionary<string, object>() });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());
    }

    private readonly Dictionary<string, JsonElement> _schemas = [];

    private async Task<JsonElement> Schema(string module) =>
        _schemas.TryGetValue(module, out var s) ? s : _schemas[module] = await JsonOf(await _admin.GetAsync($"{Base}/modules/hp-{module}"));

    private async Task<string> Key(string module, string code) =>
        (await Schema(module)).GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == code).GetProperty("key").GetString()!;

    private async Task<string> Opt(string module, string field, string option) =>
        (await Schema(module)).GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == field)
            .GetProperty("options").EnumerateArray().Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == option).GetProperty("value").GetString()!;

    private async Task<long> Equip(string serial, string cust, string model, int days, string status = "active")
    {
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/hp-equip/records", new
        {
            values = new Dictionary<string, object>
            {
                [await Key("equip", "serial")] = serial, [await Key("equip", "cust")] = cust, [await Key("equip", "model")] = model,
                [await Key("equip", "warrantyDays")] = days, [await Key("equip", "status")] = await Opt("equip", "status", status),
            }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    private async Task<HttpResponseMessage> Job(string cust, params long[] equips)
    {
        var equip = await Key("jline", "equip");
        var model = await Key("jline", "model");
        return await _admin.PostAsJsonAsync($"{Base}/modules/hp-job/records", new
        {
            values = new Dictionary<string, object> { [await Key("job", "no")] = "J1", [await Key("job", "cust")] = cust },
            details = new Dictionary<string, object[]>
            {
                ["hp-jline"] = equips.Select(e => (object)new { values = new Dictionary<string, object> { [equip] = e, [model] = "竄改" } }).ToArray()
            }
        });
    }

    [Fact]
    public async Task HeaderTrace_pick_lists_target_records_matching_header_and_guard()
    {
        await ImportAndOpen();
        var a1 = await Equip("E-1", "甲", "M100", 30);
        var a2 = await Equip("E-2", "甲", "M200", 90);
        await Equip("E-3", "甲", "M300", 10, "retired");
        var b1 = await Equip("E-4", "乙", "M100", 60);

        var equip = await Key("jline", "equip");
        var url = $"{Base}/fields/{equip["f_".Length..]}/line-options?match.{await Key("job", "cust")}={Uri.EscapeDataString("甲")}";
        var items = (await JsonOf(await _admin.GetAsync(url))).GetProperty("items").EnumerateArray().ToList();
        items.Select(i => long.Parse(i.GetProperty("id").GetString()!)).Should().Equal([a1, a2], "同客戶、使用中的設備，依標題排序；停用與別的客戶的不出現");
        items.Select(i => i.GetProperty("label").GetString()).Should().Equal(["E-1", "E-2"], "表頭模式的標籤就是目標記錄的標題");
        var days = await Key("jline", "days");
        items.Select(i => i.GetProperty("defaults").GetProperty(days).GetDecimal()).Should().Equal(30m, 90m);

        var ok = await Job("甲", a1, a2);
        ok.StatusCode.Should().Be(HttpStatusCode.Created, await ok.Content.ReadAsStringAsync());
        var job = await JsonOf(await _admin.GetAsync($"{Base}/records/{(await JsonOf(ok)).GetProperty("id").GetInt64()}"));
        var model = await Key("jline", "model");
        job.GetProperty("details").GetProperty("hp-jline").EnumerateArray().Select(l => l.GetProperty("values").GetProperty(model).GetString())
            .Should().BeEquivalentTo(["M100", "M200"], "derive 由系統讀設備寫入，覆蓋送來的值");

        (await Job("甲", b1)).StatusCode.Should().Be(HttpStatusCode.BadRequest, "別的客戶的設備：寫入時 match 不符");
    }

    [Fact]
    public async Task HeaderTrace_pick_needs_format_35()
    {
        var res = await Import(Package(34));
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain("formatVersion 35");
    }

    [Fact]
    public async Task HeaderTrace_pick_round_trips_through_export()
    {
        await ImportAndOpen();
        var exported = JsonNode.Parse(await (await _admin.GetAsync($"{Apps}/{AppId}/export")).Content.ReadAsStringAsync())!;
        var config = exported["modules"]!.AsArray().Single(m => (string?)m!["code"] == "jline")!["blocks"]![0]!["fields"]!.AsArray()
            .Single(f => (string?)f!["code"] == "equip")!["config"]!;
        ((string?)config["relation"]).Should().Be("headerTrace");
        ((string?)config["linePick"]!["match"]![0]!["field"]).Should().Be("equip.cust");
        ((string?)config["linePick"]!["defaults"]![0]!["from"]).Should().Be("equip.warrantyDays");
        ((string?)config["derive"]![0]!["to"]).Should().Be("jline.model");
        ((int)exported["formatVersion"]!).Should().Be(35);
    }
}
