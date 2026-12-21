using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService.Data;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic.Board;

/// <summary>
/// 積木包的看板檢視（階段 5 設計 §6.6）：格式 29 起 views[] 可帶 display、board（欄位用代號）。
/// T-V09 舊格式帶新鍵整份拒絕；開啟時建成看板檢視（代號換成欄位 id）、匯出換回代號；升級時新增的看板檢視是可套用的新項目。
/// </summary>
public sealed class BoardPackageTests : IDisposable
{
    private const string Apps = Base + "/apps", AppId = "tv-board", ModuleKey = "tv-board-deal";
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public BoardPackageTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private const string BoardView = """
        { "name": { "zh-TW": "依階段" }, "columns": [], "sort": [ { "field": "closeDate", "order": "asc" } ], "isDefault": false,
          "display": "board", "board": { "groupBy": "stage", "cardFields": ["owner", "closeDate"], "colorBy": "kind" } }
        """;

    private static JsonObject Package(int formatVersion = 29, string version = "1.0.0", string? board = BoardView) => JsonNode.Parse($$"""
        {
          "format": "formwright-app", "formatVersion": {{formatVersion}},
          "manifest": { "id": "{{AppId}}", "version": "{{version}}", "name": { "zh-TW": "看板積木包測試" } },
          "groups": [ { "code": "staff", "name": { "zh-TW": "看板測試人員" } } ],
          "modules": [
            { "code": "deal", "key": "{{ModuleKey}}", "name": { "zh-TW": "案件" }, "kind": "standalone", "titleField": "title",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [
                { "code": "title", "type": "text", "label": { "zh-TW": "標題" }, "config": { "required": true } },
                { "code": "stage", "type": "enum", "label": { "zh-TW": "階段" }, "config": { "isFilterable": true },
                  "options": [ { "code": "open", "label": { "zh-TW": "進行中" } }, { "code": "done", "label": { "zh-TW": "完成" } } ] },
                { "code": "kind", "type": "enum", "label": { "zh-TW": "類型" }, "config": {},
                  "options": [ { "code": "a", "label": { "zh-TW": "甲" } } ] },
                { "code": "owner", "type": "user", "label": { "zh-TW": "負責人" }, "config": { "isFilterable": true } },
                { "code": "closeDate", "type": "date", "label": { "zh-TW": "預計結案" }, "config": { "isSortable": true } },
                { "code": "note", "type": "text", "label": { "zh-TW": "備註" }, "config": {} }
              ] } ],
              "views": [
                { "name": { "zh-TW": "全部" }, "columns": ["title", "stage"], "sort": [], "isDefault": true }
                {{(board is null ? "" : "," + board)}}
              ],
              "permissions": [ { "group": "staff", "scope": "all",
                "privileges": { "read": true, "add": true, "edit": true, "delete": true, "printExport": false, "pricing": false, "approve": false } } ] }
          ]
        }
        """)!.AsObject();

    private Task<HttpResponseMessage> ImportAsync(JsonObject p) =>
        _admin.PostAsync($"{Apps}/packages/import", new StringContent(p.ToJsonString(), Encoding.UTF8, "application/json"));

    private static async Task Expect(HttpResponseMessage res, HttpStatusCode status) =>
        res.StatusCode.Should().Be(status, await res.Content.ReadAsStringAsync());

    private async Task OpenAsync(JsonObject p)
    {
        await Expect(await ImportAsync(p), HttpStatusCode.Created);
        await Expect(await _admin.PostAsJsonAsync($"{Apps}/packages/{AppId}/open",
            new { groupMap = new Dictionary<string, object> { ["staff"] = new { mode = "create" } } }), HttpStatusCode.Created);
    }

    private async Task<Dictionary<string, long>> FieldIdsAsync()
    {
        var module = await JsonOf(await _admin.GetAsync($"{Base}/modules/{ModuleKey}"));
        return module.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .ToDictionary(f => f.GetProperty("label").GetProperty("zh-TW").GetString()!, f => f.GetProperty("id").GetInt64());
    }

    private async Task<JsonElement?> BoardViewAsync() =>
        (await JsonOf(await _admin.GetAsync($"{Base}/modules/{ModuleKey}/views"))).EnumerateArray()
            .Where(v => v.GetProperty("display").GetString() == "board").Select(v => (JsonElement?)v).SingleOrDefault();

    /// <summary>值是 null 也算出現（審查 r1 必修 5）：反序列化後 null 和沒寫分不出來，依原始鍵判斷，與 app.schema.json 一致。</summary>
    [Theory]
    [InlineData("display", false)]
    [InlineData("board", false)]
    [InlineData("display", true)]
    [InlineData("board", true)]
    public async Task TV09_Format28WithBoardKeys_RejectedAsAWhole(string key, bool asNull)
    {
        var p = Package(formatVersion: 28, board: null);
        var view = p["modules"]![0]!["views"]![0]!.AsObject();
        if (asNull) view[key] = null;
        else if (key == "display") view["display"] = "list";
        else view["board"] = JsonNode.Parse("""{ "groupBy": "stage" }""");
        var res = await ImportAsync(p);
        await Expect(res, HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain($"formatVersion 29 才支援 {key}");
    }

    [Theory]
    [InlineData("""{ "groupBy": "note" }""", "分欄欄位 note")]
    [InlineData("""{ "groupBy": "kind" }""", "分欄欄位 kind")]
    [InlineData("""{ "groupBy": "stage", "cardFields": ["title", "kind", "owner", "closeDate", "note", "stage", "title"] }""", "卡片欄位最多 6 個")]
    [InlineData("""{ "groupBy": "stage", "cardFields": ["nope"] }""", "卡片欄位 nope 不存在")]
    [InlineData("""{ "groupBy": "stage", "colorBy": "owner" }""", "顏色欄位 owner 要是單選欄位")]
    [InlineData("""{ "groupBy": "stage", "lanes": 3 }""", "lanes")]
    public async Task Format29_InvalidBoard_Rejected(string board, string expected)
    {
        var res = await ImportAsync(Package(board: $$"""{ "name": { "zh-TW": "壞看板" }, "columns": [], "sort": [], "isDefault": false, "display": "board", "board": {{board}} }"""));
        await Expect(res, HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain(expected);
    }

    [Fact]
    public async Task Format29_BoardWithColumnsOrListWithBoard_Rejected()
    {
        var withColumns = await ImportAsync(Package(board: """{ "name": { "zh-TW": "壞" }, "columns": ["title"], "sort": [], "isDefault": false, "display": "board", "board": { "groupBy": "stage" } }"""));
        await Expect(withColumns, HttpStatusCode.BadRequest);
        var listWithBoard = await ImportAsync(Package(board: """{ "name": { "zh-TW": "壞" }, "columns": ["title"], "sort": [], "isDefault": false, "board": { "groupBy": "stage" } }"""));
        await Expect(listWithBoard, HttpStatusCode.BadRequest);
        var calendar = await ImportAsync(Package(board: """{ "name": { "zh-TW": "壞" }, "columns": [], "sort": [], "isDefault": false, "display": "calendar" }"""));
        await Expect(calendar, HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Format29_OpenCreatesBoardView_ExportWritesCodesBack()
    {
        await OpenAsync(Package());
        var ids = await FieldIdsAsync();
        var view = (await BoardViewAsync())!.Value;
        view.GetProperty("shared").GetBoolean().Should().BeTrue();
        var config = view.GetProperty("config");
        config.GetProperty("groupBy").GetInt64().Should().Be(ids["階段"]);
        config.GetProperty("cardFields").EnumerateArray().Select(x => x.GetInt64()).Should().Equal(ids["負責人"], ids["預計結案"]);
        config.GetProperty("colorBy").GetInt64().Should().Be(ids["類型"]);

        var exported = await JsonOf(await _admin.GetAsync($"{Apps}/{AppId}/export"));
        exported.GetProperty("formatVersion").GetInt32().Should().Be(AppPackageData.CurrentFormatVersion);
        var views = exported.GetProperty("modules")[0].GetProperty("views").EnumerateArray().ToList();
        var list = views.Single(v => v.GetProperty("name").GetProperty("zh-TW").GetString() == "全部");
        (!list.TryGetProperty("display", out var listDisplay) || listDisplay.ValueKind == JsonValueKind.Null)
            .Should().BeTrue("清單檢視不寫 display，舊格式讀得回去");
        (!list.TryGetProperty("board", out var listBoard) || listBoard.ValueKind == JsonValueKind.Null).Should().BeTrue();
        var board = views.Single(v => v.GetProperty("name").GetProperty("zh-TW").GetString() == "依階段");
        board.GetProperty("display").GetString().Should().Be("board");
        board.GetProperty("board").GetProperty("groupBy").GetString().Should().Be("stage");
        board.GetProperty("board").GetProperty("cardFields").EnumerateArray().Select(x => x.GetString()).Should().Equal("owner", "closeDate");
        board.GetProperty("board").GetProperty("colorBy").GetString().Should().Be("kind");
        board.GetProperty("columns").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Upgrade_NewBoardView_IsAnApplicableNewItem()
    {
        await OpenAsync(Package(board: null));
        (await BoardViewAsync()).Should().BeNull();

        await Expect(await ImportAsync(Package(version: "1.1.0")), HttpStatusCode.OK);
        var previewRes = await _admin.PostAsJsonAsync($"{Apps}/{AppId}/upgrade/preview", new { });
        await Expect(previewRes, HttpStatusCode.OK);
        var preview = await JsonOf(previewRes);
        var item = preview.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == "view:deal:依階段");
        item.GetProperty("defaultSelected").GetBoolean().Should().BeTrue();

        var apply = await _admin.PostAsJsonAsync($"{Apps}/{AppId}/upgrade",
            new { token = preview.GetProperty("token").GetString(), items = new[] { "view:deal:依階段" } });
        await Expect(apply, HttpStatusCode.OK);
        var ids = await FieldIdsAsync();
        var view = (await BoardViewAsync())!.Value;
        view.GetProperty("config").GetProperty("groupBy").GetInt64().Should().Be(ids["階段"]);
    }
}
