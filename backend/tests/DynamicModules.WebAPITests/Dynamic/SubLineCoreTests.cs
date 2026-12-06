using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s2g5 C-05 明細子表（T-G51、T-G60 子表部分）：不開任何內建積木包，臨時套件宣告「表頭 → 明細 → 子表」，
/// 子表只經表頭存檔寫入、明細列帶回子表列、子表彙總到明細列、表頭唯讀時子表一起唯讀、第三層整份拒絕。
/// 套件 test-subline：單據 sl-doc、明細 sl-line、分配 sl-alloc（明細的明細）。全部虛構，不放進 backend/apps/。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class SubLineCoreTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private const string Doc = "tsl-doc", Line = "tsl-line", Alloc = "tsl-alloc";
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public SubLineCoreTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    internal static string Package(int format = 22, string extraModules = "", string events = "") => $$"""
        {
          "format": "formwright-app", "formatVersion": {{format}},
          "manifest": { "id": "test-subline", "version": "1.0.0", "name": { "zh-TW": "子表核心（測試）" } },
          "groups": [],
          "modules": [
            { "code": "sl-doc", "key": "{{Doc}}", "name": { "zh-TW": "單據" }, "kind": "standalone", "titleField": "no",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "no", "type": "text", "label": { "zh-TW": "單號" }, "config": { "required": true } },
                { "code": "status", "type": "enum", "label": { "zh-TW": "狀態" },
                  "options": [ { "code": "draft", "label": { "zh-TW": "草稿" }, "color": null },
                               { "code": "posted", "label": { "zh-TW": "已過帳" }, "color": null } ],
                  "config": { "defaultValue": "opt_draft", "required": true } } ] } ] },
            { "code": "sl-line", "key": "{{Line}}", "name": { "zh-TW": "明細" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "doc", "type": "reference", "label": { "zh-TW": "單據" },
                  "config": { "relation": "detail", "refTarget": { "kind": "module", "key": "sl-doc" } } },
                { "code": "name", "type": "text", "label": { "zh-TW": "品名" }, "config": { "required": true } },
                { "code": "qty", "type": "decimal", "label": { "zh-TW": "數量" }, "config": { "scale": 3, "required": true } },
                { "code": "allocQty", "type": "rollup", "label": { "zh-TW": "已分配" },
                  "config": { "rollup": { "sourceField": "sl-alloc.line", "function": "sum", "aggregateField": "sl-alloc.qty" } } } ] } ] },
            { "code": "sl-alloc", "key": "{{Alloc}}", "name": { "zh-TW": "分配" }, "kind": "standalone", "titleField": "code",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "line", "type": "reference", "label": { "zh-TW": "明細" },
                  "config": { "relation": "detail", "refTarget": { "kind": "module", "key": "sl-line" } } },
                { "code": "code", "type": "text", "label": { "zh-TW": "代號" }, "config": { "required": true } },
                { "code": "qty", "type": "decimal", "label": { "zh-TW": "數量" }, "config": { "scale": 3, "required": true } } ] } ] }
            {{extraModules}}
          ],
          "workflows": [ { "module": "sl-doc", "statusField": "status", "initial": "draft",
            "states": [ { "option": "draft" }, { "option": "posted", "readOnly": true } ],
            "transitions": [ { "from": "draft", "to": "posted", "groups": [] } ] } ]
          {{events}}
        }
        """;

    /// <summary>第三層：sl-deep 是 sl-alloc 的明細。</summary>
    internal const string DeepModule = """
        ,
            { "code": "sl-deep", "key": "tsl-deep", "name": { "zh-TW": "第三層" }, "kind": "standalone", "titleField": "code",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "alloc", "type": "reference", "label": { "zh-TW": "分配" },
                  "config": { "relation": "detail", "refTarget": { "kind": "module", "key": "sl-alloc" } } },
                { "code": "code", "type": "text", "label": { "zh-TW": "代號" }, "config": { "required": true } } ] } ] }
        """;

    private static async Task<string> Body(HttpResponseMessage res) => SalesRig.Text(await res.Content.ReadAsStringAsync());

    private async Task SetupAsync()
    {
        var imported = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(Package(), Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await Body(imported));
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/test-subline/open", new { groupMap = new Dictionary<string, object>() });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await Body(opened));
    }

    private async Task<(Dictionary<string, string> D, Dictionary<string, string> L, Dictionary<string, string> A)> KeysAsync() =>
        (await FieldsByLabel(_admin, Doc), await FieldsByLabel(_admin, Line), await FieldsByLabel(_admin, Alloc));

    private static object AllocRow(Dictionary<string, string> a, string code, decimal qty) =>
        new { values = new Dictionary<string, object> { [a["代號"]] = code, [a["數量"]] = qty } };

    private async Task<HttpResponseMessage> CreateDocAsync(params (string Name, decimal Qty, object[] Allocs)[] lines)
    {
        var (d, l, _) = await KeysAsync();
        return await _admin.PostAsJsonAsync($"{Base}/modules/{Doc}/records", new
        {
            values = new Dictionary<string, object> { [d["單號"]] = "SL-1" },
            details = new Dictionary<string, object[]>
            {
                [Line] = lines.Select(x => (object)new
                {
                    values = new Dictionary<string, object> { [l["品名"]] = x.Name, [l["數量"]] = x.Qty },
                    details = new Dictionary<string, object[]> { [Alloc] = x.Allocs }
                }).ToArray()
            }
        });
    }

    private static JsonElement LineRow(JsonElement doc, int index) => doc.GetProperty("details").GetProperty(Line)[index];

    private static List<JsonElement> AllocRows(JsonElement line) =>
        line.TryGetProperty("details", out var d) && d.ValueKind == JsonValueKind.Object && d.TryGetProperty(Alloc, out var rows)
            ? rows.EnumerateArray().ToList() : [];

    [Fact]
    public async Task SubLines_SavedThroughHeader_ReadBackOnLine_RolledUpToLine()
    {
        await SetupAsync();
        var (_, l, a) = await KeysAsync();

        var created = await CreateDocAsync(("甲", 100m, [AllocRow(a, "A", 60m), AllocRow(a, "B", 40m)]));
        created.StatusCode.Should().Be(HttpStatusCode.Created, await Body(created));
        var doc = await JsonOf(created);
        var line = LineRow(doc, 0);
        AllocRows(line).Select(r => r.GetProperty("values").GetProperty(a["代號"]).GetString()).Should().BeEquivalentTo(["A", "B"]);
        line.GetProperty("values").GetProperty(l["已分配"]).GetDecimal().Should().Be(100m);

        // 重新讀取同樣帶子表
        var read = await JsonOf(await _admin.GetAsync($"{Base}/records/{doc.GetProperty("id").GetInt64()}"));
        AllocRows(LineRow(read, 0)).Should().HaveCount(2);

        // 改既有明細列：刪掉一列分配、改另一列 → 彙總跟著變
        var lineRow = LineRow(read, 0);
        var allocs = AllocRows(lineRow);
        var update = await _admin.PutAsJsonAsync($"{Base}/records/{read.GetProperty("id").GetInt64()}", new
        {
            values = new Dictionary<string, object>(), rowVersion = read.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object[]>
            {
                [Line] =
                [
                    new
                    {
                        id = lineRow.GetProperty("id").GetInt64(), rowVersion = lineRow.GetProperty("rowVersion").GetString(),
                        values = new Dictionary<string, object>(),
                        details = new Dictionary<string, object[]>
                        {
                            [Alloc] =
                            [
                                new { id = allocs[0].GetProperty("id").GetInt64(), rowVersion = allocs[0].GetProperty("rowVersion").GetString(),
                                      values = new Dictionary<string, object> { [a["數量"]] = 30m } },
                                new { id = allocs[1].GetProperty("id").GetInt64(), rowVersion = allocs[1].GetProperty("rowVersion").GetString(), _delete = true }
                            ]
                        }
                    }
                ]
            }
        });
        update.StatusCode.Should().Be(HttpStatusCode.OK, await Body(update));
        var after = LineRow(await JsonOf(update), 0);
        AllocRows(after).Should().ContainSingle();
        after.GetProperty("values").GetProperty(l["已分配"]).GetDecimal().Should().Be(30m);
    }

    [Fact]
    public async Task SubLines_HeaderReadOnly_EditRejected()   // T-G51 步驟 2
    {
        await SetupAsync();
        var (d, _, a) = await KeysAsync();
        var created = await CreateDocAsync(("甲", 10m, [AllocRow(a, "A", 10m)]));
        created.StatusCode.Should().Be(HttpStatusCode.Created, await Body(created));
        var doc = await JsonOf(created);
        var id = doc.GetProperty("id").GetInt64();

        var posted = await _admin.PutAsJsonAsync($"{Base}/records/{id}", new
        {
            values = new Dictionary<string, object> { [d["狀態"]] = await StatusAsync(d["狀態"], "已過帳") }, rowVersion = doc.GetProperty("rowVersion").GetString()
        });
        posted.StatusCode.Should().Be(HttpStatusCode.OK, await Body(posted));
        var current = await JsonOf(posted);
        var line = LineRow(current, 0);
        var alloc = AllocRows(line)[0];

        var edit = await _admin.PutAsJsonAsync($"{Base}/records/{id}", new
        {
            values = new Dictionary<string, object>(), rowVersion = current.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object[]>
            {
                [Line] = [new { id = line.GetProperty("id").GetInt64(), rowVersion = line.GetProperty("rowVersion").GetString(), values = new Dictionary<string, object>(),
                    details = new Dictionary<string, object[]> { [Alloc] = [new { id = alloc.GetProperty("id").GetInt64(), rowVersion = alloc.GetProperty("rowVersion").GetString(),
                        values = new Dictionary<string, object> { [a["數量"]] = 5m } }] } }]
            }
        });
        // 沿用既有「此狀態的單據不可修改明細」（WorkflowLockedDetails，400）：子表和明細同一道擋（設計 T-G51 寫 409，見 D-97）
        var editBody = await Body(edit);
        edit.StatusCode.Should().Be(HttpStatusCode.BadRequest, editBody);
        editBody.Should().Contain("此狀態的單據不可修改明細");
        var reread = await JsonOf(await _admin.GetAsync($"{Base}/records/{id}"));
        AllocRows(LineRow(reread, 0))[0].GetProperty("values").GetProperty(a["數量"]).GetDecimal().Should().Be(10m);
    }

    [Fact]
    public async Task SubLines_UnknownSubTable_Rejected()
    {
        await SetupAsync();
        var (_, l, _) = await KeysAsync();
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{Doc}/records", new
        {
            values = new Dictionary<string, object> { [(await FieldsByLabel(_admin, Doc))["單號"]] = "SL-2" },
            details = new Dictionary<string, object[]>
            {
                [Line] = [new { values = new Dictionary<string, object> { [l["品名"]] = "甲", [l["數量"]] = 1m },
                    details = new Dictionary<string, object[]> { ["no-such"] = [new { values = new Dictionary<string, object>() }] } }]
            }
        });
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await Body(res));
    }

    [Fact]
    public async Task SubLines_ThirdLevel_PackageRejected()   // T-G51 步驟 1
    {
        var imported = await _admin.PostAsync($"{Apps}/packages/import",
            new StringContent(Package(extraModules: DeepModule), Encoding.UTF8, "application/json"));
        var body = await Body(imported);
        imported.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("sl-deep");
    }

    [Fact]
    public async Task SubLines_Format21_PackageRejected()   // T-G53 步驟 1（子表關係）
    {
        var imported = await _admin.PostAsync($"{Apps}/packages/import",
            new StringContent(Package(format: 21), Encoding.UTF8, "application/json"));
        var body = await Body(imported);
        imported.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("formatVersion 22");
    }

    private async Task<string> StatusAsync(string fieldKey, string label) =>
        (await JsonOf(await _admin.GetAsync($"{Base}/modules/{Doc}"))).GetProperty("blocks").EnumerateArray()
            .SelectMany(b => b.GetProperty("fields").EnumerateArray()).Single(f => f.GetProperty("key").GetString() == fieldKey)
            .GetProperty("options").EnumerateArray().Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == label).GetProperty("value").GetString()!;
}
