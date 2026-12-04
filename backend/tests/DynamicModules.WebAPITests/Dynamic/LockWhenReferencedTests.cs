using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using L = DynamicModules.WebAPITests.Dynamic.AppTestPackagesLookup;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>被引用後鎖欄位 lockWhenReferenced（s2g1 C-04）。查引用走索引，所以進 PostgreSQL 雙跑集。</summary>
[Trait("Category", "Postgres")]
public class LockWhenReferencedTests : PartnerEventTestKit
{
    private async Task<long> MeasureAsync(string name)
    {
        var key = await KeyAsync(L.Measure, "name");
        return Rows(L.Measure).Single(r => r.Values.GetProperty(key).GetString() == name).Id;
    }

    private Task<long> ThingAsync(long baseMeasure, string name = "X") =>
        CreateAsync(L.Thing, new() { ["name"] = name, ["baseMeasure"] = baseMeasure });

    private static async Task<string> BodyAsync(HttpResponseMessage res, HttpStatusCode expected)
    {
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(expected, body);
        return body;
    }

    private async Task DeleteRecordAsync(long id)
    {
        var version = (await RecordAsync(id)).GetProperty("rowVersion").GetString();
        var res = await Admin.DeleteAsync($"{Base}/records/{id}?rowVersion={version}");
        res.IsSuccessStatusCode.Should().BeTrue(await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Any_NotReferenced_CanChange()
    {
        await L.ImportBothAsync(Admin);
        var a = await MeasureAsync("甲");
        await BodyAsync(await UpdateAsync(a, new() { ["places"] = 2 }, L.Measure), HttpStatusCode.OK);
    }

    [Fact]
    public async Task Any_ReferencedByThingBaseMeasure_409_MessageNamesModuleAndField()
    {
        await L.ImportBothAsync(Admin);
        var a = await MeasureAsync("甲");
        await ThingAsync(a);
        var body = await BodyAsync(await UpdateAsync(a, new() { ["places"] = 2 }, L.Measure), HttpStatusCode.Conflict);
        JsonDocument.Parse(body).RootElement.GetProperty("message").GetString().Should().Be("「甲」已經被「thing」使用，不能改「places」");
        // 沒鎖的欄位照改；送回原值不算改
        await BodyAsync(await UpdateAsync(a, new() { ["name"] = "甲2", ["places"] = 0 }, L.Measure), HttpStatusCode.OK);
    }

    [Fact]
    public async Task Any_ReferencedOnlyByDeletedRecord_CanChange()
    {
        await L.ImportBothAsync(Admin);
        var a = await MeasureAsync("甲");
        await DeleteRecordAsync(await ThingAsync(a));
        await BodyAsync(await UpdateAsync(a, new() { ["places"] = 2 }, L.Measure), HttpStatusCode.OK);
    }

    [Fact]
    public async Task Any_SameModuleOtherRecordReference_Locks()
    {
        await L.ImportBothAsync(Admin);
        var a = await MeasureAsync("甲");
        var b = await MeasureAsync("乙");
        await BodyAsync(await UpdateAsync(b, new() { ["parentMeasure"] = a }, L.Measure), HttpStatusCode.OK);
        await BodyAsync(await UpdateAsync(a, new() { ["places"] = 2 }, L.Measure), HttpStatusCode.Conflict);
        await DeleteRecordAsync(b);
        await BodyAsync(await UpdateAsync(a, new() { ["places"] = 2 }, L.Measure), HttpStatusCode.OK);
    }

    [Fact]
    public async Task Any_DetailChildReferenceDoesNotCount()
    {
        var master = L.Node(L.Master());
        L.FieldOf(master, "thing", "name")["config"]!["lockWhenReferenced"] = true;
        await L.ImportBothAsync(Admin, master.ToJsonString());
        var a = await MeasureAsync("甲");
        var thing = await CreateAsync(L.Thing, new() { ["name"] = "X", ["baseMeasure"] = a },
            new() { [L.ThingAlt] = [new() { ["measure"] = await MeasureAsync("乙"), ["factor"] = 2 }] });
        await BodyAsync(await UpdateAsync(thing, new() { ["name"] = "Y" }, L.Thing), HttpStatusCode.OK);
    }

    [Fact]
    public async Task List_LogReferencesThing_409()
    {
        await L.ImportBothAsync(Admin);
        var a = await MeasureAsync("甲");
        var b = await MeasureAsync("乙");
        var thing = await ThingAsync(a);
        await BodyAsync(await UpdateAsync(thing, new() { ["baseMeasure"] = b }, L.Thing), HttpStatusCode.OK);
        await CreateAsync(L.Log, new() { ["thing"] = thing });
        var body = await BodyAsync(await UpdateAsync(thing, new() { ["baseMeasure"] = a }, L.Thing), HttpStatusCode.Conflict);
        body.Should().Contain("已經被「log」使用，不能改「baseMeasure」");
    }

    [Fact]
    public async Task List_PartnerAppNotOpen_Ignored()
    {
        await L.ImportOkAsync(Admin, L.Master());
        var other = L.Node($$"""
            { "format": "formwright-app", "formatVersion": 19,
              "manifest": { "id": "test-lk-other", "version": "1.0.0", "name": { "zh-TW": "只依賴主檔" },
                "requires": { "apps": [], "entities": [], "masters": [ { "id": "{{L.MasterId}}", "modules": ["measure", "thing", "thing-alt"] } ] } },
              "groups": [],
              "modules": [ { "code": "memo", "key": "lk-memo", "name": { "zh-TW": "memo" }, "kind": "standalone", "titleField": "no",
                "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [ { "code": "no", "type": "text", "label": { "zh-TW": "no" }, "config": {} } ] } ] } ] }
            """);
        await L.ImportOkAsync(Admin, other.ToJsonString());
        await OpenAsync("test-lk-other");
        var a = await MeasureAsync("甲");
        var thing = await ThingAsync(a);
        await BodyAsync(await UpdateAsync(thing, new() { ["baseMeasure"] = await MeasureAsync("乙") }, L.Thing), HttpStatusCode.OK);
    }

    [Fact]
    public async Task EventSet_ChangesLockedField_WholeRequestRolledBack()
    {
        var doc = L.Node(L.DocApp());
        var fields = doc["modules"]![0]!["blocks"]![0]!["fields"]!.AsArray();
        fields.Add(JsonNode.Parse($$"""{ "code": "target", "type": "reference", "label": { "zh-TW": "target" }, "config": { "refTarget": { "kind": "module", "key": "thing", "app": "{{L.MasterId}}" } } }"""));
        fields.Add(JsonNode.Parse($$"""{ "code": "newMeasure", "type": "reference", "label": { "zh-TW": "newMeasure" }, "config": { "refTarget": { "kind": "module", "key": "measure", "app": "{{L.MasterId}}" } } }"""));
        doc["events"]!.AsArray().Add(JsonNode.Parse($$"""
            { "code": "lk-doc-rebase", "name": { "zh-TW": "改基準" }, "active": true, "source": "doc",
              "trigger": { "on": "transition", "from": ["posted"], "to": "cancelled" },
              "effects": [ { "code": "rebase", "kind": "update", "target": "{{L.MasterId}}/thing", "via": "doc.target",
                "set": [ { "to": "{{L.MasterId}}/thing.baseMeasure", "from": { "side": "header", "field": "doc.newMeasure" } } ] } ] }
            """));
        await L.ImportBothAsync(Admin, doc: doc.ToJsonString());
        var a = await MeasureAsync("甲");
        var b = await MeasureAsync("乙");
        var thing = await ThingAsync(a);
        await CreateAsync(L.Log, new() { ["thing"] = thing });
        var id = await CreateAsync(L.Doc, new() { ["no"] = "D1", ["target"] = thing, ["newMeasure"] = b });
        await BodyAsync(await SetStatusAsync(L.Doc, id, "posted"), HttpStatusCode.OK);
        var body = await BodyAsync(await SetStatusAsync(L.Doc, id, "cancelled"), HttpStatusCode.Conflict);
        body.Should().Contain("不能改「baseMeasure」");
        var status = await KeyAsync(L.Doc, "status");
        (await RecordAsync(id)).GetProperty("values").GetProperty(status).GetString().Should().Be(await OptionAsync(L.Doc, "status", "posted"));
    }

    [Fact]
    public async Task GetRecord_ReturnsLockedByReference()
    {
        await L.ImportBothAsync(Admin);
        var a = await MeasureAsync("甲");
        var places = await KeyAsync(L.Measure, "places");
        var before = await RecordAsync(a);
        (before.TryGetProperty("lockedByReference", out var none) && none.ValueKind != JsonValueKind.Null).Should().BeFalse();
        await ThingAsync(a);
        (await RecordAsync(a)).GetProperty("lockedByReference").EnumerateArray().Select(x => x.GetString()).Should().Equal(places);
    }

    [Fact]
    public async Task ReaderCannotReadReferencingModule_SaysOtherRecords()
    {
        await L.ImportBothAsync(Admin);
        var a = await MeasureAsync("甲");
        await ThingAsync(a);
        Db(db =>
        {
            var group = db.Set<PermissionGroup>().Single(g => g.Key == "sales").Id;
            var code = db.Set<Module>().Single(m => m.Key == L.Measure).ProgramCode;
            db.Set<GroupProgramPrivilege>().Add(new GroupProgramPrivilege
                { GroupId = group, ProgramCode = code, CanRead = true, CanAdd = true, CanEdit = true, CanDelete = true });
            return 0;
        });
        var sales = App.AsUser("sales01");
        var f = await FieldsByLabel(Admin, L.Measure);
        var rv = (await RecordAsync(a)).GetProperty("rowVersion").GetString();
        var res = await sales.PutAsJsonAsync($"{Base}/records/{a}", new { values = new Dictionary<string, object> { [f["places"]] = 2 }, rowVersion = rv });
        var body = await BodyAsync(res, HttpStatusCode.Conflict);
        body.Should().Contain("已經被「其他記錄」使用").And.NotContain("「thing」");
    }

    [Fact]
    public async Task Designer_ChangeOrRemove_400_OmitKeeps()
    {
        await L.ImportBothAsync(Admin);
        var module = await JsonOf(await Admin.GetAsync($"{Base}/modules/{L.Measure}"));
        var block = module.GetProperty("blocks")[0];
        var field = block.GetProperty("fields").EnumerateArray().Single(x => x.GetProperty("label").GetProperty("zh-TW").GetString() == "places");
        Task<HttpResponseMessage> Save(JsonNode config) => Admin.PutAsJsonAsync($"{Base}/fields/{field.GetProperty("id").GetInt64()}", new
        {
            blockId = block.GetProperty("id").GetInt64(), type = field.GetProperty("type"),
            label = field.GetProperty("label"), config
        });
        var original = JsonNode.Parse(field.GetProperty("config").GetRawText())!.AsObject();
        original["lockWhenReferenced"]!.GetValueKind().Should().Be(JsonValueKind.True);

        var omitted = original.DeepClone().AsObject();
        omitted.Remove("lockWhenReferenced");
        var kept = await BodyAsync(await Save(omitted), HttpStatusCode.OK);
        JsonDocument.Parse(kept).RootElement.GetProperty("config").GetProperty("lockWhenReferenced").GetBoolean().Should().BeTrue();

        var changed = original.DeepClone().AsObject();
        changed["lockWhenReferenced"] = new JsonArray("x/y.z");
        (await BodyAsync(await Save(changed), HttpStatusCode.BadRequest)).Should().Contain("這個設定由積木包宣告，設計器不能修改");

        var added = await Admin.PostAsJsonAsync($"{Base}/modules/{L.Measure}/fields", new
        {
            blockId = block.GetProperty("id").GetInt64(), type = "text", label = new Dictionary<string, string> { ["zh-TW"] = "新欄位" },
            config = new { lockWhenReferenced = true }
        });
        (await BodyAsync(added, HttpStatusCode.BadRequest)).Should().Contain("這個設定由積木包宣告，設計器不能修改");
    }

    [Fact]
    public async Task Format18_WithLockWhenReferenced_Rejected()
    {
        var p = L.Node(L.Master(18));
        p.Remove("checks");
        p.Remove("seedRecords");
        (await RejectedAsync(p.ToJsonString())).Should().Contain("formatVersion 19 才支援 config.lockWhenReferenced");
    }

    [Theory]
    [InlineData("false")]
    [InlineData("[]")]
    [InlineData("\"x\"")]
    [InlineData("[ \"nofield\" ]")]
    public async Task Package_BadShape_Rejected(string value)
    {
        var p = L.Node(L.Master());
        L.FieldOf(p, "measure", "places")["config"]!["lockWhenReferenced"] = JsonNode.Parse(value);
        (await RejectedAsync(p.ToJsonString())).Should().Contain("config.lockWhenReferenced");
    }

    [Fact]
    public async Task ImportExport_RoundTrip()
    {
        await L.ImportBothAsync(Admin);
        var res = await Admin.GetAsync($"{Apps}/{L.MasterId}/export");
        var body = await BodyAsync(res, HttpStatusCode.OK);
        var exported = JsonNode.Parse(body)!.AsObject();
        var package = (exported["modules"] is null ? exported["package"] : exported)!.AsObject();
        L.FieldOf(package, "measure", "places")["config"]!["lockWhenReferenced"]!.ToJsonString().Should().Be("true");
        L.FieldOf(package, "thing", "baseMeasure")["config"]!["lockWhenReferenced"]!.ToJsonString().Should().Be("[\"test-lk-doc/log.thing\"]");
    }
}
