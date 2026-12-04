using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using L = DynamicModules.WebAPITests.Dynamic.AppTestPackagesLookup;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>查表帶值 lookup 與帶值鏈的查表層（s2g1 C-01）。查表走 ListWhereValuesInAsync，所以進 PostgreSQL 雙跑集。</summary>
[Trait("Category", "Postgres")]
public class LookupValueTests : PartnerEventTestKit
{
    private long _a, _b, _c, _thing;

    /// <summary>甲、乙是出廠記錄，丙另建；品項 X 的基準是甲，乙＝24、丙＝12。</summary>
    private async Task SetupAsync(string? doc = null)
    {
        await L.ImportBothAsync(Admin, doc: doc);
        var name = await KeyAsync(L.Measure, "name");
        _a = Rows(L.Measure).Single(r => r.Values.GetProperty(name).GetString() == "甲").Id;
        _b = Rows(L.Measure).Single(r => r.Values.GetProperty(name).GetString() == "乙").Id;
        _c = await CreateAsync(L.Measure, new() { ["code"] = "C", ["name"] = "丙", ["places"] = 0 });
        _thing = await CreateAsync(L.Thing, new() { ["name"] = "X", ["baseMeasure"] = _a }, new()
        {
            [L.ThingAlt] =
            [
                new() { ["measure"] = _b, ["factor"] = 24, ["active"] = true },
                new() { ["measure"] = _c, ["factor"] = 12, ["active"] = true }
            ]
        });
    }

    [Fact]
    public async Task MasterAlreadyOpen_AppWithLookups_Opens()
    {
        // 主檔先開著時，對帳用的是資料庫裡主檔的樣子：參照目標要帶著，查表與兩層位數來源才對得上
        await ImportOkAsync(L.Master());
        await ImportOkAsync(L.DocApp());
        await OpenAsync(L.DocId);
        await CloseAsync(L.DocId);
        var deleted = await DeleteAppAsync(L.DocId);
        deleted.StatusCode.Should().Be(HttpStatusCode.OK, await deleted.Content.ReadAsStringAsync());
        await OpenAsync(L.DocId);
    }

    private Task<long> DocAsync(params long[] measures) => CreateAsync(L.Doc, new() { ["no"] = "D1" }, new()
    {
        [L.Line] = [.. measures.Select(m => new Dictionary<string, object?> { ["thing"] = _thing, ["measure"] = m, ["qty"] = 2 })]
    });

    private async Task<decimal?> NumberAsync(JsonElement values, string module, string field) =>
        values.TryGetProperty(await KeyAsync(module, field), out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : null;

    private async Task<List<decimal?>> FactorsAsync(string module)
    {
        var result = new List<decimal?>();
        foreach (var row in Rows(module)) result.Add(await NumberAsync(row.Values, module, "factor"));
        return result;
    }

    /// <summary>改明細第一列（附表頭 rowVersion）。</summary>
    private async Task EditLineAsync(long docId, Dictionary<string, object?> byLabel)
    {
        var doc = await RecordAsync(docId);
        var row = doc.GetProperty("details").GetProperty(L.Line).EnumerateArray().First();
        var f = await FieldsByLabel(Admin, L.Line);
        var res = await Admin.PutAsJsonAsync($"{Base}/records/{docId}", new
        {
            values = new Dictionary<string, object>(),
            rowVersion = doc.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object>
            {
                [L.Line] = new[] { new { id = row.GetProperty("id").GetInt64(), rowVersion = row.GetProperty("rowVersion").GetString(),
                    values = byLabel.ToDictionary(kv => f[kv.Key], kv => kv.Value) } }
            }
        });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    private async Task SetAltFactorAsync(long measure, decimal factor)
    {
        var measureKey = await KeyAsync(L.ThingAlt, "measure");
        var alt = Rows(L.ThingAlt).Single(r => r.Values.GetProperty(measureKey).ToString() == measure.ToString());
        var thing = await RecordAsync(_thing);
        var row = thing.GetProperty("details").GetProperty(L.ThingAlt).EnumerateArray().Single(r => r.GetProperty("id").GetInt64() == alt.Id);
        var res = await Admin.PutAsJsonAsync($"{Base}/records/{_thing}", new
        {
            values = new Dictionary<string, object>(),
            rowVersion = thing.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object>
            {
                [L.ThingAlt] = new[] { new { id = alt.Id, rowVersion = row.GetProperty("rowVersion").GetString(),
                    values = new Dictionary<string, object> { [await KeyAsync(L.ThingAlt, "factor")] = factor } } }
            }
        });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task NewLine_BaseMeasure_FactorOne()
    {
        await SetupAsync();
        await DocAsync(_a);
        (await FactorsAsync(L.Line)).Should().Equal(1m);
    }

    [Fact]
    public async Task NewLine_AltMeasure_FactorFromRow_LaterMasterChangeOnlyAffectsNewLines()
    {
        await SetupAsync();
        await DocAsync(_b, _c);
        await SetAltFactorAsync(_b, 20);
        await DocAsync(_b);
        (await FactorsAsync(L.Line)).Should().Equal(24m, 12m, 20m);
    }

    [Fact]
    public async Task ChangeMeasure_FactorRecomputed()
    {
        await SetupAsync();
        var doc = await DocAsync(_b);
        await EditLineAsync(doc, new() { ["measure"] = _c });
        (await FactorsAsync(L.Line)).Should().Equal(12m);
    }

    [Fact]
    public async Task ChangeOtherField_FactorNotRecomputed()
    {
        await SetupAsync();
        var doc = await DocAsync(_b);
        await SetAltFactorAsync(_b, 20);
        await EditLineAsync(doc, new() { ["qty"] = 5 });
        (await FactorsAsync(L.Line)).Should().Equal(24m);
    }

    [Fact]
    public async Task NoThing_FactorIsBaselineValue()
    {
        await SetupAsync();
        await CreateAsync(L.Doc, new() { ["no"] = "D2" }, new() { [L.Line] = [new() { ["measure"] = _b, ["qty"] = 1 }] });
        (await FactorsAsync(L.Line)).Should().Equal(1m);
    }

    [Fact]
    public async Task LookupValue_ProvidedBySystemKey_NotRecomputed()
    {
        await SetupAsync();
        var doc = await DocAsync(_b);
        await SetAltFactorAsync(_b, 20);
        (await SetStatusAsync(L.Doc, doc, "posted")).StatusCode.Should().Be(HttpStatusCode.OK);
        var lineId = (await RecordAsync(doc)).GetProperty("details").GetProperty(L.Line)[0].GetProperty("id").GetInt64();
        var res = await Admin.PostAsJsonAsync($"{Base}/records/{doc}/conversions/{L.Conversion}/convert",
            new { lines = new[] { new { sourceLineId = lineId, quantity = 2 } } });
        res.IsSuccessStatusCode.Should().BeTrue(await res.Content.ReadAsStringAsync());
        (await FactorsAsync(L.OutLine)).Should().Equal(24m);
    }

    [Fact]
    public async Task LookupValue_EventSetKey_NotRecomputed()
    {
        await SetupAsync();
        var doc = await DocAsync(_b);
        var res = await SetStatusAsync(L.Doc, doc, "posted");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        // 事件把列的 qty（2）寫進 log.factor；查表結果是 24
        (await FactorsAsync(L.Log)).Should().Equal(2m);
    }

    private static string DocWithRateLookup(bool asSystem)
    {
        var p = L.Node(L.DocApp());
        L.FieldOf(p, "log", "factor")["config"] = JsonNode.Parse($$"""
            { "scale": 6, "lookup": { "module": "rate", "match": [ { "field": "rate.thing", "eq": "thing" } ], "value": "rate.factor",
              "asSystem": {{(asSystem ? "true" : "false")}} } }
            """);
        return p.ToJsonString();
    }

    private async Task<decimal?> SalesLogFactorAsync(bool asSystem)
    {
        await SetupAsync(DocWithRateLookup(asSystem));
        await CreateAsync(L.Rate, new() { ["thing"] = _thing, ["factor"] = 7, ["note"] = "r" });
        Grant(L.Log, L.Thing, L.Measure);
        var sales = App.AsUser("sales01");
        var f = await FieldsByLabel(Admin, L.Log);
        var res = await sales.PostAsJsonAsync($"{Base}/modules/{L.Log}/records",
            new { values = new Dictionary<string, object> { [f["thing"]] = _thing } });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await FactorsAsync(L.Log)).Single();
    }

    [Fact]
    public async Task Reader_NoReadOnLookupModule_Null() => (await SalesLogFactorAsync(asSystem: false)).Should().BeNull();

    [Fact]
    public async Task AsSystem_NoRead_StillGetsValue() => (await SalesLogFactorAsync(asSystem: true)).Should().Be(7m);

    [Fact]
    public async Task DefaultChain_LookupLink_FillsFromDatedRow()
    {
        var p = L.Node(L.DocApp());
        L.FieldOf(p, "log", "factor")["config"] = JsonNode.Parse("""
            { "scale": 6, "defaultChain": [ { "lookup": { "module": "rate", "match": [ { "field": "rate.thing", "eq": "thing" } ],
              "date": { "field": "rate.from", "onOrBefore": "docDate" }, "value": "rate.factor" } } ] }
            """);
        await SetupAsync(p.ToJsonString());
        foreach (var (from, factor) in new[] { ("2030-01-01", 3), ("2030-03-01", 5), ("2030-02-01", 4) })
            await CreateAsync(L.Rate, new() { ["thing"] = _thing, ["from"] = from, ["factor"] = factor, ["note"] = from });
        await CreateAsync(L.Log, new() { ["thing"] = _thing, ["docDate"] = "2030-02-15" });
        (await FactorsAsync(L.Log)).Should().Equal(4m);
    }

    [Fact]
    public async Task Designer_ChangeLookup_400_OmitKeeps()
    {
        await L.ImportBothAsync(Admin);
        var module = await JsonOf(await Admin.GetAsync($"{Base}/modules/{L.Log}"));
        var block = module.GetProperty("blocks")[0];
        var field = block.GetProperty("fields").EnumerateArray().Single(x => x.GetProperty("label").GetProperty("zh-TW").GetString() == "factor");
        var id = field.GetProperty("id").GetInt64();
        Task<HttpResponseMessage> Save(JsonNode config) => Admin.PutAsJsonAsync($"{Base}/fields/{id}", new
        {
            blockId = block.GetProperty("id").GetInt64(), type = field.GetProperty("type"), label = field.GetProperty("label"), config
        });
        async Task<JsonNode> ConfigAsync() => JsonNode.Parse((await JsonOf(await Admin.GetAsync($"{Base}/modules/{L.Log}")))
            .GetProperty("blocks")[0].GetProperty("fields").EnumerateArray().Single(x => x.GetProperty("id").GetInt64() == id)
            .GetProperty("config").GetRawText())!;

        var changed = await ConfigAsync();
        changed["lookup"]!["asSystem"] = true;
        var rejected = await Save(changed);
        rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest, await rejected.Content.ReadAsStringAsync());

        var omitted = await ConfigAsync();
        omitted.AsObject().Remove("lookup");
        var kept = await Save(omitted);
        kept.StatusCode.Should().Be(HttpStatusCode.OK, await kept.Content.ReadAsStringAsync());
        (await ConfigAsync())["lookup"].Should().NotBeNull();
    }

    [Fact]
    public async Task Format18_WithLookup_Rejected()
    {
        await L.ImportOkAsync(Admin, L.Master());
        (await RejectedAsync(L.DocApp(18))).Should().Contain("line.factor: formatVersion 19 才支援 config.lookup");
    }

    [Fact]
    public async Task Format18_DefaultChainLookupLink_Rejected()
    {
        await L.ImportOkAsync(Admin, L.Master());
        var p = L.Node(L.DocApp(18));
        foreach (var module in new[] { "line", "log", "out-line" }) L.FieldOf(p, module, "factor")["config"] = JsonNode.Parse("""{ "scale": 6 }""");
        L.FieldOf(p, "log", "factor")["config"] = JsonNode.Parse(
            """{ "scale": 6, "defaultChain": [ { "lookup": { "module": "rate", "match": [ { "field": "rate.thing", "eq": "thing" } ], "value": "rate.factor" } } ] }""");
        (await RejectedAsync(p.ToJsonString())).Should().Contain("才支援 config.defaultChain[].lookup");
    }

    [Theory]
    [InlineData(1, "查表至少要設定取值或候選其中一項")]
    [InlineData(2, "查表模組「nowhere」不存在或未啟用")]
    [InlineData(3, "的兩邊必須是同型別的欄位")]
    [InlineData(4, "的型別和本欄位不同")]
    [InlineData(5, "必須是本模組欄位或本模組參照欄位指向的欄位")]
    [InlineData(6, "查表排除模式只能搭配候選")]
    public async Task Package_LookupBadShape_Rejected(int broken, string message)
    {
        await L.ImportOkAsync(Admin, L.Master());
        var p = L.Node(L.DocApp());
        var lookup = L.FieldOf(p, "log", "factor")["config"]!["lookup"]!.AsObject();
        switch (broken)
        {
            case 1: lookup.Remove("value"); break;
            case 2: lookup["module"] = "nowhere"; break;
            case 3: lookup["match"]![0]!["eq"] = "docNo"; break;
            case 4: lookup["value"] = $"{L.MasterId}/thing-alt.note"; break;
            case 5: lookup["baseline"]!["field"] = $"{L.MasterId}/thing.nowhere"; break;
            case 6: lookup["except"] = true; break;
        }
        (await RejectedAsync(p.ToJsonString())).Should().Contain(message);
    }

    [Fact]
    public async Task ImportExport_RoundTrip()
    {
        await L.ImportBothAsync(Admin);
        var res = await Admin.GetAsync($"{Apps}/{L.DocId}/export");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var exported = JsonNode.Parse(await res.Content.ReadAsStringAsync())!.AsObject();
        var lookup = L.FieldOf(exported, "line", "factor")["config"]!["lookup"]!;
        JsonNode.DeepEquals(lookup, L.FieldOf(L.Node(L.DocApp()), "line", "factor")["config"]!["lookup"])
            .Should().BeTrue(lookup.ToJsonString());
    }
}
