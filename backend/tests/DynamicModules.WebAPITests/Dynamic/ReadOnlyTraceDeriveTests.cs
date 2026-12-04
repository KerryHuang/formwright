using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using L = DynamicModules.WebAPITests.Dynamic.AppTestPackagesLookup;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>唯讀明細追溯的 derive 只鎖不推得（s2g1 C-19）。X 基準甲、換算乙＝0.5。</summary>
[Trait("Category", "Postgres")]
public class ReadOnlyTraceDeriveTests : PartnerEventTestKit
{
    private long _a, _b, _x;

    private async Task SetupAsync()
    {
        await L.ImportBothAsync(Admin);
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

    /// <summary>建單、過帳、轉出，回出單 Id。</summary>
    private async Task<long> ConvertAsync()
    {
        await SetupAsync();
        var doc = await CreateAsync(L.Doc, new() { ["no"] = "D1" },
            new() { [L.Line] = [new() { ["thing"] = _x, ["measure"] = _b, ["qty"] = 2 }] });
        (await SetStatusAsync(L.Doc, doc, "posted")).EnsureSuccessStatusCode();
        var line = (await RecordAsync(doc)).GetProperty("details").GetProperty(L.Line)[0].GetProperty("id").GetInt64();
        var res = await Admin.PostAsJsonAsync($"{Base}/records/{doc}/conversions/{L.Conversion}/convert",
            new { lines = new[] { new { sourceLineId = line, quantity = 2 } } });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    private async Task<HttpResponseMessage> SaveLineAsync(long id, Dictionary<string, object?> line)
    {
        var record = await RecordAsync(id);
        var row = record.GetProperty("details").GetProperty(L.OutLine)[0];
        return await Admin.PutAsJsonAsync($"{Base}/records/{id}", new
        {
            values = new Dictionary<string, object?>(),
            rowVersion = record.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object>
            {
                [L.OutLine] = new[] { new { id = row.GetProperty("id").GetInt64(), rowVersion = row.GetProperty("rowVersion").GetString(),
                    values = await ValuesAsync(L.OutLine, line) } }
            }
        });
    }

    private async Task<JsonElement> OutValueAsync(string field) => Rows(L.OutLine)[0].Values.GetProperty(await KeyAsync(L.OutLine, field));

    [Theory]
    [InlineData("measure")]
    [InlineData("factor")]
    public async Task Converted_ChangeLocked_400(string field)
    {
        var id = await ConvertAsync();
        var res = await SaveLineAsync(id, new() { [field] = field == "measure" ? _a : 3m });
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        var key = $"details.{L.OutLine}[0].{await KeyAsync(L.OutLine, field)}";
        JsonDocument.Parse(body).RootElement.GetProperty("errors").GetProperty(key)[0].GetString()
            .Should().Be($"{field}由sourceLine帶入，不能修改");
    }

    /// <summary>只改品項、不送鎖住的欄位：查表會依新品項重算換算率，最終值一樣要擋。</summary>
    [Fact]
    public async Task Converted_ChangeThingOnly_LookupWouldRewriteLocked_400()
    {
        var id = await ConvertAsync();
        var y = await CreateAsync(L.Thing, new() { ["name"] = "Y", ["baseMeasure"] = _a },
            new() { [L.ThingAlt] = [new() { ["measure"] = _b, ["factor"] = 2, ["active"] = true }] });
        var res = await SaveLineAsync(id, new() { ["thing"] = y });
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        var key = $"details.{L.OutLine}[0].{await KeyAsync(L.OutLine, "factor")}";
        JsonDocument.Parse(body).RootElement.GetProperty("errors").GetProperty(key)[0].GetString()
            .Should().Be("factor由sourceLine帶入，不能修改");
        (await OutValueAsync("factor")).GetDecimal().Should().Be(0.5m);
    }

    [Fact]
    public async Task Converted_ChangeQty_And_SendSameValue_Ok()
    {
        var id = await ConvertAsync();
        var res = await SaveLineAsync(id, new() { ["qty"] = 1, ["measure"] = _b });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Manual_NoTrace_ChangeMeasure_Ok()
    {
        await SetupAsync();
        var id = await CreateAsync(L.Out, new() { ["no"] = "O1" },
            new() { [L.OutLine] = [new() { ["thing"] = _x, ["measure"] = _a, ["qty"] = 1 }] });
        var res = await SaveLineAsync(id, new() { ["measure"] = _b });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Create_ByConversion_ValuesFromCopyNotDerived()
    {
        await ConvertAsync();
        (await OutValueAsync("measure")).ToString().Should().Be(_b.ToString());
        (await OutValueAsync("factor")).GetDecimal().Should().Be(0.5m);
    }

    [Fact]
    public async Task Module_NotReadOnlyTraceWithDerive_Rejected()
    {
        await L.ImportOkAsync(Admin, L.Master());
        var doc = L.Node(L.DocApp());
        L.FieldOf(doc, "out-line", "sourceLine")["config"]!["readOnly"] = false;
        (await RejectedAsync(doc.ToJsonString())).Should().Contain("唯讀");
    }

    [Fact]
    public async Task Format18_ModuleTraceWithDerive_Rejected() =>
        (await RejectedAsync(L.DocApp(18))).Should().Contain("config.derive");

    [Fact]
    public async Task ImportExport_RoundTrip()
    {
        await L.ImportBothAsync(Admin);
        var res = await Admin.GetAsync($"{Apps}/{L.DocId}/export");
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.OK, body);
        var config = L.FieldOf(L.Node(body), "out-line", "sourceLine")["config"]!;
        config["derive"]!.ToJsonString().Should().Be(L.FieldOf(L.Node(L.DocApp()), "out-line", "sourceLine")["config"]!["derive"]!.ToJsonString());
    }
}
