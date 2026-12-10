using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic.Hr1a;

/// <summary>
/// 審查 r2 P2：fromUser 讀「這次實際會保存」的依據值。依據欄位省略、靠預設值或查表帶值補上時，
/// 部門照最終的使用者帶出（API 建立、匯入都一樣），之後沒有步驟能覆寫 follow 的結果。
/// </summary>
public sealed class FromUserFinalBasisTests : IDisposable
{
    private const string Apps = Base + "/apps", AppId = "t07b-basis";
    private const string Dflt = "t07b-dflt", Snap = "t07b-snap", Src = "t07b-src", Lk = "t07b-lk";
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public FromUserFinalBasisTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private const string Package = """
        {
          "format": "formwright-app", "formatVersion": 28,
          "manifest": {
            "id": "t07b-basis", "kind": "template", "version": "1.0.0", "name": { "zh-TW": "帶入部門依據測試" },
            "requires": { "apps": [], "entities": ["department"], "masters": [] }
          },
          "groups": [],
          "modules": [
            { "code": "dflt", "key": "t07b-dflt", "name": { "zh-TW": "預設跟隨" }, "kind": "standalone", "titleField": "title",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [
                { "code": "title", "type": "text", "label": { "zh-TW": "標題" }, "config": { "required": true } },
                { "code": "who", "type": "user", "label": { "zh-TW": "人員" }, "config": { "defaultValue": "sales01" } },
                { "code": "dept", "type": "reference", "label": { "zh-TW": "部門" },
                  "config": { "refTarget": { "kind": "entity", "key": "department" }, "fromUser": { "field": "who", "mode": "follow" } } }
              ] } ], "permissions": [] },
            { "code": "snap", "key": "t07b-snap", "name": { "zh-TW": "預設快照" }, "kind": "standalone", "titleField": "title",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [
                { "code": "title", "type": "text", "label": { "zh-TW": "標題" }, "config": { "required": true } },
                { "code": "who", "type": "user", "label": { "zh-TW": "人員" }, "config": { "defaultValue": "sales01" } },
                { "code": "dept", "type": "reference", "label": { "zh-TW": "部門" },
                  "config": { "refTarget": { "kind": "entity", "key": "department" }, "fromUser": { "field": "who", "mode": "snapshot" } } }
              ] } ], "permissions": [] },
            { "code": "src", "key": "t07b-src", "name": { "zh-TW": "負責人表" }, "kind": "standalone", "titleField": "title",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [
                { "code": "title", "type": "text", "label": { "zh-TW": "標題" }, "config": { "required": true } },
                { "code": "owner", "type": "user", "label": { "zh-TW": "負責人" }, "config": {} }
              ] } ], "permissions": [] },
            { "code": "lk", "key": "t07b-lk", "name": { "zh-TW": "查表跟隨" }, "kind": "standalone", "titleField": "title",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [
                { "code": "title", "type": "text", "label": { "zh-TW": "標題" }, "config": { "required": true } },
                { "code": "who", "type": "user", "label": { "zh-TW": "人員" },
                  "config": { "lookup": { "module": "src", "match": [ { "field": "src.title", "eq": "title" } ], "value": "src.owner" } } },
                { "code": "dept", "type": "reference", "label": { "zh-TW": "部門" },
                  "config": { "refTarget": { "kind": "entity", "key": "department" }, "fromUser": { "field": "who", "mode": "follow" } } }
              ] } ], "permissions": [] }
          ]
        }
        """;

    private static async Task Expect(HttpResponseMessage res, HttpStatusCode status) =>
        res.StatusCode.Should().Be(status, await res.Content.ReadAsStringAsync());

    private async Task<long> DeptAsync(string code)
    {
        var res = await _admin.PostAsJsonAsync($"{Base}/departments", new
        {
            code, name = new Dictionary<string, string> { ["zh-TW"] = code }, parentId = (long?)null, managerUserId = (string?)null, sortOrder = 0, active = true,
        });
        await Expect(res, HttpStatusCode.Created);
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    private async Task MoveAsync(string user, long dept) =>
        await Expect(await _admin.PutAsJsonAsync($"{Base}/admin/users/{user}/department", new { departmentId = dept }), HttpStatusCode.OK);

    private async Task<JsonElement> CreateAsync(string module, Dictionary<string, object> values)
    {
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{module}/records", new { values });
        await Expect(res, HttpStatusCode.Created);
        return await JsonOf(await _admin.GetAsync($"{Base}/records/{(await JsonOf(res)).GetProperty("id").GetInt64()}"));
    }

    private static string? ValueOf(JsonElement record, string key) =>
        record.GetProperty("values").TryGetProperty(key, out var v) && v.ValueKind != JsonValueKind.Null
            ? (v.ValueKind == JsonValueKind.Number ? v.GetInt64().ToString() : v.GetString()) : null;

    /// <summary>試算的 patch 包成 { values: patch }，沿用 <see cref="ValueOf"/>。</summary>
    private static JsonElement Wrap(JsonElement patch) => JsonDocument.Parse($"{{\"values\":{patch.GetRawText()}}}").RootElement.Clone();

    private async Task OpenAsync()
    {
        var imported = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(Package, Encoding.UTF8, "application/json"));
        await Expect(imported, HttpStatusCode.Created);
        await Expect(await _admin.PostAsJsonAsync($"{Apps}/packages/{AppId}/open", new { groupMap = new Dictionary<string, object>() }), HttpStatusCode.Created);
    }

    [Fact]
    public async Task THR07_BasisFromDefault_ApiAndImport_FollowAndSnapshotUseSavedUser()
    {
        var sales = await DeptAsync("t07b-sales");
        await MoveAsync("sales01", sales);
        await OpenAsync();
        var keys = await FieldsByLabel(_admin, Dflt);
        var snapKeys = await FieldsByLabel(_admin, Snap);

        // API：省略人員，靠預設值 sales01 → 部門帶出業務部
        var follow = await CreateAsync(Dflt, new() { [keys["標題"]] = "預設" });
        ValueOf(follow, keys["人員"]).Should().Be("sales01");
        ValueOf(follow, keys["部門"]).Should().Be(sales.ToString());
        var snap = await CreateAsync(Snap, new() { [snapKeys["標題"]] = "預設" });
        ValueOf(snap, snapKeys["人員"]).Should().Be("sales01");
        ValueOf(snap, snapKeys["部門"]).Should().Be(sales.ToString());

        // 匯入：只給標題一欄
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes($"{keys["標題"]}\r\n匯入一\r\n"));
        file.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
        await Expect(await _admin.PostAsync($"{Base}/modules/{Dflt}/import?commit=true",
            new MultipartFormDataContent { { file, "file", "import.csv" } }), HttpStatusCode.OK);
        var list = await JsonOf(await _admin.GetAsync($"{Base}/modules/{Dflt}/records/paged?currentPage=1&pagesSize=50"));
        var imported = list.GetProperty("items").EnumerateArray().Single(r => ValueOf(r, keys["標題"]) == "匯入一");
        ValueOf(imported, keys["人員"]).Should().Be("sales01");
        ValueOf(imported, keys["部門"]).Should().Be(sales.ToString());
    }

    /// <summary>審查 r2 建議：試算（rows/preview）和存檔用同一套步驟，表單上的部門在存檔前就跟著人員（含預設值、查表帶入）。</summary>
    [Fact]
    public async Task THR07_Preview_FillsDepartmentLikeSave()
    {
        var sales = await DeptAsync("t07b-pv-sales");
        var marketing = await DeptAsync("t07b-pv-marketing");
        await MoveAsync("sales01", sales);
        await MoveAsync("sales02", marketing);
        await OpenAsync();
        var keys = await FieldsByLabel(_admin, Dflt);

        async Task<JsonElement> PreviewAsync(string module, Dictionary<string, object> values)
        {
            var res = await _admin.PostAsJsonAsync($"{Base}/modules/{module}/rows/preview", new { values });
            await Expect(res, HttpStatusCode.OK);
            return (await JsonOf(res)).GetProperty("patch");
        }

        // 送了人員：部門帶出那個人的部門；沒送：照預設值 sales01
        ValueOf(Wrap(await PreviewAsync(Dflt, new() { [keys["人員"]] = "sales02" })), keys["部門"]).Should().Be(marketing.ToString());
        ValueOf(Wrap(await PreviewAsync(Dflt, new() { [keys["標題"]] = "試算" })), keys["部門"]).Should().Be(sales.ToString());

        // 查表帶入人員
        var src = await FieldsByLabel(_admin, Src);
        await CreateAsync(Src, new() { [src["標題"]] = "EQ-9", [src["負責人"]] = "sales02" });
        var lk = await FieldsByLabel(_admin, Lk);
        ValueOf(Wrap(await PreviewAsync(Lk, new() { [lk["標題"]] = "EQ-9" })), lk["部門"]).Should().Be(marketing.ToString());
    }

    [Fact]
    public async Task THR07_BasisFromLookup_FollowUsesLookedUpUser()
    {
        var marketing = await DeptAsync("t07b-marketing");
        await MoveAsync("sales02", marketing);
        await OpenAsync();
        var src = await FieldsByLabel(_admin, Src);
        await CreateAsync(Src, new() { [src["標題"]] = "EQ-1", [src["負責人"]] = "sales02" });
        var keys = await FieldsByLabel(_admin, Lk);

        var record = await CreateAsync(Lk, new() { [keys["標題"]] = "EQ-1" });
        ValueOf(record, keys["人員"]).Should().Be("sales02");
        ValueOf(record, keys["部門"]).Should().Be(marketing.ToString());
    }
}
