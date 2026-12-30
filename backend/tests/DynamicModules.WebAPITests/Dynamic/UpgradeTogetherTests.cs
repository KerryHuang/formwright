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
