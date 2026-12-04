using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using L = DynamicModules.WebAPITests.Dynamic.AppTestPackagesLookup;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>位數來源 scaleFrom（s2g1 C-02）。甲 0 位、乙 3 位；X 基準甲、換算乙＝0.5。</summary>
[Trait("Category", "Postgres")]
public class ScaleFromTests : PartnerEventTestKit
{
    private long _a, _b, _x;

    private async Task SetupAsync(string? doc = null)
    {
        await L.ImportBothAsync(Admin, doc: doc);
        var name = await KeyAsync(L.Measure, "name");
        _a = Rows(L.Measure).Single(r => r.Values.GetProperty(name).GetString() == "甲").Id;
        _b = Rows(L.Measure).Single(r => r.Values.GetProperty(name).GetString() == "乙").Id;
        _x = await CreateAsync(L.Thing, new() { ["name"] = "X", ["baseMeasure"] = _a },
            new() { [L.ThingAlt] = [new() { ["measure"] = _b, ["factor"] = 0.5m, ["active"] = true }] });
    }

    private async Task<Dictionary<string, object?>> ValuesAsync(string module, Dictionary<string, object?> byLabel)
    {
        var f = await FieldsByLabel(Admin, module);
        return byLabel.ToDictionary(kv => f[kv.Key], kv => kv.Value);
    }

    private async Task<HttpResponseMessage> NewDocAsync(Dictionary<string, object?> header, params Dictionary<string, object?>[] lines)
    {
        header.TryAdd("no", "D1");
        var rows = new List<object>();
        foreach (var line in lines) rows.Add(new { values = await ValuesAsync(L.Line, line) });
        return await Admin.PostAsJsonAsync($"{Base}/modules/{L.Doc}/records",
            new { values = await ValuesAsync(L.Doc, header), details = new Dictionary<string, object> { [L.Line] = rows } });
    }

    private Task<HttpResponseMessage> NewLineAsync(Dictionary<string, object?> line) => NewDocAsync(new(), line);

    private async Task<long> NewLogAsync(Dictionary<string, object?> values) => await CreateAsync(L.Log, values);

    private async Task<HttpResponseMessage> SaveDocAsync(long id, Dictionary<string, object?> header, Dictionary<string, object?>? line = null)
    {
        var record = await RecordAsync(id);
        var body = new Dictionary<string, object?>
        {
            ["values"] = await ValuesAsync(L.Doc, header), ["rowVersion"] = record.GetProperty("rowVersion").GetString()
        };
        if (line is not null)
        {
            var row = record.GetProperty("details").GetProperty(L.Line)[0];
            body["details"] = new Dictionary<string, object>
            {
                [L.Line] = new[] { new { id = row.GetProperty("id").GetInt64(), rowVersion = row.GetProperty("rowVersion").GetString(),
                    values = await ValuesAsync(L.Line, line) } }
            };
        }
        return await Admin.PutAsJsonAsync($"{Base}/records/{id}", body);
    }

    private static async Task<JsonElement> BodyAsync(HttpResponseMessage res, HttpStatusCode expected)
    {
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(expected, body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task<long> IdAsync(HttpResponseMessage res) => (await BodyAsync(res, HttpStatusCode.Created)).GetProperty("id").GetInt64();

    private async Task<decimal> NumberAsync(string module, string field) =>
        Rows(module)[0].Values.GetProperty(await KeyAsync(module, field)).GetDecimal();

    private async Task<string> ErrorAsync(JsonElement body, string module, string field, bool detail = false)
    {
        var key = await KeyAsync(module, field);
        return body.GetProperty("errors").GetProperty(detail ? $"details.{module}[0].{key}" : key)[0].GetString()!;
    }

    [Fact]
    public async Task ViaMeasure_Places0_1_5_400_MessageNamesSource()
    {
        await SetupAsync();
        var body = await BodyAsync(await NewLineAsync(new() { ["measure"] = _a, ["qty"] = 1.5m }), HttpStatusCode.BadRequest);
        (await ErrorAsync(body, L.Line, "qty", detail: true)).Should().Be("小數最多 0 位（依「甲」的設定）");
    }

    [Fact]
    public async Task ViaMeasure_Places3_Ok()
    {
        await SetupAsync();
        await BodyAsync(await NewLineAsync(new() { ["measure"] = _b, ["qty"] = 1.5m }), HttpStatusCode.Created);
    }

    [Fact]
    public async Task TwoLevel_FormulaResultFractional_400()
    {
        await SetupAsync();
        var body = await BodyAsync(await NewLineAsync(new() { ["thing"] = _x, ["measure"] = _b, ["qty"] = 3 }), HttpStatusCode.BadRequest);
        (await ErrorAsync(body, L.Line, "baseQty", detail: true)).Should().Contain("依「甲」");
        await BodyAsync(await NewLineAsync(new() { ["thing"] = _x, ["measure"] = _b, ["qty"] = 4 }), HttpStatusCode.Created);
        (await NumberAsync(L.Line, "baseQty")).Should().Be(2);
    }

    [Fact]
    public async Task ScaleFrom_ViaEmpty_NotChecked()
    {
        await SetupAsync();
        await BodyAsync(await NewLineAsync(new() { ["measure"] = _b, ["qty"] = 0.5m }), HttpStatusCode.Created);
    }

    [Fact]
    public async Task ViaSource_LockedAfterReference_409()
    {
        await SetupAsync();
        await BodyAsync(await NewLineAsync(new() { ["measure"] = _b, ["qty"] = 1 }), HttpStatusCode.Created);
        await BodyAsync(await UpdateAsync(_b, new() { ["places"] = 1 }, L.Measure), HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task SelfForm_SourceFieldChangedAlone_Rechecked()
    {
        await SetupAsync();
        var id = await NewLogAsync(new() { ["places2"] = 3, ["qty2"] = 1.5m });
        var body = await BodyAsync(await UpdateAsync(id, new() { ["places2"] = 0 }, L.Log), HttpStatusCode.BadRequest);
        (await ErrorAsync(body, L.Log, "qty2")).Should().Contain("小數最多 0 位");
    }

    [Fact]
    public async Task ParentForm_HeaderNarrowed_UnsentRows400()
    {
        await SetupAsync();
        var id = await IdAsync(await NewDocAsync(new() { ["places"] = 2 }, new Dictionary<string, object?> { ["price2"] = 1.25m }));
        var body = await BodyAsync(await SaveDocAsync(id, new() { ["places"] = 1 }), HttpStatusCode.BadRequest);
        (await ErrorAsync(body, L.Doc, "places")).Should().StartWith("已有明細的「price2").And.EndWith("超過 1 位小數，請先修改明細");
        await BodyAsync(await SaveDocAsync(id, new() { ["places"] = 1 }, new() { ["price2"] = 1.2m }), HttpStatusCode.OK);
    }

    [Fact]
    public async Task ParentForm_HeaderNarrowed_UnsentFormulaRow400()
    {
        var p = L.Node(L.DocApp());
        // 只留公式欄位帶位數來源，確認公式的已存值同樣擋
        L.FieldOf(p, "line", "price2")["config"]!.AsObject().Remove("scaleFrom");
        await SetupAsync(p.ToJsonString());
        var id = await IdAsync(await NewDocAsync(new() { ["places"] = 2 }, new Dictionary<string, object?> { ["price2"] = 1.25m }));
        var body = await BodyAsync(await SaveDocAsync(id, new() { ["places"] = 1 }), HttpStatusCode.BadRequest);
        (await ErrorAsync(body, L.Doc, "places")).Should().Contain("price2x");
    }

    [Fact]
    public async Task Formula_NoReject_RoundsToSource()
    {
        await SetupAsync();
        await BodyAsync(await NewLineAsync(new() { ["measure"] = _a, ["qty"] = 3 }), HttpStatusCode.Created);
        (await NumberAsync(L.Line, "half")).Should().Be(2);
    }

    [Fact]
    public async Task Rollup_RoundsToSource_HeaderSaveAndDetailRecalc()
    {
        await SetupAsync();
        var id = await IdAsync(await NewDocAsync(new() { ["places"] = 0 },
            new() { ["amt"] = 0.4m }, new Dictionary<string, object?> { ["amt"] = 0.4m }));
        (await NumberAsync(L.Doc, "total")).Should().Be(1);
        await BodyAsync(await SaveDocAsync(id, new(), new() { ["amt"] = 1.3m }), HttpStatusCode.OK);
        (await NumberAsync(L.Doc, "total")).Should().Be(2);
    }

    [Fact]
    public async Task Package_ViaFieldNotLocked_Rejected()
    {
        var master = L.Node(L.Master());
        L.FieldOf(master, "measure", "places")["config"]!.AsObject().Remove("lockWhenReferenced");
        await L.ImportOkAsync(Admin, master.ToJsonString());
        (await RejectedAsync(L.DocApp())).Should().Contain("經參照讀取，必須宣告被引用後鎖定");
    }

    [Theory]
    [InlineData(1, "經參照最多兩層")]
    [InlineData(2, "必須是整數欄位")]
    [InlineData(3, "reject 只收在公式欄位")]
    public async Task Package_BadScaleFrom_Rejected(int broken, string message)
    {
        await L.ImportOkAsync(Admin, L.Master());
        var p = L.Node(L.DocApp());
        var scale = L.FieldOf(p, "line", "qty")["config"]!["scaleFrom"]!.AsObject();
        switch (broken)
        {
            case 1: scale["via"] = new JsonArray("measure", "x.y", "x.z"); break;
            case 2: scale["field"] = $"{L.MasterId}/measure.name"; break;
            case 3: scale["reject"] = true; break;
        }
        (await RejectedAsync(p.ToJsonString())).Should().Contain(message);
    }

    [Fact]
    public async Task Format18_WithScaleFrom_Rejected()
    {
        await L.ImportOkAsync(Admin, L.Master());
        (await RejectedAsync(L.DocApp(18))).Should().Contain("line.qty: formatVersion 19 才支援 config.scaleFrom");
    }

    [Fact]
    public async Task Designer_ChangeScaleFrom_400_OmitKeeps()
    {
        await L.ImportBothAsync(Admin);
        var module = await JsonOf(await Admin.GetAsync($"{Base}/modules/{L.Log}"));
        var block = module.GetProperty("blocks")[0];
        var field = block.GetProperty("fields").EnumerateArray().Single(x => x.GetProperty("label").GetProperty("zh-TW").GetString() == "qty2");
        Task<HttpResponseMessage> Save(JsonNode config) => Admin.PutAsJsonAsync($"{Base}/fields/{field.GetProperty("id").GetInt64()}", new
        {
            blockId = block.GetProperty("id").GetInt64(), type = field.GetProperty("type"), label = field.GetProperty("label"), config
        });
        var changed = JsonNode.Parse(field.GetProperty("config").GetRawText())!.AsObject();
        changed["scaleFrom"]!["parent"] = true;
        await BodyAsync(await Save(changed), HttpStatusCode.BadRequest);
        var omitted = JsonNode.Parse(field.GetProperty("config").GetRawText())!.AsObject();
        omitted.Remove("scaleFrom");
        var kept = await BodyAsync(await Save(omitted), HttpStatusCode.OK);
        kept.GetProperty("config").GetProperty("scaleFrom").ValueKind.Should().Be(JsonValueKind.Object);
    }

    [Fact]
    public async Task ImportExport_RoundTrip()
    {
        await L.ImportBothAsync(Admin);
        var res = await Admin.GetAsync($"{Apps}/{L.DocId}/export");
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.OK, body);
        var exported = JsonNode.Parse(body)!.AsObject();
        var original = L.Node(L.DocApp());
        foreach (var (module, name) in new[] { ("line", "qty"), ("line", "baseQty"), ("line", "price2"), ("log", "qty2"), ("doc", "total") })
        {
            var actual = L.FieldOf(exported, module, name)["config"]!["scaleFrom"];
            JsonNode.DeepEquals(actual, L.FieldOf(original, module, name)["config"]!["scaleFrom"]).Should().BeTrue($"{module}.{name}: {actual?.ToJsonString()}");
        }
    }
}
