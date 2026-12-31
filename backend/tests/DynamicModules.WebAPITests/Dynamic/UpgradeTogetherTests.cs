using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// R-03（ac2r 設計 §9、T-AR36）：套件頂層 upgradeTogether 宣告的項目在升級時互為相依。用和會計無關的測試套件。
/// </summary>
[Trait("Category", "Postgres")]
public class UpgradeTogetherTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private const string AppId = "test-upg";

    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public UpgradeTogetherTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private static string Field(string code, string type, string config = "{}") =>
        $$"""{ "code": "{{code}}", "type": "{{type}}", "label": { "zh-TW": "{{code}}" }, "config": {{config}} }""";

    private static string Module(string code, string titleField, params string[] fields) => $$"""
        { "code": "{{code}}", "key": "upg-{{code}}", "name": { "zh-TW": "{{code}}" }, "kind": "standalone", "titleField": "{{titleField}}",
          "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [ {{string.Join(", ", fields)}} ] } ] }
        """;

    private static JsonNode V1() => JsonNode.Parse($$"""
        {
          "format": "formwright-app", "formatVersion": 42,
          "manifest": { "id": "{{AppId}}", "version": "1.0.0", "name": { "zh-TW": "一起套用（測試）" } },
          "groups": [],
          "modules": [
            {{Module("order", "no", Field("no", "text"), Field("qty", "text"), Field("cap", "text"), Field("memo", "text"))}}
          ]
        }
        """)!;

    private static JsonObject FieldNode(JsonNode p, string module, string code) =>
        p["modules"]!.AsArray().Single(m => (string?)m!["code"] == module)!["blocks"]![0]!["fields"]!.AsArray()
            .Single(f => (string?)f!["code"] == code)!.AsObject();

    /// <summary>新版：改指定欄位的名稱、版號 1.1.0，宣告指定的群組。</summary>
    private static JsonNode V2(string[] renamed, params string[][] groups)
    {
        var p = V1();
        p["manifest"]!["version"] = "1.1.0";
        foreach (var code in renamed) FieldNode(p, "order", code)["label"]!["zh-TW"] = $"{code}（新）";
        p["upgradeTogether"] = new JsonArray(groups.Select(g => (JsonNode?)new JsonObject
        {
            ["items"] = new JsonArray(g.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray())
        }).ToArray());
        return p;
    }

    private async Task ImportAsync(JsonNode package)
    {
        var res = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(package.ToJsonString(), System.Text.Encoding.UTF8, "application/json"));
        res.IsSuccessStatusCode.Should().BeTrue(await res.Content.ReadAsStringAsync());
    }

    private async Task OpenV1Async()
    {
        await ImportAsync(V1());
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/{AppId}/open", new { });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());
    }

    private async Task<JsonElement> PreviewAsync()
    {
        var res = await _admin.PostAsJsonAsync($"{Apps}/{AppId}/upgrade/preview", new { });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private async Task<HttpResponseMessage> ApplyAsync(params string[] items)
    {
        var preview = await PreviewAsync();
        return await _admin.PostAsJsonAsync($"{Apps}/{AppId}/upgrade", new { token = preview.GetProperty("token").GetString(), items });
    }

    private static JsonElement Item(JsonElement preview, string id) =>
        preview.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == id);

    private static List<string> Deps(JsonElement preview, string id) =>
        Item(preview, id).GetProperty("dependsOn").EnumerateArray().Select(d => d.GetString()!).ToList();

    private static bool Flag(JsonElement preview, string id, string name) => Item(preview, id).GetProperty(name).GetBoolean();

    /// <summary>客戶自己改欄位名稱。</summary>
    private async Task CustomerRenamesAsync(string code)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var app = db.Set<App>().Single(a => a.Key == AppId);
        var bindings = await scope.ServiceProvider.GetRequiredService<IAppRepository>().GetBindingsAsync(app.Id, default);
        var field = db.Set<Field>().Single(f => f.Id == bindings.Fields[$"order.{code}"]);
        field.LabelI18n = new I18nText(new Dictionary<string, string> { ["zh-TW"] = "客戶取的名字" });
        db.SaveForTests();
    }

    [Fact]
    public async Task R03_items_in_a_group_depend_on_each_other_and_partial_apply_is_400()
    {
        await OpenV1Async();
        await ImportAsync(V2(["qty", "cap", "memo"], ["field:order.qty", "field:order.cap"]));

        var preview = await PreviewAsync();
        Deps(preview, "field:order.qty").Should().Contain("field:order.cap");
        Deps(preview, "field:order.cap").Should().Contain("field:order.qty");
        Deps(preview, "field:order.memo").Should().BeEmpty("不在群組裡");

        var partial = await ApplyAsync("field:order.qty");
        partial.StatusCode.Should().Be(HttpStatusCode.BadRequest, await partial.Content.ReadAsStringAsync());
        (await partial.Content.ReadAsStringAsync()).Should().Contain("field:order.cap");
        var none = await ApplyAsync("field:order.memo");
        none.StatusCode.Should().Be(HttpStatusCode.OK, "整組都不勾照常套用別的項目：" + await none.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task R03_whole_group_applies()
    {
        await OpenV1Async();
        await ImportAsync(V2(["qty", "cap"], ["field:order.qty", "field:order.cap"]));
        var res = await ApplyAsync("field:order.qty", "field:order.cap");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    /// <summary>客戶改過的那一項和新版改了同一個屬性、預設不勾：整組跟著預設不勾。</summary>
    [Fact]
    public async Task R03_conflicting_item_turns_the_whole_group_off()
    {
        await OpenV1Async();
        await CustomerRenamesAsync("qty");
        await ImportAsync(V2(["qty", "cap", "memo"], ["field:order.qty", "field:order.cap"]));
        var preview = await PreviewAsync();
        Flag(preview, "field:order.qty", "defaultSelected").Should().BeFalse();
        Flag(preview, "field:order.cap", "defaultSelected").Should().BeFalse("整組跟著不勾");
        Flag(preview, "field:order.cap", "applicable").Should().BeTrue("仍可手動勾");
        Flag(preview, "field:order.memo", "defaultSelected").Should().BeTrue();
    }

    /// <summary>只有客戶改過、新版沒動的項目不納入相依：否則客戶改一個名稱，整組以後都升不了。</summary>
    [Fact]
    public async Task R03_customer_only_item_is_not_part_of_the_dependency()
    {
        await OpenV1Async();
        await CustomerRenamesAsync("qty");
        await ImportAsync(V2(["cap"], ["field:order.qty", "field:order.cap"]));
        var preview = await PreviewAsync();
        Flag(preview, "field:order.qty", "applicable").Should().BeFalse("只有客戶改過");
        Deps(preview, "field:order.cap").Should().BeEmpty();
        Flag(preview, "field:order.cap", "defaultSelected").Should().BeTrue();
        var res = await ApplyAsync("field:order.cap");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    /// <summary>客戶刪掉群組裡的欄位：預覽列出、預設不勾、整組不勾；全部勾回就能套用。</summary>
    [Fact]
    public async Task R03_deleted_item_turns_group_off_and_can_be_restored_together()
    {
        await OpenV1Async();
        long fieldId;
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            var app = db.Set<App>().Single(a => a.Key == AppId);
            fieldId = (await scope.ServiceProvider.GetRequiredService<IAppRepository>().GetBindingsAsync(app.Id, default)).Fields["order.qty"];
        }
        var off = await _admin.PutAsJsonAsync($"{Base}/fields/{fieldId}/status", new { status = "inactive" });
        off.IsSuccessStatusCode.Should().BeTrue(await off.Content.ReadAsStringAsync());
        var deleted = await _admin.DeleteAsync($"{Base}/fields/{fieldId}?purged=0");
        deleted.IsSuccessStatusCode.Should().BeTrue(await deleted.Content.ReadAsStringAsync());
        await ImportAsync(V2(["qty", "cap"], ["field:order.qty", "field:order.cap"]));

        var preview = await PreviewAsync();
        Flag(preview, "field:order.qty", "defaultSelected").Should().BeFalse();
        Flag(preview, "field:order.cap", "defaultSelected").Should().BeFalse();
        var res = await ApplyAsync("field:order.qty", "field:order.cap");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    /// <summary>升級新增的彙總欄位，條件引用既有明細的下拉欄位：選項代號要換成既有選項的 id（ac2r 實作時發現，原本整個升級 400）。</summary>
    [Fact]
    public async Task New_rollup_on_existing_module_maps_option_codes_of_existing_fields()
    {
        var v1 = V1();
        v1["modules"]!.AsArray().Add(JsonNode.Parse(Module("line", "memo",
            Field("owner", "reference", """{ "relation": "detail", "refTarget": { "kind": "module", "key": "order" } }"""),
            Field("memo", "text"),
            """{ "code": "kind", "type": "enum", "label": { "zh-TW": "kind" }, "config": {}, "options": [ { "code": "goods", "label": { "zh-TW": "貨品" } } ] }""",
            Field("amount", "decimal"))));
        var v2 = v1.DeepClone();
        v2["manifest"]!["version"] = "1.1.0";
        v2["modules"]![0]!["blocks"]![0]!["fields"]!.AsArray().Add(JsonNode.Parse(Field("total", "rollup",
            """{ "rollup": { "sourceField": "line.owner", "function": "sum", "aggregateField": "line.amount", "condition": { "field": "kind", "op": "eq", "value": "opt_goods" } } }""")));

        await ImportAsync(v1);
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/{AppId}/open", new { });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());
        await ImportAsync(v2);
        var res = await ApplyAsync("field:order.total");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    /// <summary>
    /// 只有下拉欄位的條件值是選項代號：文字欄位剛好填了 opt_goods 這種字，要照字面比對；同一份套件裡同代號的下拉選項照舊換成 id。
    /// 條件的左右任一邊、單值與多值都看那個欄位的型別。
    /// </summary>
    [Fact]
    public async Task New_rollup_keeps_literal_text_that_looks_like_an_option_code()
    {
        var v1 = V1();
        v1["modules"]!.AsArray().Add(JsonNode.Parse(Module("line", "memo",
            Field("owner", "reference", """{ "relation": "detail", "refTarget": { "kind": "module", "key": "order" } }"""),
            Field("memo", "text"),
            """{ "code": "kind", "type": "enum", "label": { "zh-TW": "kind" }, "config": {}, "options": [ { "code": "goods", "label": { "zh-TW": "貨品" } } ] }""",
            Field("amount", "decimal"))));
        var v2 = v1.DeepClone();
        v2["manifest"]!["version"] = "1.1.0";
        static string Total(string condition) =>
            $$"""{ "rollup": { "sourceField": "line.owner", "function": "sum", "aggregateField": "line.amount", "condition": {{condition}} } }""";
        var fields = v2["modules"]![0]!["blocks"]![0]!["fields"]!.AsArray();
        fields.Add(JsonNode.Parse(Field("byText", "rollup", Total("""{ "field": "memo", "op": "eq", "value": "opt_goods" }"""))));
        fields.Add(JsonNode.Parse(Field("byKind", "rollup", Total("""{ "field": "kind", "op": "eq", "value": "opt_goods" }"""))));

        await ImportAsync(v1);
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/{AppId}/open", new { });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());
        async Task<string> Key(string module, string code) => (await JsonOf(await _admin.GetAsync($"{Base}/modules/upg-{module}"))).GetProperty("blocks").EnumerateArray()
            .SelectMany(b => b.GetProperty("fields").EnumerateArray()).Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == code).GetProperty("key").GetString()!;
        var kindField = (await JsonOf(await _admin.GetAsync($"{Base}/modules/upg-line"))).GetProperty("blocks")[0].GetProperty("fields").EnumerateArray()
            .Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == "kind");
        var goods = $"opt_{kindField.GetProperty("options")[0].GetProperty("id").GetRawText().Trim('"')}";
        var (memo, kind, amount) = (await Key("line", "memo"), await Key("line", "kind"), await Key("line", "amount"));
        var created = await _admin.PostAsJsonAsync($"{Base}/modules/upg-order/records", new
        {
            values = new Dictionary<string, object> { [await Key("order", "no")] = "O1" },
            details = new Dictionary<string, object[]>
            {
                ["upg-line"] =
                [
                    new { values = new Dictionary<string, object> { [memo] = "opt_goods", [amount] = 500 } },
                    new { values = new Dictionary<string, object> { [memo] = "其他", [kind] = goods, [amount] = 300 } }
                ]
            }
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var id = (await JsonOf(created)).GetProperty("id").GetInt64();

        await ImportAsync(v2);
        var res = await ApplyAsync("field:order.byText", "field:order.byKind");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var values = (await JsonOf(await _admin.GetAsync($"{Base}/records/{id}"))).GetProperty("values");
        values.GetProperty(await Key("order", "byText")).GetDecimal().Should().Be(500);
        values.GetProperty(await Key("order", "byKind")).GetDecimal().Should().Be(300);
    }

    // ── 帶群組的項目：宣告寫套件的群組代號，預覽換成客戶對應的群組 ──

    private long GroupId(string key)
    {
        using var scope = _app.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<DynamicDbContext>().Set<PermissionGroup>().Single(g => g.Key == key).Id;
    }

    /// <summary>1.0.0 有兩個套件群組；1.1.0 新增欄位 extra，對兩個群組都隱藏；宣告把那兩條權限各和一個既有欄位綁在一起。</summary>
    private async Task<JsonElement> PreviewGroupedAsync(object viewer, object clerk)
    {
        var groups = """[ { "code": "viewer", "name": { "zh-TW": "檢視" } }, { "code": "clerk", "name": { "zh-TW": "文書" } } ]""";
        var v1 = V1();
        v1["groups"] = JsonNode.Parse(groups);
        await ImportAsync(v1);
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/{AppId}/open", new { groupMap = new Dictionary<string, object> { ["viewer"] = viewer, ["clerk"] = clerk } });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());

        var v2 = V2(["cap", "memo"], ["fieldAccess:order.extra:viewer", "field:order.cap"], ["fieldAccess:order.extra:clerk", "field:order.memo"]);
        v2["groups"] = JsonNode.Parse(groups);
        v2["modules"]![0]!["blocks"]![0]!["fields"]!.AsArray().Add(JsonNode.Parse(Field("extra", "text")));
        v2["fieldAccess"] = JsonNode.Parse("""
            [ { "field": "order.extra", "group": "viewer", "access": "hidden" }, { "field": "order.extra", "group": "clerk", "access": "hidden" } ]
            """);
        await ImportAsync(v2);
        return await PreviewAsync();
    }

    private object MapTo(string key) => new { mode = "map", groupId = GroupId(key) };

    /// <summary>客戶群組的編號和套件裡的順序無關；兩個套件群組併到同一個客戶群組也一樣找得到。權限附帶在新欄位上，算在新欄位頭上。</summary>
    [Theory]
    [InlineData("warehouse", "sales")]
    [InlineData("warehouse", "warehouse")]
    public async Task R03_group_items_are_resolved_through_the_customers_group_map(string viewer, string clerk)
    {
        var preview = await PreviewGroupedAsync(MapTo(viewer), MapTo(clerk));
        Deps(preview, "field:order.cap").Should().Contain("field:order.extra");
        Deps(preview, "field:order.memo").Should().Contain("field:order.extra");
        Deps(preview, "field:order.extra").Should().Contain(["field:order.cap", "field:order.memo"]);
        preview.GetProperty("warnings").EnumerateArray().Should().BeEmpty();
    }

    /// <summary>客戶開啟時略過了那個群組：這次本來就不會寫那條權限，綁定少一項要說出來，不能默默當沒宣告。</summary>
    [Fact]
    public async Task R03_group_item_of_a_skipped_group_is_reported()
    {
        var preview = await PreviewGroupedAsync(new { mode = "skip" }, MapTo("sales"));
        Deps(preview, "field:order.cap").Should().BeEmpty();
        Deps(preview, "field:order.memo").Should().Contain("field:order.extra");
        preview.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()).Should().ContainSingle()
            .Which.Should().Contain("fieldAccess:order.extra:viewer");
    }

    /// <summary>匯出帶出宣告時，群組代號換成匯出檔自己的代號（客戶群組的代號），匯出檔才讀得回去、綁定也還在。</summary>
    [Fact]
    public async Task R03_export_rewrites_group_codes_of_the_declaration()
    {
        var preview = await PreviewGroupedAsync(MapTo("warehouse"), MapTo("sales"));
        var applied = await _admin.PostAsJsonAsync($"{Apps}/{AppId}/upgrade", new
        {
            token = preview.GetProperty("token").GetString(), items = new[] { "field:order.extra", "field:order.cap", "field:order.memo" }
        });
        applied.StatusCode.Should().Be(HttpStatusCode.OK, await applied.Content.ReadAsStringAsync());
        var exported = JsonNode.Parse(await (await _admin.GetAsync($"{Apps}/{AppId}/export")).Content.ReadAsStringAsync())!;
        exported["upgradeTogether"]!.AsArray().Select(g => g!["items"]!.AsArray().Select(x => (string)x!).ToList()).Should().BeEquivalentTo(new[]
        {
            new[] { "fieldAccess:order.extra:warehouse", "field:order.cap" }, new[] { "fieldAccess:order.extra:sales", "field:order.memo" }
        });
    }

    /// <summary>併在上層新項目裡、沒有單獨列出的項目（新模組的欄位），算在那個上層項目上。</summary>
    [Fact]
    public async Task R03_items_under_a_new_module_count_on_the_module()
    {
        await OpenV1Async();
        var v2 = V2(["cap"], ["field:extra.name", "field:order.cap"]);
        v2["modules"]!.AsArray().Add(JsonNode.Parse(Module("extra", "name", Field("name", "text"))));
        await ImportAsync(v2);
        var preview = await PreviewAsync();
        Deps(preview, "field:order.cap").Should().Contain("module:extra");
        Deps(preview, "module:extra").Should().Contain("field:order.cap");
    }
}
