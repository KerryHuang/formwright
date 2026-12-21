using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService.Data;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s3c3 核心二的套件路徑（s3c 設計 §10.4～§10.5，驗收 T-K8、T-K9）。第二用途以測試套件證明（收款沖帳的形狀，內建會計套件留給 s3c5）：
/// 收款明細以表頭追溯（headerTrace）指向發票表頭、發票表頭的已收金額由同積木包的頂層 traceTotals 計算（K-04）、
/// 發票的自動轉移看表頭條件（已收 ≥ 總額，K-05）；另一用途是庫存出貨明細的已退回量（BuiltinTraceTotalTests.ReturnedQty）。
/// </summary>
public class CoreTwoPackageTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private const string AppId = "test-c2";

    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public CoreTwoPackageTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private static string Field(string code, string type, string config = "{}", string options = "") =>
        $$"""{ "code": "{{code}}", "type": "{{type}}", "label": { "zh-TW": "{{code}}" }, "config": {{config}}{{(options == "" ? "" : $", \"options\": [{options}]")}} }""";

    private static string Options(params string[] codes) =>
        string.Join(", ", codes.Select(c => $$"""{ "code": "{{c}}", "label": { "zh-TW": "{{c}}" } }"""));

    private static string Module(string code, string titleField, params string[] fields) => $$"""
        { "code": "{{code}}", "key": "c2-{{code}}", "name": { "zh-TW": "{{code}}" }, "kind": "standalone", "titleField": "{{titleField}}",
          "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [ {{string.Join(", ", fields)}} ] } ] }
        """;

    /// <summary>發票（表頭有已收金額＝履約欄位）＋收款單與收款明細（表頭追溯發票）；發票已收 ≥ 總額時自動轉已沖銷。</summary>
    public static string Package(int formatVersion = 32, string paidConfig = """{ "scale": 2, "readOnly": true, "traceTotal": { "manual": "none" } }""",
        bool topLevel = true, string auto = """{ "field": "inv.paid", "op": "gte", "compareTo": { "field": "inv.total" } }""") => $$"""
        {
          "format": "formwright-app", "formatVersion": {{formatVersion}},
          "manifest": { "id": "{{AppId}}", "version": "1.0.0", "name": { "zh-TW": "核心二（測試）" } },
          "groups": [],
          "modules": [
            {{Module("inv", "no", Field("no", "text"), Field("total", "decimal", """{ "scale": 2 }"""), Field("paid", "decimal", paidConfig),
                Field("status", "enum", """{ "required": true, "defaultValue": "opt_issued" }""", Options("issued", "settled", "void")))}},
            {{Module("rcpt", "no", Field("no", "text"),
                Field("status", "enum", """{ "required": true, "defaultValue": "opt_draft" }""", Options("draft", "posted", "cancelled")))}},
            {{Module("rline", "memo", Field("memo", "text"), Field("rcpt", "reference", """{ "refTarget": { "kind": "module", "key": "rcpt" }, "relation": "detail" }"""),
                Field("invoice", "reference", """{ "refTarget": { "kind": "module", "key": "inv" }, "relation": "headerTrace" }"""),
                Field("amount", "decimal", """{ "scale": 2 }"""))}}
          ],
          "workflows": [
            { "module": "inv", "statusField": "status", "initial": "issued",
              "states": [ { "option": "issued" }, { "option": "settled" }, { "option": "void", "readOnly": true, "cancelled": true } ],
              "transitions": [ { "from": "issued", "to": "settled", "groups": [], "auto": {{auto}} }, { "from": "issued", "to": "void", "groups": [] } ] },
            { "module": "rcpt", "statusField": "status", "initial": "draft",
              "states": [ { "option": "draft" }, { "option": "posted", "readOnly": true }, { "option": "cancelled", "readOnly": true, "cancelled": true } ],
              "transitions": [ { "from": "draft", "to": "posted", "groups": [] }, { "from": "posted", "to": "cancelled", "groups": [] } ] }
          ]{{(topLevel ? """
          , "traceTotals": [ { "target": "inv.paid", "module": "rline", "trace": "rline.invoice", "sum": "rline.amount", "states": ["posted"] } ]
          """ : "")}}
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

    private async Task<JsonElement> Schema(string code) =>
        _schemas.TryGetValue(code, out var s) ? s : _schemas[code] = await JsonOf(await _admin.GetAsync($"{Base}/modules/c2-{code}"));

    private async Task<string> Key(string module, string field) =>
        (await Schema(module)).GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == field).GetProperty("key").GetString()!;

    private async Task<string> Opt(string module, string option) =>
        (await Schema(module)).GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == "status")
            .GetProperty("options").EnumerateArray().Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == option).GetProperty("value").GetString()!;

    private async Task<JsonElement> Get(long id) => await JsonOf(await _admin.GetAsync($"{Base}/records/{id}"));

    private async Task<HttpResponseMessage> Move(long id, string module, string option)
    {
        var record = await Get(id);
        return await _admin.PutAsJsonAsync($"{Base}/records/{id}", new
        {
            values = new Dictionary<string, object> { [await Key(module, "status")] = await Opt(module, option) },
            rowVersion = record.GetProperty("rowVersion").GetString()
        });
    }

    private async Task<long> Invoice(decimal total)
    {
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/c2-inv/records", new
        {
            values = new Dictionary<string, object> { [await Key("inv", "no")] = "INV-1", [await Key("inv", "total")] = total }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    private async Task<long> PostedReceipt(long invoice, decimal amount)
    {
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/c2-rcpt/records", new
        {
            values = new Dictionary<string, object> { [await Key("rcpt", "no")] = "R-1" },
            details = new Dictionary<string, object[]>
            {
                ["c2-rline"] = [new { values = new Dictionary<string, object> { [await Key("rline", "invoice")] = invoice, [await Key("rline", "amount")] = amount } }]
            }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        var id = (await JsonOf(res)).GetProperty("id").GetInt64();
        var posted = await Move(id, "rcpt", "posted");
        posted.StatusCode.Should().Be(HttpStatusCode.OK, await posted.Content.ReadAsStringAsync());
        return id;
    }

    private async Task<(decimal? Paid, string? Status)> InvoiceState(long invoice)
    {
        var r = await Get(invoice);
        var values = r.GetProperty("values");
        decimal? paid = values.TryGetProperty(await Key("inv", "paid"), out var p) && p.ValueKind == JsonValueKind.Number ? p.GetDecimal() : null;
        return (paid, values.GetProperty(await Key("inv", "status")).GetString());
    }

    [Fact]
    public async Task T_K8_HeaderTrace_and_package_trace_total_sum_receipts_onto_the_invoice_header()
    {
        await ImportAndOpen();
        var invoice = await Invoice(100);

        await PostedReceipt(invoice, 60);
        (await InvoiceState(invoice)).Should().Be(((decimal?)60m, await Opt("inv", "issued")));

        // 上游有下游時不能作廢（追溯守衛，表頭追溯也算）
        var blocked = await Move(invoice, "inv", "void");
        blocked.StatusCode.Should().Be(HttpStatusCode.Conflict, await blocked.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task T_K9_Header_condition_auto_transition_settles_and_reverts()
    {
        await ImportAndOpen();
        var invoice = await Invoice(100);
        await PostedReceipt(invoice, 60);
        var second = await PostedReceipt(invoice, 40);
        (await InvoiceState(invoice)).Should().Be(((decimal?)100m, await Opt("inv", "settled")), "已收 ≥ 總額自動轉已沖銷");

        var cancelled = await Move(second, "rcpt", "cancelled");
        cancelled.StatusCode.Should().Be(HttpStatusCode.OK, await cancelled.Content.ReadAsStringAsync());
        (await InvoiceState(invoice)).Should().Be(((decimal?)60m, await Opt("inv", "issued")), "條件不再成立自動退回（#207：一條規則來回）");

        // 手動執行自動轉移的這一對 → 409
        var manual = await Move(invoice, "inv", "settled");
        manual.StatusCode.Should().Be(HttpStatusCode.Conflict, await manual.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Package_trace_totals_export_back_with_header_trace_and_header_auto()
    {
        await ImportAndOpen();
        var res = await _admin.GetAsync($"{Apps}/{AppId}/export");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var pkg = JsonNode.Parse(await res.Content.ReadAsStringAsync())!;
        pkg["formatVersion"]!.GetValue<int>().Should().Be(AppPackageData.CurrentFormatVersion);
        var tt = pkg["traceTotals"]!.AsArray().Single()!;
        ((string?)tt["target"], (string?)tt["module"], (string?)tt["trace"], (string?)tt["sum"]).Should().Be(("inv.paid", "rline", "rline.invoice", "rline.amount"));
        tt["states"]!.AsArray().Select(x => (string?)x).Should().Equal("posted");
        var auto = pkg["workflows"]!.AsArray().Single(w => (string?)w!["module"] == "inv")!["transitions"]!.AsArray().Single(t => t!["auto"] is not null)!["auto"]!;
        auto["lines"].Should().BeNull();
        auto["match"].Should().BeNull();
        ((string?)auto["field"]).Should().Be("inv.paid");

        // 匯出的檔案可以再匯入（往返）
        var again = await Import(pkg.ToJsonString().Replace("\"test-c2\"", "\"test-c2b\"").Replace("\"c2-", "\"c2b-"));
        again.StatusCode.Should().Be(HttpStatusCode.Created, await again.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("traceTotals")]
    [InlineData("headerTrace")]
    [InlineData("auto")]
    public async Task Format_30_rejects_core_two_keys(string which)
    {
        var json = which switch
        {
            "traceTotals" => Package(formatVersion: 31, paidConfig: """{ "scale": 2, "traceTotal": { "manual": "none", "accepts": [ { "app": "x", "module": "y" } ] } }""",
                auto: """{ "lines": "rline", "match": "all", "field": "rline.amount", "op": "gte", "compareTo": { "value": 0 } }"""),
            "headerTrace" => Package(formatVersion: 31, topLevel: false, paidConfig: "{}",
                auto: """{ "lines": "rline", "match": "all", "field": "rline.amount", "op": "gte", "compareTo": { "value": 0 } }"""),
            _ => Package(formatVersion: 31, topLevel: false, paidConfig: "{}").Replace("\"headerTrace\"", "\"lookup\""),
        };
        var res = await Import(json);
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain("32");
    }

    [Fact]
    public async Task Trace_total_without_accepts_needs_a_package_source()
    {
        var res = await Import(Package(topLevel: false));
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain("inv.paid");
    }
}
