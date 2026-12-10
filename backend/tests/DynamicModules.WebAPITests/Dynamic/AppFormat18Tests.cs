using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 套件格式 18 的變更狀態 amending（s2f 設計 §4.1、§9.1，驗收 T-F1、T-F27a）：設計器存檔驗證、往返、
/// 舊格式帶 amending 整份拒絕、匯入匯出原樣保留、模組 schema 外露旗標。
/// </summary>
[Trait("Category", "Postgres")]
public class AppFormat18Tests : IDisposable
{
    private const string Id = "t18", DocKey = "t18-doc";
    private SharedMasterRig _rig = new();

    public void Dispose() => _rig.Dispose();

    /// <summary>單據：草稿 → 已確認 ⇄ 變更中 → 已取消。<paramref name="amending"/> 是變更中狀態的 amending 值（JSON）。</summary>
    private static JsonObject Package(int formatVersion = 18, string amending = """{ "reasonRequired": true }""") =>
        JsonNode.Parse($$"""
        {
          "format": "formwright-app", "formatVersion": {{formatVersion}},
          "manifest": { "id": "{{Id}}", "version": "1.0.0", "name": { "zh-TW": "變更狀態測試" } },
          "modules": [
            { "code": "doc", "key": "{{DocKey}}", "name": { "zh-TW": "單據" }, "kind": "standalone", "titleField": "title",
              "blocks": [ { "code": "main", "label": { "zh-TW": "表頭" }, "fields": [
                { "code": "title", "type": "text", "label": { "zh-TW": "單號" }, "config": { "required": true } },
                { "code": "status", "type": "enum", "label": { "zh-TW": "狀態" }, "config": {},
                  "options": [ { "code": "draft", "label": { "zh-TW": "草稿" } }, { "code": "confirmed", "label": { "zh-TW": "已確認" } },
                               { "code": "changing", "label": { "zh-TW": "變更中" } }, { "code": "void", "label": { "zh-TW": "作廢" } } ] }
              ] } ],
              "permissions": [] }
          ],
          "workflows": [
            { "module": "doc", "statusField": "status", "initial": "draft",
              "states": [ { "option": "draft" }, { "option": "confirmed" },
                          { "option": "changing", "editable": true, "amending": {{amending}} },
                          { "option": "void", "readOnly": true, "cancelled": true } ],
              "transitions": [ { "from": "draft", "to": "confirmed", "groups": [] }, { "from": "confirmed", "to": "changing", "groups": [] },
                               { "from": "changing", "to": "confirmed", "groups": [] }, { "from": "changing", "to": "void", "groups": [] } ] }
          ]
        }
        """)!.AsObject();

    private Task<HttpResponseMessage> ImportRawAsync(JsonObject p) =>
        _rig.Admin.PostAsync($"{SharedMasterRig.Apps}/packages/import", new StringContent(p.ToJsonString(), Encoding.UTF8, "application/json"));

    private async Task OpenAsync(JsonObject p)
    {
        await _rig.ImportAsync(p.ToJsonString());
        await _rig.OpenOkAsync(Id, new { groupMap = new Dictionary<string, object>() });
    }

    private long Option(string code) => _rig.Db(db => db.Set<AppOption>().Single(o => o.Name == $"doc.{code}").OptionId);

    private Workflow WorkflowOf() => _rig.Db(db =>
    {
        var moduleId = db.Set<Module>().Single(m => m.Key == DocKey).Id;
        return db.Set<Workflow>().Single(w => w.ModuleId == moduleId);
    });

    /// <summary>設計器存檔：以目前狀態機為底，<paramref name="changing"/> 換掉變更中狀態物件，<paramref name="extra"/> 加轉移。</summary>
    private async Task<HttpResponseMessage> DesignerSaveAsync(object changing, params object[] extra)
    {
        var wf = WorkflowOf();
        long draft = Option("draft"), confirmed = Option("confirmed"), ch = Option("changing"), v = Option("void");
        var transitions = new List<object>
        {
            new { from = draft, to = confirmed, groupIds = Array.Empty<long>() },
            new { from = confirmed, to = ch, groupIds = Array.Empty<long>() },
            new { from = ch, to = confirmed, groupIds = Array.Empty<long>() },
            new { from = ch, to = v, groupIds = Array.Empty<long>() },
        };
        transitions.AddRange(extra);
        return await _rig.Admin.PutAsJsonAsync($"{Base}/modules/{DocKey}/workflow", new
        {
            statusFieldId = wf.StatusFieldId, initialOptionId = draft,
            states = new object[]
            {
                new { optionId = draft }, new { optionId = confirmed }, changing,
                new { optionId = v, readOnly = true, cancelled = true },
            },
            transitions,
        });
    }

    [Fact]
    public async Task DesignerSave_AmendingNotEditable_400_NamesState()
    {
        await OpenAsync(Package());
        var res = await DesignerSaveAsync(new { optionId = Option("changing"), amending = true });
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("變更狀態「變更中」必須同時標成可編輯");
    }

    [Fact]
    public async Task DesignerSave_ValidAmending_RoundTrips()
    {
        await OpenAsync(Package());
        var ch = Option("changing");
        var ok = await DesignerSaveAsync(new { optionId = ch, editable = true, amending = new { reasonRequired = true } });
        ok.StatusCode.Should().Be(HttpStatusCode.OK, await ok.Content.ReadAsStringAsync());
        JsonElement State(JsonElement api) => api.GetProperty("states").EnumerateArray().Single(s => s.GetProperty("optionId").GetInt64() == ch);
        var api = await JsonOf(await _rig.Admin.GetAsync($"{Base}/modules/{DocKey}/workflow"));
        State(api).GetProperty("amending").GetProperty("reasonRequired").GetBoolean().Should().BeTrue();

        (await DesignerSaveAsync(new { optionId = ch, editable = true, amending = true })).StatusCode.Should().Be(HttpStatusCode.OK);
        api = await JsonOf(await _rig.Admin.GetAsync($"{Base}/modules/{DocKey}/workflow"));
        State(api).GetProperty("amending").ValueKind.Should().Be(JsonValueKind.True);
        WorkflowOf().AmendingOf(ch).Should().Be(new AmendingFlag(false));

        // 其他狀態沒有 amending 鍵
        api.GetProperty("states").EnumerateArray().Single(s => s.GetProperty("optionId").GetInt64() == Option("draft"))
            .TryGetProperty("amending", out _).Should().BeFalse();
    }

    [Fact]
    public async Task DesignerSave_EntryNeedsApproval_400()
    {
        // 進入變更的轉移掛簽核：簽核目標不能是可編輯狀態，而變更狀態必為可編輯 → 擋下（設計 §4.2，固定現況）
        await OpenAsync(Package());
        var ch = Option("changing");
        var res = await DesignerSaveAsync(new { optionId = ch, editable = true, amending = true },
            new { from = Option("draft"), to = ch, groupIds = Array.Empty<long>(), approval = new { required = true, noMatch = "direct" } });
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Format17_WithAmending_Rejected()
    {
        var res = await ImportRawAsync(Package(formatVersion: 17));
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("formatVersion 18 才支援 amending");
    }

    [Fact]
    public async Task Format18_AmendingNotEditable_Rejected()
    {
        var p = Package();
        p["workflows"]![0]!["states"]![2]!.AsObject().Remove("editable");
        var res = await ImportRawAsync(p);
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("變更狀態「changing」必須同時標成可編輯");
    }

    [Theory]
    [InlineData("""{ "reasonRequired": true }""", "object")]
    [InlineData("true", "true")]
    public async Task Format18_Amending_ImportExportRoundTrip(string amending, string expected)
    {
        await OpenAsync(Package(amending: amending));
        WorkflowOf().AmendingOf(Option("changing")).Should().Be(new AmendingFlag(expected == "object"));
        var (package, _) = await _rig.ExportAsync(Id);
        package.GetProperty("formatVersion").GetInt32().Should().Be(AppPackageData.CurrentFormatVersion);
        var states = package.GetProperty("workflows")[0].GetProperty("states").EnumerateArray().ToList();
        var a = states.Single(s => s.GetProperty("option").GetString() == "changing").GetProperty("amending");
        if (expected == "object") a.GetProperty("reasonRequired").GetBoolean().Should().BeTrue();
        else a.ValueKind.Should().Be(JsonValueKind.True);
        states.Single(s => s.GetProperty("option").GetString() == "draft").TryGetProperty("amending", out _).Should().BeFalse();

        // 匯出的檔案在另一個空系統開啟，amending 仍在
        _rig.Dispose();
        _rig = new SharedMasterRig();
        await OpenAsync(JsonNode.Parse(package.GetRawText())!.AsObject());
        WorkflowOf().AmendingOf(Option("changing")).Should().Be(new AmendingFlag(expected == "object"));
    }

    [Fact]
    public async Task Schema_ExposesAmendingState()
    {
        await OpenAsync(Package());
        var schema = await JsonOf(await _rig.Admin.GetAsync($"{Base}/modules/{DocKey}/schema"));
        var states = schema.GetProperty("workflow").GetProperty("states").EnumerateArray().ToList();
        var ch = states.Single(s => s.GetProperty("value").GetString() == $"opt_{Option("changing")}");
        ch.GetProperty("amending").GetBoolean().Should().BeTrue();
        ch.GetProperty("amendReasonRequired").GetBoolean().Should().BeTrue();
        states.Single(s => s.GetProperty("value").GetString() == $"opt_{Option("draft")}").GetProperty("amending").GetBoolean().Should().BeFalse();
    }
}
