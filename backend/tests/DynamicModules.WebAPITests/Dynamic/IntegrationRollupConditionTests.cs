using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 整合彙總欄位的條件（格式 40，s4p3 第二輪審查 N1）：選項值、fieldRef、巢狀 all／any 和一般模組的彙總同一套寫法。
/// 兩個臨時套件：擁有者 test-rsum（單據 → 明細）與夥伴 test-rpart；每個條件各裝成一個彙總欄位，驗算出來的值。全部虛構。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class IntegrationRollupConditionTests : IDisposable
{
    private const string Doc = "trs-doc", Line = "trs-line", Party = "trp-party", Apps = Base + "/apps";
    private readonly TestApp _app = new(seedDemoPeople: false);
    private readonly HttpClient _admin;

    public IntegrationRollupConditionTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    /// <summary>（欄位代號、函式、條件、預期值）；明細見 <see cref="Rows"/>。</summary>
    private static readonly (string Code, string Function, string Condition, decimal Expected)[] Cases =
    [
        ("eqBare", "sum", """{ "field": "kind", "op": "eq", "value": "opt_a" }""", 5),
        ("eqQualified", "sum", """{ "field": "r-line.kind", "op": "eq", "value": "opt_b" }""", 4),
        ("inList", "sum", """{ "field": "r-line.kind", "op": "in", "value": ["opt_b", "opt_c"] }""", 12),
        ("refBare", "sum", """{ "field": "qty", "op": "gt", "value": { "fieldRef": "cap" } }""", 12),
        ("refQualified", "count", """{ "field": "r-line.qty", "op": "lte", "value": { "fieldRef": "r-line.cap" } }""", 2),
        ("refOwn", "count", """{ "field": "qty", "op": "eq", "value": { "fieldRef": "r-line.extra" } }""", 1),   // extra 是同一個整合先宣告的欄位
        ("refRecord", "count", """{ "field": "from", "op": "eq", "value": { "fieldRef": "to" } }""", 1),   // 兩個參照欄位比是不是同一筆，不是指定具體記錄
        ("nested", "sum", """
            { "all": [ { "any": [ { "field": "kind", "op": "in", "value": ["opt_a"] }, { "field": "r-line.kind", "op": "eq", "value": "opt_c" } ] },
                       { "field": "qty", "op": "gt", "value": { "fieldRef": "cap" } } ] }
            """, 8),
        ("filled", "count", """{ "field": "r-line.party", "op": "isNotEmpty" }""", 0)
    ];

    /// <summary>（類別、數量、上限、整合欄位 extra、來源、去處）：a 2/5、a 3/3、b 4/1、c 8/6。</summary>
    private static readonly (string Kind, int Qty, int Cap, int? Extra, int From, int To)[] Rows =
        [("甲", 2, 5, null, 0, 0), ("甲", 3, 3, 3, 0, 1), ("乙", 4, 1, 9, 1, 0), ("丙", 8, 6, null, 0, 1)];

    private static string Field(string code, string type, string config = "{}") =>
        $$"""{ "code": "{{code}}", "type": "{{type}}", "label": { "zh-TW": "{{code}}" }, "config": {{config}} }""";

    private static string Reference(string key) => $$"""{ "refTarget": { "kind": "module", "key": "{{key}}" } }""";

    private static string Module(string code, string key, string title, params string[] fields) =>
        $$"""{ "code": "{{code}}", "key": "{{key}}", "name": { "zh-TW": "{{code}}" }, "kind": "standalone", "titleField": "{{title}}", "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [ {{string.Join(", ", fields)}} ] } ] }""";

    private static readonly string Partner = $$"""
        { "format": "formwright-app", "formatVersion": 40, "manifest": { "id": "test-rpart", "version": "1.0.0", "name": { "zh-TW": "彙總條件夥伴（測試）" } }, "groups": [],
          "modules": [ {{Module("r-party", Party, "name", Field("name", "text"))}} ] }
        """;

    private static JsonNode Owner()
    {
        var rollups = Cases.Select(c => $$"""
            { "module": "r-doc", "block": "main", "code": "{{c.Code}}", "type": "rollup", "label": { "zh-TW": "{{c.Code}}" },
              "config": { "rollup": { "sourceField": "r-line.doc", "function": "{{c.Function}}"{{(c.Function == "count" ? "" : ", \"aggregateField\": \"qty\"")}}, "condition": {{c.Condition}} } } }
            """);
        return JsonNode.Parse($$"""
        { "format": "formwright-app", "formatVersion": 40, "manifest": { "id": "test-rsum", "version": "1.0.0", "name": { "zh-TW": "彙總條件（測試）" } }, "groups": [],
          "modules": [
            {{Module("r-doc", Doc, "no", Field("no", "text"))}},
            {{Module("r-line", Line, "note", Field("doc", "reference", """{ "relation": "detail", "refTarget": { "kind": "module", "key": "r-doc" } }"""), Field("note", "text"),
                """
                { "code": "kind", "type": "enum", "label": { "zh-TW": "kind" }, "config": {},
                  "options": [ { "code": "a", "label": { "zh-TW": "甲" }, "color": null }, { "code": "b", "label": { "zh-TW": "乙" }, "color": null }, { "code": "c", "label": { "zh-TW": "丙" }, "color": null } ] }
                """,
                Field("qty", "integer"), Field("cap", "integer"), Field("from", "reference", Reference("r-doc")), Field("to", "reference", Reference("r-doc")))}} ],
          "integrations": [ { "code": "withParty", "name": { "zh-TW": "夥伴" }, "with": [ { "id": "test-rpart", "modules": ["r-party"] } ],
            "fields": [
              { "module": "r-line", "block": "main", "code": "extra", "type": "integer", "label": { "zh-TW": "extra" }, "config": {} },
              { "module": "r-line", "block": "main", "code": "party", "type": "reference", "label": { "zh-TW": "party" }, "config": { "refTarget": { "kind": "module", "app": "test-rpart", "key": "r-party" } } },
              {{string.Join(", ", rollups)}} ],
            "events": [], "checks": [] } ] }
        """)!;
    }

    private async Task OpenAsync(string id, string package)
    {
        var imported = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(package, Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await Body(imported));
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/{id}/open", new { groupMap = new Dictionary<string, object>() });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await Body(opened));
    }

    private static async Task<string> Body(HttpResponseMessage res) => SalesRig.Text(await res.Content.ReadAsStringAsync());

    /// <summary>啟用整合後的（狀態、原因）。</summary>
    private async Task<(string Status, string? Reason)> EnableAsync()
    {
        var res = await _admin.PutAsJsonAsync($"{Apps}/test-rsum/integrations/withParty", new { enabled = true });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await Body(res));
        await using var scope = _app.Services.CreateAsyncScope();
        var row = await scope.ServiceProvider.GetRequiredService<DynamicDbContext>().Set<AppIntegration>().AsNoTracking().SingleAsync(x => x.Code == "withParty");
        return (row.Status, row.Reason);
    }

    private async Task<long> CreateAsync(string module, object body)
    {
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{module}/records", body);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await Body(res));
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    /// <summary>N1：每種寫法裝起來都算得出對的值；匯出再匯入的寫法和原本的宣告一樣（opt_&lt;代號&gt;）。</summary>
    [Fact]
    public async Task N1_Conditions_install_and_compute_the_same_as_module_rollups()
    {
        await OpenAsync("test-rpart", Partner);
        await OpenAsync("test-rsum", Owner().ToJsonString());
        (await EnableAsync()).Should().Be((IntegrationStatus.Active, (string?)null));

        var d = await FieldsByLabel(_admin, Doc);
        var l = await FieldsByLabel(_admin, Line);
        var options = new Dictionary<string, object?>();
        foreach (var label in new[] { "甲", "乙", "丙" }) options[label] = await OptionAsync(Line, "kind", label);
        var ends = new[] { await CreateAsync(Doc, new { values = new Dictionary<string, object?> { [d["no"]] = "A" } }), await CreateAsync(Doc, new { values = new Dictionary<string, object?> { [d["no"]] = "B" } }) };
        // refRecord 只有第 1 列兩端相同
        var id = await CreateAsync(Doc, new
        {
            values = new Dictionary<string, object?> { [d["no"]] = "R-1" },
            details = new Dictionary<string, object[]>
            {
                [Line] = Rows.Select(r => (object)new
                {
                    values = new Dictionary<string, object?> { [l["kind"]] = options[r.Kind], [l["qty"]] = r.Qty, [l["cap"]] = r.Cap, [l["extra"]] = r.Extra, [l["from"]] = ends[r.From], [l["to"]] = ends[r.To] }
                }).ToArray()
            }
        });
        var values = (await JsonOf(await _admin.GetAsync($"{Base}/records/{id}"))).GetProperty("values");
        Cases.Select(c => (c.Code, Value: values.TryGetProperty(d[c.Code], out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : (decimal?)null))
            .Should().Equal(Cases.Select(c => (c.Code, Value: (decimal?)c.Expected)));

        var export = await _admin.GetAsync($"{Apps}/test-rsum/export");
        export.StatusCode.Should().Be(HttpStatusCode.OK, await Body(export));
        var exported = JsonNode.Parse(await export.Content.ReadAsStringAsync())!["integrations"]![0]!["fields"]!.AsArray();
        foreach (var c in Cases)
            JsonNode.DeepEquals(exported.Single(f => (string?)f!["code"] == c.Code)!["config"]!["rollup"]!["condition"], JsonNode.Parse(c.Condition)).Should().BeTrue(c.Code);
    }

    private async Task<string> OptionAsync(string module, string field, string label) =>
        (await JsonOf(await _admin.GetAsync($"{Base}/modules/{module}"))).GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == field).GetProperty("options").EnumerateArray()
            .Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == label).GetProperty("value").GetString()!;

    /// <summary>
    /// #565 複審：條件引用來源模組的「日期型彙總」。開啟時一律不收彙總欄位（不分結果型別），所以匯入驗證把它當數字解析不會多擋任何裝得起來的套件；
    /// 匯入放行的寫法（isNotEmpty）啟用時照樣受阻，原因講明是彙總欄位。
    /// </summary>
    [Fact]
    public async Task Condition_on_a_date_rollup_never_installs_565()
    {
        var owner = Owner();
        // 明細 r-line 再掛一層子表 r-sub，明細上有一個日期彙總；整合在單據上數「lastDay 有值的明細」
        owner["modules"]!.AsArray().Add(JsonNode.Parse(Module("r-sub", "trs-sub", "note", Field("note", "text"),
            Field("line", "reference", """{ "relation": "detail", "refTarget": { "kind": "module", "key": "r-line" } }"""), Field("day", "date"))));
        owner["modules"]![1]!["blocks"]![0]!["fields"]!.AsArray().Add(JsonNode.Parse(
            Field("lastDay", "rollup", """{ "rollup": { "sourceField": "r-sub.line", "function": "max", "aggregateField": "r-sub.day" } }""")));
        owner["integrations"]![0]!["fields"]!.AsArray().Last()!["config"]!["rollup"]!["condition"] = JsonNode.Parse("""{ "field": "r-line.lastDay", "op": "isNotEmpty" }""");
        await OpenAsync("test-rpart", Partner);
        await OpenAsync("test-rsum", owner.ToJsonString());

        var (status, reason) = await EnableAsync();

        status.Should().Be(IntegrationStatus.Blocked);
        reason.Should().Contain("不能使用彙總欄位或引用它的公式");
    }

    /// <summary>N1：啟用時真的解析不到（對照不見了），原因指出是條件的哪個選項或欄位，不說成夥伴模組。</summary>
    [Theory]
    [InlineData("option", "r-line.a", "選項 a")]
    [InlineData("field", "r-line.kind", "r-line.kind")]
    [InlineData("field", "r-line.cap", "r-line.cap")]
    public async Task N1_Unresolved_condition_names_the_field_or_option(string what, string name, string expected)
    {
        await OpenAsync("test-rpart", Partner);
        await OpenAsync("test-rsum", Owner().ToJsonString());
        await using (var scope = _app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            if (what == "option") db.Set<AppOption>().RemoveRange(await db.Set<AppOption>().Where(o => o.Name == name).ToListAsync());
            else db.Set<AppField>().RemoveRange(await db.Set<AppField>().Where(o => o.Name == name).ToListAsync());
            await db.SaveChangesAsync();
        }
        var (status, reason) = await EnableAsync();
        status.Should().NotBe(IntegrationStatus.Active);
        reason.Should().Contain("彙總").And.Contain("條件").And.Contain(expected).And.NotContain("夥伴模組");
    }
}
