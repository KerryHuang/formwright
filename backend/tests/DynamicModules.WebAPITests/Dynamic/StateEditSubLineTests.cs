using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// gr1 修正第二輪 P1-04：刪除別的記錄時，連帶刪除（cascade）或清空參照（setNull）動到明細列或子表列（表頭 → 明細 → 子表），
/// 要一路往上找到最上層表頭判斷狀態的可修改群組。臨時套件 test-gr1sub：標籤 tse-tag、單據 tse-doc（「已送出」只有 boss 能改）、
/// 明細 tse-line、子表 tse-alloc；參照標籤的欄位依案例放在明細或子表。全部虛構，不放進 backend/apps/。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class StateEditSubLineTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private const string Tag = "tse-tag", Doc = "tse-doc", Line = "tse-line", Alloc = "tse-alloc";
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public StateEditSubLineTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private static string TagRef(string onDelete) =>
        $$""", { "code": "tag", "type": "reference", "label": { "zh-TW": "標籤" }, "config": { "refTarget": { "kind": "module", "key": "tag" }, "onDelete": "{{onDelete}}" } }""";

    private const string Full = """{ "read": true, "add": true, "edit": true, "delete": true, "printExport": true, "pricing": true, "approve": false }""";

    private static string Package(string holder, string onDelete) => $$"""
        {
          "format": "formwright-app", "formatVersion": 38,
          "manifest": { "id": "test-gr1sub", "version": "1.0.0", "name": { "zh-TW": "子表群組鎖（測試）" } },
          "groups": [ { "code": "staff", "name": { "zh-TW": "職員" } }, { "code": "boss", "name": { "zh-TW": "主管" } } ],
          "modules": [
            { "code": "tag", "key": "{{Tag}}", "name": { "zh-TW": "標籤" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "name", "type": "text", "label": { "zh-TW": "名稱" }, "config": { "required": true } } ] } ],
              "permissions": [ { "group": "staff", "scope": "all", "privileges": {{Full}} } ] },
            { "code": "doc", "key": "{{Doc}}", "name": { "zh-TW": "單據" }, "kind": "standalone", "titleField": "no",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "no", "type": "text", "label": { "zh-TW": "單號" }, "config": { "required": true } },
                { "code": "status", "type": "enum", "label": { "zh-TW": "狀態" },
                  "options": [ { "code": "draft", "label": { "zh-TW": "草稿" }, "color": null },
                               { "code": "sent", "label": { "zh-TW": "已送出" }, "color": null } ],
                  "config": { "defaultValue": "opt_draft", "required": true } } ] } ],
              "permissions": [ { "group": "staff", "scope": "all", "privileges": {{Full}} }, { "group": "boss", "scope": "all", "privileges": {{Full}} } ] },
            { "code": "line", "key": "{{Line}}", "name": { "zh-TW": "明細" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "doc", "type": "reference", "label": { "zh-TW": "單據" },
                  "config": { "relation": "detail", "refTarget": { "kind": "module", "key": "doc" } } },
                { "code": "name", "type": "text", "label": { "zh-TW": "品名" }, "config": { "required": true } }
                {{(holder == "line" ? TagRef(onDelete) : "")}} ] } ] },
            { "code": "alloc", "key": "{{Alloc}}", "name": { "zh-TW": "分配" }, "kind": "standalone", "titleField": "code",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "line", "type": "reference", "label": { "zh-TW": "明細" },
                  "config": { "relation": "detail", "refTarget": { "kind": "module", "key": "line" } } },
                { "code": "code", "type": "text", "label": { "zh-TW": "代號" }, "config": { "required": true } }
                {{(holder == "alloc" ? TagRef(onDelete) : "")}} ] } ] }
          ],
          "workflows": [ { "module": "doc", "statusField": "status", "initial": "draft",
            "states": [ { "option": "draft" }, { "option": "sent", "editGroups": ["boss"] } ],
            "transitions": [ { "from": "draft", "to": "sent", "groups": [] } ] } ]
        }
        """;

    private async Task<long> GroupAsync(string key) =>
        (await JsonOf(await _admin.GetAsync($"{Base}/groups"))).EnumerateArray()
        .Single(g => g.GetProperty("key").GetString() == key).GetProperty("id").GetInt64();

    private async Task OpenAsync(string holder, string onDelete)
    {
        var imported = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(Package(holder, onDelete), Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await imported.Content.ReadAsStringAsync());
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/test-gr1sub/open", new
        {
            groupMap = new Dictionary<string, object>
            {
                ["staff"] = new { mode = "map", groupId = await GroupAsync("sales") },
                ["boss"] = new { mode = "map", groupId = await GroupAsync("sales-manager") },
            }
        });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());
    }

    /// <summary>
    /// 被拒後標籤、單據、明細、子表與參照值都不變；系統管理員照常可刪。sales03 在 sales（職員），不在 sales-manager（主管）。
    /// </summary>
    [Theory]
    [InlineData("line", "cascade")]
    [InlineData("line", "setNull")]
    [InlineData("alloc", "cascade")]
    [InlineData("alloc", "setNull")]
    public async Task Touching_a_line_or_sub_line_of_a_locked_document_is_forbidden(string holder, string onDelete)
    {
        await OpenAsync(holder, onDelete);
        var (t, d, l, a) = (await FieldsByLabel(_admin, Tag), await FieldsByLabel(_admin, Doc), await FieldsByLabel(_admin, Line), await FieldsByLabel(_admin, Alloc));
        var tagRes = await _admin.PostAsJsonAsync($"{Base}/modules/{Tag}/records", new { values = new Dictionary<string, object> { [t["名稱"]] = "紅" } });
        tagRes.StatusCode.Should().Be(HttpStatusCode.Created, await tagRes.Content.ReadAsStringAsync());
        var tagId = (await JsonOf(tagRes)).GetProperty("id").GetInt64();

        var lineValues = new Dictionary<string, object> { [l["品名"]] = "甲" };
        var allocValues = new Dictionary<string, object> { [a["代號"]] = "A" };
        (holder == "line" ? lineValues : allocValues)[(holder == "line" ? l : a)["標籤"]] = tagId;
        var docRes = await _admin.PostAsJsonAsync($"{Base}/modules/{Doc}/records", new
        {
            values = new Dictionary<string, object> { [d["單號"]] = "D-1" },
            details = new Dictionary<string, object[]>
            {
                [Line] = [new { values = lineValues, details = new Dictionary<string, object[]> { [Alloc] = [new { values = allocValues }] } }]
            }
        });
        docRes.StatusCode.Should().Be(HttpStatusCode.Created, await docRes.Content.ReadAsStringAsync());
        var docId = (await JsonOf(docRes)).GetProperty("id").GetInt64();
        var current = await JsonOf(await _admin.GetAsync($"{Base}/records/{docId}"));
        var moved = await _admin.PutAsJsonAsync($"{Base}/records/{docId}", new
        {
            values = new Dictionary<string, object> { [d["狀態"]] = await SentOptionAsync(d["狀態"]) },
            rowVersion = current.GetProperty("rowVersion").GetString()
        });
        moved.StatusCode.Should().Be(HttpStatusCode.OK, await moved.Content.ReadAsStringAsync());
        (await JsonOf(await _admin.GetAsync($"{Base}/records/{docId}"))).GetProperty("values").GetProperty(d["狀態"]).GetString()
            .Should().Be(await SentOptionAsync(d["狀態"]), "單據要先在受限的「已送出」");
        var before = Snapshot(await JsonOf(await _admin.GetAsync($"{Base}/records/{docId}")));

        var version = (await JsonOf(await _admin.GetAsync($"{Base}/records/{tagId}"))).GetProperty("rowVersion").GetString();
        var res = await _app.AsUser("sales03").DeleteAsync($"{Base}/records/{tagId}?rowVersion={version}");
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.Forbidden, body);
        JsonDocument.Parse(body).RootElement.GetProperty("code").GetString().Should().Be("StateEditForbidden");
        body.Should().NotContain("已送出").And.NotContain("D-1");

        (await _admin.GetAsync($"{Base}/records/{tagId}")).StatusCode.Should().Be(HttpStatusCode.OK);
        Snapshot(await JsonOf(await _admin.GetAsync($"{Base}/records/{docId}"))).Should().Be(before, "單據、明細、子表與參照值都不變");

        (await _admin.DeleteAsync($"{Base}/records/{tagId}?rowVersion={version}")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// <summary>單據狀態欄位「已送出」選項的值（opt_ 加選項 Id）。</summary>
    private async Task<string> SentOptionAsync(string statusKey) =>
        "opt_" + (await JsonOf(await _admin.GetAsync($"{Base}/modules/{Doc}"))).GetProperty("blocks").EnumerateArray()
            .SelectMany(b => b.GetProperty("fields").EnumerateArray()).Single(f => f.GetProperty("key").GetString() == statusKey)
            .GetProperty("options").EnumerateArray().Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == "已送出")
            .GetProperty("id").GetInt64().ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>單據連同明細、子表的值（不含版本與時間），比對被拒前後是否相同。</summary>
    private static string Snapshot(JsonElement doc)
    {
        var line = doc.GetProperty("details").GetProperty(Line)[0];
        var alloc = line.GetProperty("details").GetProperty(Alloc)[0];
        return string.Join("|", doc.GetProperty("rowVersion").GetString(), doc.GetProperty("values").GetRawText(),
            line.GetProperty("id").GetInt64(), line.GetProperty("values").GetRawText(), alloc.GetProperty("id").GetInt64(), alloc.GetProperty("values").GetRawText());
    }
}
