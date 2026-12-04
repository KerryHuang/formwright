using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using L = DynamicModules.WebAPITests.Dynamic.AppTestPackagesLookup;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>查表候選（s2g1 C-01）：挑選器過濾、存檔驗證、用過的查表列守衛。改了 repository，進 PostgreSQL 雙跑集。</summary>
[Trait("Category", "Postgres")]
public class LookupCandidatesTests : PartnerEventTestKit
{
    private long _a, _b, _c, _d, _x, _y;

    private static Dictionary<string, object?> Alt(long measure, int factor, bool active = true) =>
        new() { ["measure"] = measure, ["factor"] = factor, ["active"] = active };

    /// <summary>甲乙（出廠）丙丁。X：基準甲，換算乙、丙、丁（停用）；Y：基準甲，換算丙。</summary>
    private async Task SetupAsync(string? doc = null)
    {
        await L.ImportBothAsync(Admin, doc: doc);
        var name = await KeyAsync(L.Measure, "name");
        _a = Rows(L.Measure).Single(r => r.Values.GetProperty(name).GetString() == "甲").Id;
        _b = Rows(L.Measure).Single(r => r.Values.GetProperty(name).GetString() == "乙").Id;
        _c = await CreateAsync(L.Measure, new() { ["code"] = "C", ["name"] = "丙", ["places"] = 0 });
        _d = await CreateAsync(L.Measure, new() { ["code"] = "D", ["name"] = "丁", ["places"] = 0 });
        _x = await CreateAsync(L.Thing, new() { ["name"] = "X", ["baseMeasure"] = _a },
            new() { [L.ThingAlt] = [Alt(_b, 24), Alt(_c, 12), Alt(_d, 6, active: false)] });
        _y = await CreateAsync(L.Thing, new() { ["name"] = "Y", ["baseMeasure"] = _a }, new() { [L.ThingAlt] = [Alt(_c, 3)] });
    }

    private async Task<Dictionary<string, object>> ValuesAsync(string module, Dictionary<string, object?> byLabel)
    {
        var f = await FieldsByLabel(Admin, module);
        return byLabel.ToDictionary(kv => f[kv.Key], kv => kv.Value!);
    }

    private async Task<HttpResponseMessage> NewDocAsync(params Dictionary<string, object?>[] lines)
    {
        var rows = new List<object>();
        foreach (var line in lines) rows.Add(new { values = await ValuesAsync(L.Line, line) });
        return await Admin.PostAsJsonAsync($"{Base}/modules/{L.Doc}/records", new
        {
            values = await ValuesAsync(L.Doc, new() { ["no"] = "D1" }),
            details = new Dictionary<string, object> { [L.Line] = rows }
        });
    }

    private static async Task<string> BodyAsync(HttpResponseMessage res, HttpStatusCode expected)
    {
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(expected, body);
        return body;
    }

    private async Task<long> DocAsync(long thing, long? measure = null)
    {
        var line = new Dictionary<string, object?> { ["thing"] = thing, ["qty"] = 2 };
        if (measure is { } m) line["measure"] = m;
        var body = await BodyAsync(await NewDocAsync(line), HttpStatusCode.Created);
        return JsonDocument.Parse(body).RootElement.GetProperty("id").GetInt64();
    }

    private async Task<List<long?>> LineMeasuresAsync()
    {
        var key = await KeyAsync(L.Line, "measure");
        return Rows(L.Line).Select(r => r.Values.TryGetProperty(key, out var v) && v.ValueKind != JsonValueKind.Null
            ? long.Parse(v.ToString()) : (long?)null).ToList();
    }

    /// <summary>改表頭與（或）明細列；rows 的 id 為 null 是新增，delete 是移除。</summary>
    private async Task<HttpResponseMessage> SaveAsync(
        string module, long id, Dictionary<string, object?> header, string? child = null,
        params (long? Id, Dictionary<string, object?> Values, bool Delete)[] rows)
    {
        var record = await RecordAsync(id);
        var body = new Dictionary<string, object?>
        {
            ["values"] = await ValuesAsync(module, header),
            ["rowVersion"] = record.GetProperty("rowVersion").GetString()
        };
        if (child is not null)
        {
            var list = new List<object>();
            foreach (var row in rows)
            {
                var version = row.Id is null ? null : record.GetProperty("details").GetProperty(child).EnumerateArray()
                    .Single(r => r.GetProperty("id").GetInt64() == row.Id).GetProperty("rowVersion").GetString();
                list.Add(new Dictionary<string, object?>
                {
                    ["id"] = row.Id, ["rowVersion"] = version, ["_delete"] = row.Delete, ["values"] = await ValuesAsync(child, row.Values)
                });
            }
            body["details"] = new Dictionary<string, object> { [child] = list };
        }
        return await Admin.PutAsJsonAsync($"{Base}/records/{id}", body);
    }

    private async Task<long> AltIdAsync(long thing, long measure)
    {
        var key = await KeyAsync(L.ThingAlt, "measure");
        var parent = await KeyAsync(L.ThingAlt, "thing");
        return Rows(L.ThingAlt).Single(r => r.Values.GetProperty(parent).ToString() == thing.ToString()
            && r.Values.GetProperty(key).ToString() == measure.ToString()).Id;
    }

    private async Task<List<long>> PickAsync(string module, string field, long? parentValue = null, string extra = "")
    {
        var key = await KeyAsync(module, field);
        var url = $"{Base}/modules/{L.Measure}/records/light?sourceModule={module}&sourceField={key}{extra}"
            + (parentValue is null ? "" : $"&parentValue={parentValue}");
        var res = await Admin.GetAsync(url);
        var body = await BodyAsync(res, HttpStatusCode.OK);
        return JsonDocument.Parse(body).RootElement.GetProperty("items").EnumerateArray()
            .Select(i => long.Parse(i.GetProperty("key").GetString()!)).OrderBy(x => x).ToList();
    }

    private async Task<JsonElement> ReferenceAsync(string module, string field)
    {
        var key = await KeyAsync(module, field);
        // 明細模組的欄位定義在表頭 schema 的 details 裡
        var schema = await JsonOf(await Admin.GetAsync($"{Base}/modules/{(module == L.Line ? L.Doc : module)}/schema"));
        var fields = module == L.Line
            ? schema.GetProperty("details")[0].GetProperty("fields").EnumerateArray().AsEnumerable()
            : schema.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray()).ToList().AsEnumerable();
        return fields.Single(f => f.GetProperty("key").GetString() == key).GetProperty("reference");
    }

    [Fact]
    public async Task Picker_ListsBaselineAndActiveRows()
    {
        await SetupAsync();
        (await PickAsync(L.Line, "measure", _x)).Should().Equal(_a, _b, _c);
    }

    [Fact]
    public async Task Save_NotCandidate_400_Message()
    {
        await SetupAsync();
        var body = await BodyAsync(await NewDocAsync(new Dictionary<string, object?> { ["thing"] = _x, ["measure"] = _d }), HttpStatusCode.BadRequest);
        body.Should().Contain("「丁」不在 measure 可選的範圍內");
    }

    [Fact]
    public async Task ChangeThing_MeasureRedefaulted_ManualOutsideRejected()
    {
        await SetupAsync();
        var doc = await DocAsync(_x, _b);
        var line = Rows(L.Line).Single().Id;
        await BodyAsync(await SaveAsync(L.Doc, doc, new(), L.Line, (line, new() { ["thing"] = _y, ["measure"] = _d }, false)), HttpStatusCode.BadRequest);
        await BodyAsync(await SaveAsync(L.Doc, doc, new(), L.Line, (line, new() { ["thing"] = _y }, false)), HttpStatusCode.OK);
        (await LineMeasuresAsync()).Should().Equal(_a);
    }

    [Fact]
    public async Task DefaultNotCandidate_FallsToNext()
    {
        await SetupAsync();
        await BodyAsync(await SaveAsync(L.Thing, _x, new() { ["sellMeasure"] = _b }), HttpStatusCode.OK);
        await DocAsync(_x);
        await BodyAsync(await SaveAsync(L.Thing, _x, new(), L.ThingAlt, (await AltIdAsync(_x, _b), new() { ["active"] = false }, false)),
            HttpStatusCode.OK);
        await DocAsync(_x);
        (await LineMeasuresAsync()).Should().Equal(_b, _a);
    }

    [Fact]
    public async Task NoParentValue_CandidatesAreAllActive()
    {
        await SetupAsync();
        await BodyAsync(await NewDocAsync(new Dictionary<string, object?> { ["measure"] = _d }), HttpStatusCode.Created);
        (await PickAsync(L.Line, "measure")).Should().Equal(_a, _b, _c, _d);
    }

    [Fact]
    public async Task InactiveTarget_NotListed_NewValue400_StoredValueKept()
    {
        await SetupAsync();
        var doc = await DocAsync(_x, _b);
        await BodyAsync(await SaveAsync(L.Measure, _b, new() { ["active"] = false }), HttpStatusCode.OK);
        (await PickAsync(L.Line, "measure", _x)).Should().Equal(_a, _c);
        await BodyAsync(await NewDocAsync(new Dictionary<string, object?> { ["thing"] = _x, ["measure"] = _b }), HttpStatusCode.BadRequest);
        var line = Rows(L.Line).Single().Id;
        await BodyAsync(await SaveAsync(L.Doc, doc, new(), L.Line, (line, new() { ["qty"] = 5 }, false)), HttpStatusCode.OK);
    }

    [Fact]
    public async Task SelfLookup_SellMeasureMustBeBaseOrAltRow()
    {
        await SetupAsync();
        await BodyAsync(await SaveAsync(L.Thing, _y, new() { ["sellMeasure"] = _b }, L.ThingAlt, (null, Alt(_b, 24), false)), HttpStatusCode.OK);
        var body = await BodyAsync(await SaveAsync(L.Thing, _y, new() { ["sellMeasure"] = _d }), HttpStatusCode.BadRequest);
        body.Should().Contain("「丁」不在 sellMeasure 可選的範圍內");
        await BodyAsync(await SaveAsync(L.Thing, _y, new() { ["sellMeasure"] = _a }), HttpStatusCode.OK);
    }

    [Fact]
    public async Task UsedAltRow_Delete409_Deactivate200()
    {
        await SetupAsync();
        await DocAsync(_x, _b);
        var b = await AltIdAsync(_x, _b);
        var deleted = await BodyAsync(await SaveAsync(L.Thing, _x, new(), L.ThingAlt, (b, new(), true)), HttpStatusCode.Conflict);
        deleted.Should().Contain("不能刪除");
        await BodyAsync(await SaveAsync(L.Thing, _x, new(), L.ThingAlt, (b, new() { ["active"] = false }, false)), HttpStatusCode.OK);
        var changed = await BodyAsync(await SaveAsync(L.Thing, _x, new(), L.ThingAlt, (b, new() { ["measure"] = _d }, false)), HttpStatusCode.Conflict);
        changed.Should().Contain("不能改「measure」");
        await BodyAsync(await SaveAsync(L.Thing, _x, new(), L.ThingAlt, (await AltIdAsync(_x, _c), new(), true)), HttpStatusCode.OK);
    }

    [Fact]
    public async Task Schema_MeasureHasPickUrlParentOptional()
    {
        await SetupAsync();
        var reference = await ReferenceAsync(L.Line, "measure");
        reference.GetProperty("pickUrl").GetString().Should().Contain("sourceField=");
        reference.GetProperty("parentOptional").GetBoolean().Should().BeTrue();
        reference.GetProperty("parent").GetProperty("field").GetString().Should().Be(await KeyAsync(L.Line, "thing"));
    }

    [Fact]
    public async Task Schema_SellMeasureAndBaseMeasureHaveLookupSelf()
    {
        await SetupAsync();
        var sell = (await ReferenceAsync(L.Thing, "sellMeasure")).GetProperty("lookupSelf");
        sell.GetProperty("detailKey").GetString().Should().Be(L.ThingAlt);
        sell.GetProperty("candidateField").GetString().Should().Be(await KeyAsync(L.ThingAlt, "measure"));
        sell.GetProperty("baselineField").GetString().Should().Be(await KeyAsync(L.Thing, "baseMeasure"));
        sell.GetProperty("except").GetBoolean().Should().BeFalse();
        (await ReferenceAsync(L.Thing, "baseMeasure")).GetProperty("lookupSelf").GetProperty("except").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Picker_IdsAndExcludeIds()
    {
        await SetupAsync();
        (await PickAsync(L.Thing, "baseMeasure", extra: $"&excludeIds={_b}")).Should().Equal(_a, _c, _d);
        (await PickAsync(L.Thing, "sellMeasure", extra: $"&ids={_a},{_b}")).Should().Equal(_a, _b);
        (await PickAsync(L.Thing, "sellMeasure", extra: "&ids=")).Should().BeEmpty();
    }

    [Fact]
    public async Task SelfExcept_BaseMeasureEqualsAltRow_400_BothDirections()
    {
        await SetupAsync();
        var body = await BodyAsync(await SaveAsync(L.Thing, _y, new() { ["baseMeasure"] = _c }), HttpStatusCode.BadRequest);
        body.Should().Contain("「丙」不在 baseMeasure 可選的範圍內");
        await BodyAsync(await SaveAsync(L.Thing, _y, new(), L.ThingAlt, (null, Alt(_a, 1), false)), HttpStatusCode.BadRequest);
        await BodyAsync(await SaveAsync(L.Thing, _y, new() { ["baseMeasure"] = _c }, L.ThingAlt, (await AltIdAsync(_y, _c), new(), true)),
            HttpStatusCode.OK);
    }

    [Fact]
    public async Task Mirror_SkipsCandidateCheck()
    {
        var p = L.Node(L.DocApp());
        var log = p["modules"]!.AsArray().Single(m => (string)m!["code"]! == "log")!;
        log["blocks"]![0]!["fields"]!.AsArray().Add(JsonNode.Parse(
            """{ "code": "reverses", "type": "reference", "label": { "zh-TW": "reverses" }, "config": { "readOnly": true, "refTarget": { "kind": "module", "key": "log" } } }"""));
        var measure = L.FieldOf(p, "log", "measure")["config"]!.AsObject();
        measure["lookup"] = L.FieldOf(p, "line", "measure")["config"]!["lookup"]!.DeepClone();
        p["ledgers"] = JsonNode.Parse("""[ { "module": "log", "reversalField": "log.reverses", "negate": ["log.qty"], "swap": [] } ]""");
        p["events"]!.AsArray().Add(JsonNode.Parse($$"""
            { "code": "lk-doc-undo", "name": { "zh-TW": "取消沖銷" }, "active": true, "source": "doc",
              "trigger": { "on": "transition", "from": ["posted"], "to": "cancelled" },
              "effects": [ { "code": "undo", "kind": "reverse", "target": "log", "ofEvent": "{{L.PostEvent}}", "ofEffect": "post" } ] }
            """));
        await SetupAsync(p.ToJsonString());
        var doc = await DocAsync(_x, _b);
        await BodyAsync(await SetStatusAsync(L.Doc, doc, "posted"), HttpStatusCode.OK);
        await BodyAsync(await SaveAsync(L.Measure, _b, new() { ["active"] = false }), HttpStatusCode.OK);
        await BodyAsync(await SetStatusAsync(L.Doc, doc, "cancelled"), HttpStatusCode.OK);
        var key = await KeyAsync(L.Log, "measure");
        Rows(L.Log).Select(r => r.Values.GetProperty(key).ToString()).Should().Equal(_b.ToString(), _b.ToString());
    }
}
