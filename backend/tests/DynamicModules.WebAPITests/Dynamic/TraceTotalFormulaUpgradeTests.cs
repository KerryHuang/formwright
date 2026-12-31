using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.TestSupport;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// ac2r 實作時發現（設計 §18）：新版套件改履約加總欄位的公式，升級要套得上，既有列重算後履約值跟著重算；改位數照舊擋。
/// 用和會計無關的測試套件（設備的累計工時）。
/// </summary>
[Trait("Category", "Postgres")]
public partial class TraceTotalFormulaUpgradeTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private const string AppId = "test-ttf";

    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public TraceTotalFormulaUpgradeTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private static string Field(string code, string type, string config = "{}", string options = "") =>
        $$"""{ "code": "{{code}}", "type": "{{type}}", "label": { "zh-TW": "{{code}}" }, "config": {{config}}{{(options == "" ? "" : $", \"options\": [{options}]")}} }""";

    private static string Module(string code, string titleField, params string[] fields) => $$"""
        { "code": "{{code}}", "key": "ttf-{{code}}", "name": { "zh-TW": "{{code}}" }, "kind": "standalone", "titleField": "{{titleField}}",
          "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [ {{string.Join(", ", fields)}} ] } ] }
        """;

    private static string Package(string version, int factor, int scale = 6) => $$"""
        {
          "format": "formwright-app", "formatVersion": 42,
          "manifest": { "id": "{{AppId}}", "version": "{{version}}", "name": { "zh-TW": "加總公式升級（測試）" } },
          "groups": [],
          "traceTotals": [ { "target": "equip.used", "module": "jline", "trace": "jline.equip", "sum": "jline.hours" } ],
          "modules": [
            {{Module("equip", "serial", Field("serial", "text"),
                Field("used", "decimal", """{ "readOnly": true, "defaultValue": 0, "traceTotal": { "manual": "none" } }"""),
                Field("status", "enum", """{ "required": true, "defaultValue": "opt_active" }""", """{ "code": "active", "label": { "zh-TW": "active" } }"""))}},
            {{Module("job", "no", Field("no", "text"))}},
            {{Module("jline", "memo", Field("job", "reference", """{ "refTarget": { "kind": "module", "key": "job" }, "relation": "detail" }"""),
                Field("memo", "text"), Field("days", "integer"),
                Field("hours", "formula", $$"""{ "formula": "{days} * {{factor}}", "resultType": "number", "scale": {{scale}} }"""),
                Field("equip", "reference", """
                  { "refTarget": { "kind": "module", "key": "equip" }, "relation": "headerTrace",
                    "linePick": { "headerGuard": { "field": "equip.status", "in": ["active"] }, "pickerFields": ["serial"] } }
                  """))}}
          ]
        }
        """;

    private async Task ImportAsync(string package)
    {
        var res = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(package, System.Text.Encoding.UTF8, "application/json"));
        res.IsSuccessStatusCode.Should().BeTrue(await res.Content.ReadAsStringAsync());
    }

    private async Task<string> Key(string module, string code) =>
        (await JsonOf(await _admin.GetAsync($"{Base}/modules/ttf-{module}"))).GetProperty("blocks").EnumerateArray()
            .SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == code).GetProperty("key").GetString()!;

    /// <summary>開通 1.0.0，一台設備、一張工單兩天：累計 2。</summary>
    private async Task<long> OpenWithOneLineAsync()
    {
        await ImportAsync(Package("1.0.0", 1));
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/{AppId}/open", new { });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());
        var equip = await _admin.PostAsJsonAsync($"{Base}/modules/ttf-equip/records",
            new { values = new Dictionary<string, object> { [await Key("equip", "serial")] = "E-1" } });
        equip.StatusCode.Should().Be(HttpStatusCode.Created, await equip.Content.ReadAsStringAsync());
        var equipId = (await JsonOf(equip)).GetProperty("id").GetInt64();
        var job = await _admin.PostAsJsonAsync($"{Base}/modules/ttf-job/records", new
        {
            values = new Dictionary<string, object> { [await Key("job", "no")] = "J1" },
            details = new Dictionary<string, object[]>
            {
                ["ttf-jline"] = [new { values = new Dictionary<string, object> { [await Key("jline", "days")] = 2, [await Key("jline", "equip")] = equipId } }]
            }
        });
        job.StatusCode.Should().Be(HttpStatusCode.Created, await job.Content.ReadAsStringAsync());
        (await UsedAsync(equipId)).Should().Be(2);
        return equipId;
    }

    private async Task<decimal> UsedAsync(long equipId) =>
        (await JsonOf(await _admin.GetAsync($"{Base}/records/{equipId}"))).GetProperty("values")
            .GetProperty(await Key("equip", "used")).GetDecimal();

    private async Task<HttpResponseMessage> UpgradeHoursAsync(string package)
    {
        await ImportAsync(package);
        var preview = await _admin.PostAsJsonAsync($"{Apps}/{AppId}/upgrade/preview", new { });
        preview.StatusCode.Should().Be(HttpStatusCode.OK, await preview.Content.ReadAsStringAsync());
        return await _admin.PostAsJsonAsync($"{Apps}/{AppId}/upgrade",
            new { token = (await JsonOf(preview)).GetProperty("token").GetString(), items = new[] { "field:jline.hours" } });
    }

    [Fact]
    public async Task Upgrade_changes_formula_of_summed_field_and_recomputes_the_total()
    {
        var equipId = await OpenWithOneLineAsync();
        var res = await UpgradeHoursAsync(Package("1.1.0", 8));
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        (await UsedAsync(equipId)).Should().Be(16, "既有列依新公式重算，累計要跟著重算");
    }

    [Fact]
    public async Task Upgrade_still_rejects_scale_change_of_summed_field()
    {
        var equipId = await OpenWithOneLineAsync();
        var res = await UpgradeHoursAsync(Package("1.1.0", 1, scale: 2));
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await res.Content.ReadAsStringAsync());
        (await res.Content.ReadAsStringAsync()).Should().Contain("履約計算引用");
        (await UsedAsync(equipId)).Should().Be(2);
    }
}
