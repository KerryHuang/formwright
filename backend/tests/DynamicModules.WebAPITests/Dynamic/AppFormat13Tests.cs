using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 套件格式 13 的取消類狀態（pb1 設計 D-04、D-05、TD-01；驗收 PB1-16、PB1-17）：舊格式帶 cancelled 整份拒絕、
/// 取消類要唯讀且不能是起始狀態、開啟時帶進狀態機、匯出往返；升級時狀態已有記錄就不能改 cancelled（預覽標成不能勾）。
/// </summary>
[Trait("Category", "Postgres")]
public class AppFormat13Tests : IDisposable
{
    private const string Id = "t13", DocKey = "t13-doc";
    private SharedMasterRig _rig = new();

    public void Dispose() => _rig.Dispose();

    /// <summary>單據：草稿 → 作廢（唯讀）。<paramref name="voidState"/> 是作廢狀態物件的其餘屬性。</summary>
    private static JsonObject Package(int formatVersion = 13, string voidState = """ "readOnly": true, "cancelled": true """, string initial = "draft") =>
        JsonNode.Parse($$"""
        {
          "format": "formwright-app", "formatVersion": {{formatVersion}},
          "manifest": { "id": "{{Id}}", "version": "1.0.0", "name": { "zh-TW": "取消類測試" } },
          "modules": [
            { "code": "doc", "key": "{{DocKey}}", "name": { "zh-TW": "單據" }, "kind": "standalone", "titleField": "title",
              "blocks": [ { "code": "main", "label": { "zh-TW": "表頭" }, "fields": [
                { "code": "title", "type": "text", "label": { "zh-TW": "單號" }, "config": { "required": true } },
                { "code": "status", "type": "enum", "label": { "zh-TW": "狀態" }, "config": {},
                  "options": [ { "code": "draft", "label": { "zh-TW": "草稿" } }, { "code": "void", "label": { "zh-TW": "作廢" } } ] }
              ] } ],
              "permissions": [] }
          ],
          "workflows": [
            { "module": "doc", "statusField": "status", "initial": "{{initial}}",
              "states": [ { "option": "draft" }, { "option": "void", {{voidState}} } ],
              "transitions": [ { "from": "draft", "to": "void", "groups": [] } ] }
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

    private static JsonObject VoidState(JsonObject p) =>
        p["workflows"]![0]!["states"]!.AsArray().Single(s => (string?)s!["option"] == "void")!.AsObject();

    // ---- 格式 ----

    [Fact]
    public async Task Format12_WithCancelled_Rejected()
    {
        // PB1-17
        var res = await ImportRawAsync(Package(formatVersion: 12));
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("cancelled");
    }

    [Fact]
    public async Task Format13_CancelledNotReadOnly_Rejected()
    {
        // PB1-16
        var res = await ImportRawAsync(Package(voidState: """ "cancelled": true """));
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("取消類狀態必須同時是唯讀狀態");
    }

    [Fact]
    public async Task Format13_InitialCancelled_Rejected()
    {
        var res = await ImportRawAsync(Package(initial: "void"));
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("起始狀態不能是取消類狀態");
    }

    [Fact]
    public async Task Format13_CancelledReadOnly_Installs()
    {
        await OpenAsync(Package());
        var wf = WorkflowOf();
        wf.IsCancelledState(Option("void")).Should().BeTrue();
        wf.IsCancelledState(Option("draft")).Should().BeFalse();
        var api = await JsonOf(await _rig.Admin.GetAsync($"{Base}/modules/{DocKey}/workflow"));
        api.GetProperty("states").EnumerateArray().Single(s => s.GetProperty("optionId").GetInt64() == Option("void"))
            .GetProperty("cancelled").GetBoolean().Should().BeTrue();
    }

    // ---- 匯出 ----

    [Fact]
    public async Task Export_Cancelled_RoundTrip()
    {
        await OpenAsync(Package());
        var (package, _) = await _rig.ExportAsync(Id);
        package.GetProperty("formatVersion").GetInt32().Should().Be(AppPackageData.CurrentFormatVersion);
        var states = package.GetProperty("workflows")[0].GetProperty("states").EnumerateArray().ToList();
        states.Single(s => s.GetProperty("option").GetString() == "void").GetProperty("cancelled").GetBoolean().Should().BeTrue();
        states.Single(s => s.GetProperty("option").GetString() == "draft").TryGetProperty("cancelled", out _)
            .Should().BeFalse("false 寫成省略（同 editable）");

        // 匯出的檔案在另一個空系統開啟，cancelled 仍在
        _rig.Dispose();
        _rig = new SharedMasterRig();
        await OpenAsync(JsonNode.Parse(package.GetRawText())!.AsObject());
        WorkflowOf().IsCancelledState(Option("void")).Should().BeTrue();
    }

    // ---- 升級（D-05） ----

    private async Task NewVersionAsync(Action<JsonObject> change, JsonObject v1)
    {
        var p = v1.DeepClone().AsObject();
        p["manifest"]!["version"] = "1.1.0";
        change(p);
        var res = await ImportRawAsync(p);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    private async Task<JsonElement> PreviewAsync()
    {
        var res = await _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/{Id}/upgrade/preview", new { });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private static JsonElement Item(JsonElement preview, string id) =>
        preview.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == id);

    /// <summary>建一筆記錄，直接把狀態寫成 state。</summary>
    private async Task RecordAsync(string state)
    {
        var status = _rig.FieldKey(Id, "doc.status");
        var created = await _rig.CreateRecordAsync(_rig.Admin, DocKey, new Dictionary<string, object> { [_rig.FieldKey(Id, "doc.title")] = "D-1" });
        var id = created.GetProperty("id").GetInt64();
        var option = Option(state);
        _rig.Db(db =>
        {
            var r = db.Set<Record>().Single(x => x.Id == id);
            var values = JsonNode.Parse(r.ValuesJson)!.AsObject();
            values[status] = $"opt_{option}";
            r.ValuesJson = values.ToJsonString();
        });
    }

    [Fact]
    public async Task Upgrade_CancelledChangedWithRecords_IsDataAffectingAndUncheckable()
    {
        var v1 = Package(voidState: """ "readOnly": true """);
        await OpenAsync(v1);
        await NewVersionAsync(p => VoidState(p)["cancelled"] = true, v1);
        await RecordAsync("void");

        var item = Item(await PreviewAsync(), "state:doc.void");
        item.GetProperty("applicable").GetBoolean().Should().BeFalse();
        item.GetProperty("defaultSelected").GetBoolean().Should().BeFalse();
        item.GetProperty("reason").GetString().Should().Be("cancelledInUse");
        item.GetProperty("affectedRecords").GetInt32().Should().Be(1);
        item.GetProperty("properties").EnumerateArray().Select(x => x.GetProperty("name").GetString()).Should().Contain("cancelled");
    }

    [Fact]
    public async Task Upgrade_CancelledChangedWithRecords_ApplyRejected()
    {
        var v1 = Package(voidState: """ "readOnly": true """);
        await OpenAsync(v1);
        await NewVersionAsync(p => VoidState(p)["cancelled"] = true, v1);
        await RecordAsync("void");

        // 直接送被擋的項目：套用時同樣被 D-05 擋，狀態機不變
        var preview = await PreviewAsync();
        var res = await _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/{Id}/upgrade",
            new { token = preview.GetProperty("token").GetString(), items = new[] { "state:doc.void" } });
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await res.Content.ReadAsStringAsync());
        (await res.Content.ReadAsStringAsync()).Should().Contain("state:doc.void");
        WorkflowOf().IsCancelledState(Option("void")).Should().BeFalse();
    }

    [Fact]
    public async Task Upgrade_CancelledChangedNoRecords_Applies()
    {
        var v1 = Package(voidState: """ "readOnly": true """);
        await OpenAsync(v1);
        await NewVersionAsync(p => VoidState(p)["cancelled"] = true, v1);
        await RecordAsync("draft");

        var preview = await PreviewAsync();
        var item = Item(preview, "state:doc.void");
        item.GetProperty("applicable").GetBoolean().Should().BeTrue();
        item.GetProperty("defaultSelected").GetBoolean().Should().BeTrue();
        var res = await _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/{Id}/upgrade",
            new { token = preview.GetProperty("token").GetString(), items = new[] { "state:doc.void" } });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync() + _rig.LastError());
        WorkflowOf().IsCancelledState(Option("void")).Should().BeTrue();
    }
}
