using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Dynamic.DataFeedService;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.TestSupport;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using L = DynamicModules.WebAPITests.Dynamic.AppTestPackagesLookup;
using S = DynamicModules.WebAPITests.Dynamic.AppTestPackagesS4p2;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// #280：被引用鎖定的 409 訊息只在操作者讀得到那筆記錄（讀取權、資料範圍、標題欄位可見）時帶標題，否則用 Id；
/// 使用它的模組讀不到時不帶模組名稱。事件以系統身分寫入時照按下動作的人判斷。守衛照擋。資料虛構。
/// </summary>
public sealed class ReferenceLockTitleTests : PartnerEventTestKit
{
    private const string SecretNote = "祕密換算備註";
    private const string SecretThing = "祕密品項名稱";
    private const string HiddenField = "沒有權限查看的欄位";

    private static async Task<string> BodyAsync(HttpResponseMessage res, HttpStatusCode expected)
    {
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(expected, body);
        return body;
    }

    private static string Message(string body) => JsonDocument.Parse(body).RootElement.GetProperty("message").GetString()!;

    private async Task<long> MeasureAsync(string name)
    {
        var key = await KeyAsync(L.Measure, "name");
        return Rows(L.Measure).Single(r => r.Values.GetProperty(key).GetString() == name).Id;
    }

    private async Task<long> AltIdAsync(long thing)
    {
        var parent = await KeyAsync(L.ThingAlt, "thing");
        return Rows(L.ThingAlt).Single(r => r.Values.GetProperty(parent).ToString() == thing.ToString()).Id;
    }

    private async Task HideFromSalesAsync(string module, string field)
    {
        var key = await KeyAsync(module, field);
        Db(db =>
        {
            var id = db.Set<Field>().Single(f => f.Key == key).Id;
            var group = db.Set<PermissionGroup>().Single(g => g.Key == "sales");
            db.Set<FieldPermission>().Add(new FieldPermission { GroupId = group.Id, FieldId = id, Access = FieldAccess.Hidden });
            return db.SaveForTests();
        });
    }

    private void OwnScopeOnly(params string[] modules) => Db(db =>
    {
        foreach (var module in modules)
        {
            var moduleId = db.Set<Module>().Single(m => m.Key == module).Id;
            foreach (var group in db.Set<PermissionGroup>().Where(g => g.Key != "mis").ToList())
                db.Set<ModuleDataScope>().Add(new ModuleDataScope { ModuleId = moduleId, GroupId = group.Id, Scope = DataScope.Own });
        }
        return 0;
    });

    /// <summary>品項 X（基準甲）帶一列換算乙（備註是祕密），單據明細用了「X＋乙」，這列就算被使用。回傳 (X, 換算列)。</summary>
    private async Task<(long Thing, long Alt)> UsedAltAsync()
    {
        await L.ImportBothAsync(Admin);
        var a = await MeasureAsync("甲");
        var b = await MeasureAsync("乙");
        var thing = await CreateAsync(L.Thing, new() { ["name"] = "X", ["baseMeasure"] = a },
            new() { [L.ThingAlt] = [new() { ["measure"] = b, ["factor"] = 12, ["active"] = true, ["note"] = SecretNote }] });
        await CreateAsync(L.Doc, new() { ["no"] = "D0" }, new() { [L.Line] = [new() { ["thing"] = thing, ["measure"] = b, ["qty"] = 1 }] });
        return (thing, await AltIdAsync(thing));
    }

    /// <summary>從品項表單刪除或改換算列（明細列）。</summary>
    private async Task<HttpResponseMessage> SaveAltAsync(HttpClient client, long thing, long alt, Dictionary<string, object?> values, bool delete)
    {
        var record = await RecordAsync(thing);
        var version = record.GetProperty("details").GetProperty(L.ThingAlt).EnumerateArray()
            .Single(r => r.GetProperty("id").GetInt64() == alt).GetProperty("rowVersion").GetString();
        var f = await FieldsByLabel(Admin, L.ThingAlt);
        return await client.PutAsJsonAsync($"{Base}/records/{thing}", new Dictionary<string, object?>
        {
            ["values"] = new Dictionary<string, object>(),
            ["rowVersion"] = record.GetProperty("rowVersion").GetString(),
            ["details"] = new Dictionary<string, object>
            {
                [L.ThingAlt] = new[]
                {
                    new Dictionary<string, object?>
                    {
                        ["id"] = alt, ["rowVersion"] = version, ["_delete"] = delete,
                        ["values"] = values.ToDictionary(kv => f[kv.Key], kv => kv.Value)
                    }
                }
            }
        });
    }

    /// <summary>手動從品項表單刪除或改用過的換算列：守衛照擋，標題欄位被隱藏的人看不到換算列的標題。</summary>
    [Theory]
    [InlineData("admin", true)]
    [InlineData("allVisible", true)]
    [InlineData("titleHidden", false)]
    public async Task UsedLookupRow_DeleteOrChange_TitleOnlyWhenVisible(string access, bool showsTitle)
    {
        var (thing, alt) = await UsedAltAsync();
        var d = await CreateAsync(L.Measure, new() { ["code"] = "D", ["name"] = "丁", ["places"] = 0 });
        Grant(L.Thing, L.ThingAlt, L.Measure);
        if (access == "titleHidden") await HideFromSalesAsync(L.ThingAlt, "note");
        var client = access == "admin" ? Admin : App.AsUser("sales01");

        var deleted = Message(await BodyAsync(await SaveAltAsync(client, thing, alt, new(), true), HttpStatusCode.Conflict));
        var changed = Message(await BodyAsync(await SaveAltAsync(client, thing, alt, new() { ["measure"] = d }, false), HttpStatusCode.Conflict));

        // 刪除時這列在寫入階段已讀不到，一律用 Id
        deleted.Should().Contain($"「{alt}」").And.Contain("不能刪除").And.NotContain(SecretNote);
        changed.Should().Contain("不能改「measure」");
        if (showsTitle) changed.Should().Contain($"「{SecretNote}」");
        else changed.Should().NotContain(SecretNote).And.Contain($"「{alt}」");
        Rows(L.ThingAlt).Should().ContainSingle(r => r.Id == alt);
    }

    /// <summary>
    /// log 的 rateFactor 以品項查 rate（非明細的查表來源）；單據作廢時事件把 doc.rate 指的那列改成另一個品項（系統身分寫入）。
    /// </summary>
    private static string RateDoc()
    {
        var doc = L.Node(L.DocApp());
        L.FieldOf(doc, "log", "factor")["config"] = JsonNode.Parse(
            """{ "scale": 6, "lookup": { "module": "rate", "match": [ { "field": "rate.thing", "eq": "thing" } ], "value": "rate.factor" } }""");
        var fields = doc["modules"]![0]!["blocks"]![0]!["fields"]!.AsArray();
        fields.Add(JsonNode.Parse("""{ "code": "rate", "type": "reference", "label": { "zh-TW": "rate" }, "config": { "refTarget": { "kind": "module", "key": "rate" } } }"""));
        fields.Add(JsonNode.Parse($$"""{ "code": "newThing", "type": "reference", "label": { "zh-TW": "newThing" }, "config": { "refTarget": { "kind": "module", "key": "thing", "app": "{{L.MasterId}}" } } }"""));
        doc["events"]!.AsArray().Add(JsonNode.Parse("""
            { "code": "lk-doc-rerate", "name": { "zh-TW": "改費率" }, "active": true, "source": "doc",
              "trigger": { "on": "transition", "from": ["posted"], "to": "cancelled" },
              "effects": [ { "code": "rerate", "kind": "update", "target": "rate", "via": "doc.rate",
                "set": [ { "to": "rate.thing", "from": { "side": "header", "field": "doc.newThing" } } ] } ] }
            """));
        return doc.ToJsonString();
    }

    /// <summary>
    /// 事件回寫改到用過的查表列（rate）：整筆擋下；事件以系統身分寫入，但訊息帶不帶那列的標題照作廢單據的人判斷
    /// （讀不到 rate、資料範圍外、標題欄位被隱藏都不帶）。
    /// </summary>
    [Theory]
    [InlineData("admin", true)]
    [InlineData("allVisible", true)]
    [InlineData("titleHidden", false)]
    [InlineData("noRead", false)]
    [InlineData("outOfScope", false)]
    public async Task UsedLookupRow_EventWriteback_TitleByOperator(string access, bool showsTitle)
    {
        await L.ImportBothAsync(Admin, doc: RateDoc());
        var a = await MeasureAsync("甲");
        var x = await CreateAsync(L.Thing, new() { ["name"] = "X", ["baseMeasure"] = a });
        var y = await CreateAsync(L.Thing, new() { ["name"] = "Y", ["baseMeasure"] = a });
        var rate = await CreateAsync(L.Rate, new() { ["thing"] = x, ["factor"] = 2, ["note"] = SecretNote });
        await CreateAsync(L.Log, new() { ["thing"] = x });
        var id = await CreateAsync(L.Doc, new() { ["no"] = "D1", ["rate"] = rate, ["newThing"] = y });
        await BodyAsync(await SetStatusAsync(L.Doc, id, "posted"), HttpStatusCode.OK);
        Grant(L.Doc, L.Line, L.Log, L.Thing, L.Measure);
        if (access != "noRead") Grant(L.Rate);
        if (access == "titleHidden") await HideFromSalesAsync(L.Rate, "note");
        if (access == "outOfScope") OwnScopeOnly(L.Rate);

        var res = await SetStatusAsync(L.Doc, id, "cancelled", access == "admin" ? Admin : App.AsUser("sales01"));

        var message = Message(await BodyAsync(res, HttpStatusCode.Conflict));
        // #637：看不到那列（讀不到模組、資料範圍外）的人連欄位名稱也不收到
        message.Should().Contain($"已經被「log」使用，不能改「{(access is "noRead" or "outOfScope" ? HiddenField : "thing")}」");
        if (showsTitle) message.Should().Contain($"「{SecretNote}」");
        else message.Should().NotContain(SecretNote).And.Contain($"「{rate}」");
        var status = await KeyAsync(L.Doc, "status");
        (await RecordAsync(id)).GetProperty("values").GetProperty(status).GetString().Should().Be(await OptionAsync(L.Doc, "status", "posted"));
        var rateThing = await KeyAsync(L.Rate, "thing");
        (await RecordAsync(rate)).GetProperty("values").GetProperty(rateThing).ToString().Should().Be(x.ToString(), "事件目標整筆回滾");
    }

    /// <summary>手動改被引用而鎖住的欄位：標題欄位被隱藏的人看不到那筆記錄的標題。</summary>
    [Theory]
    [InlineData("allVisible", true)]
    [InlineData("titleHidden", false)]
    public async Task LockedField_Manual_TitleOnlyWhenVisible(string access, bool showsTitle)
    {
        await L.ImportBothAsync(Admin);
        var a = await CreateAsync(L.Measure, new() { ["code"] = "S", ["name"] = SecretThing, ["places"] = 0 });
        await CreateAsync(L.Thing, new() { ["name"] = "X", ["baseMeasure"] = a });
        Grant(L.Measure, L.Thing);
        if (access == "titleHidden") await HideFromSalesAsync(L.Measure, "name");
        var f = await FieldsByLabel(Admin, L.Measure);
        var rv = (await RecordAsync(a)).GetProperty("rowVersion").GetString();

        var res = await App.AsUser("sales01").PutAsJsonAsync($"{Base}/records/{a}",
            new { values = new Dictionary<string, object> { [f["places"]] = 2 }, rowVersion = rv });

        var message = Message(await BodyAsync(res, HttpStatusCode.Conflict));
        message.Should().Contain("已經被「thing」使用，不能改「places」");
        if (showsTitle) message.Should().Contain($"「{SecretThing}」");
        else message.Should().NotContain(SecretThing).And.Contain($"「{a}」");
    }

    /// <summary>
    /// 外部資料來源（整個寫入在系統身分內，鎖定守衛執行時系統身分仍有效）改到被引用而鎖住的欄位：整筆擋下；
    /// 標題與使用它的模組名稱照原操作者判斷。外部資料的身分不是使用者，查不到權限就都不揭露。
    /// </summary>
    [Theory]
    [InlineData("admin", true, true)]
    [InlineData("sales01", true, false)]
    [InlineData("feed:test.x", false, false)]
    public async Task LockedField_StageUnderSystemIdentity_ModuleByOperator(string acting, bool titleVisible, bool moduleVisible)
    {
        await L.ImportBothAsync(Admin);
        var a = await CreateAsync(L.Measure, new() { ["code"] = "S", ["name"] = SecretThing, ["places"] = 0 });
        await CreateAsync(L.Thing, new() { ["name"] = "X", ["baseMeasure"] = a });
        Grant(L.Measure);
        var places = await KeyAsync(L.Measure, "places");
        var rv = (await RecordAsync(a)).GetProperty("rowVersion").GetString()!;

        ServiceResult result;
        using (var scope = App.Services.CreateScope())
        using (ActingScope.Begin(acting))
            result = await scope.ServiceProvider.GetRequiredService<IMediator>().Send(new ApplyFeedRowRequest(
                new UpdateRecordRequest(a, new() { [places] = JsonSerializer.SerializeToElement(2) }, rv), null));

        result.IsSuccess.Should().BeFalse();
        var message = result.Message!;
        message.Should().Contain($"不能改「{(titleVisible ? "places" : HiddenField)}」");
        message.Should().Contain(titleVisible ? SecretThing : $"「{a}」");
        if (!titleVisible) message.Should().NotContain(SecretThing);
        if (moduleVisible) message.Should().Contain("「thing」");
        else message.Should().NotContain("「thing」").And.Contain("「其他記錄」");
        (await RecordAsync(a)).GetProperty("values").GetProperty(places).GetInt32().Should().Be(0);
    }

    /// <summary>
    /// 事件回寫改到被引用而鎖住的欄位：整筆擋下；標題與使用它的模組名稱都照作廢單據的人判斷，
    /// 讀不到品項就不帶品項標題，讀不到 log 就說「其他記錄」。
    /// </summary>
    [Theory]
    [InlineData("admin", true)]
    [InlineData("noRead", false)]
    public async Task LockedField_EventWriteback_TitleAndModuleByOperator(string access, bool visible)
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
        var thing = await CreateAsync(L.Thing, new() { ["name"] = SecretThing, ["baseMeasure"] = a });
        await CreateAsync(L.Log, new() { ["thing"] = thing });
        var id = await CreateAsync(L.Doc, new() { ["no"] = "D1", ["target"] = thing, ["newMeasure"] = b });
        await BodyAsync(await SetStatusAsync(L.Doc, id, "posted"), HttpStatusCode.OK);
        Grant(L.Doc, L.Line, L.Measure);
        if (access == "admin") Grant(L.Thing, L.Log);

        var res = await SetStatusAsync(L.Doc, id, "cancelled", access == "admin" ? Admin : App.AsUser("sales01"));

        var message = Message(await BodyAsync(res, HttpStatusCode.Conflict));
        message.Should().Contain($"不能改「{(visible ? "baseMeasure" : HiddenField)}」");
        if (visible) message.Should().Contain($"「{SecretThing}」").And.Contain("「log」");
        else message.Should().NotContain(SecretThing).And.Contain($"「{thing}」").And.Contain("「其他記錄」").And.NotContain("「log」");
        var baseMeasure = await KeyAsync(L.Thing, "baseMeasure");
        (await RecordAsync(thing)).GetProperty("values").GetProperty(baseMeasure).ToString().Should().Be(a.ToString(), "事件目標整筆回滾");
    }

    /// <summary>#637：改到的是操作者看不到的欄位時，訊息不說欄位名稱；標題與使用它的模組照各自的權限。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task V637_LockedField_NamesTheFieldOnlyWhenVisible(bool visible)
    {
        await L.ImportBothAsync(Admin);
        var a = await CreateAsync(L.Measure, new() { ["code"] = "S", ["name"] = SecretThing, ["places"] = 0 });
        await CreateAsync(L.Thing, new() { ["name"] = "X", ["baseMeasure"] = a });
        Grant(L.Measure, L.Thing);
        var places = await KeyAsync(L.Measure, "places");
        if (!visible) await HideFromSalesAsync(L.Measure, "places");
        var touch = await VisibilityTestKit.UpdateEventAsync(App, Admin, L.Measure, long.Parse(places[2..]), 2);

        var message = Message(await BodyAsync(await touch(App.AsUser("sales01"), a), HttpStatusCode.Conflict));

        message.Should().Be($"「{SecretThing}」已經被「thing」使用，不能改「{(visible ? "places" : HiddenField)}」");
    }

    /// <summary>#637：同上，用過的查表列。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task V637_UsedLookupRow_NamesTheFieldOnlyWhenVisible(bool visible)
    {
        await L.ImportBothAsync(Admin, doc: RateDoc());
        var a = await MeasureAsync("甲");
        var x = await CreateAsync(L.Thing, new() { ["name"] = "X", ["baseMeasure"] = a });
        var y = await CreateAsync(L.Thing, new() { ["name"] = "Y", ["baseMeasure"] = a });
        var rate = await CreateAsync(L.Rate, new() { ["thing"] = x, ["factor"] = 2, ["note"] = SecretNote });
        await CreateAsync(L.Log, new() { ["thing"] = x });
        Grant(L.Doc, L.Line, L.Log, L.Thing, L.Measure, L.Rate);
        if (!visible) await HideFromSalesAsync(L.Rate, "thing");
        var touch = await VisibilityTestKit.UpdateEventAsync(App, Admin, L.Rate, long.Parse((await KeyAsync(L.Rate, "thing"))[2..]), y);

        var message = Message(await BodyAsync(await touch(App.AsUser("sales01"), rate), HttpStatusCode.Conflict));

        message.Should().Be($"「{SecretNote}」已經被「log」使用，不能改「{(visible ? "thing" : HiddenField)}」");
    }

    /// <summary>#637：只鎖轉移時訊息說的是選項名稱；看不到狀態欄位的人不收到。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task V637_LockedTransition_NamesTheOptionOnlyWhenVisible(bool visible)
    {
        await ImportOkAsync(S.Package());
        await OpenAsync(S.Id);
        Grant(S.Part, S.Plan, S.Job);
        var part = await CreateAsync(S.Part, new() { ["name"] = "甲" });
        var plan = await CreateAsync(S.Plan, new() { ["part"] = part, ["label"] = "V1", ["from"] = "2026-01-01", ["baseQty"] = 1 });
        await BodyAsync(await SetStatusAsync(S.Plan, plan, "生效"), HttpStatusCode.OK);
        await CreateAsync(S.Job, new() { ["part"] = part, ["start"] = "2026-03-01", ["qty"] = 1 });
        var status = await KeyAsync(S.Plan, "status");
        if (!visible) await HideFromSalesAsync(S.Plan, "status");
        var touch = await VisibilityTestKit.UpdateEventAsync(App, Admin, S.Plan, long.Parse(status[2..]), await OptionAsync(S.Plan, "status", "草稿"));

        var message = Message(await BodyAsync(await touch(App.AsUser("sales01"), plan), HttpStatusCode.Conflict));

        message.Should().StartWith("「V1」已經被");
        if (visible) message.Should().Contain("不能改成「草稿」");
        else message.Should().NotContain("草稿").And.Contain($"不能改「{HiddenField}」");
    }
}
