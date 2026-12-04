using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using L = DynamicModules.WebAPITests.Dynamic.AppTestPackagesLookup;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>明細列預覽 API（s2g1）：和存檔同一組元件、不寫入。X 價 480、基準甲；乙＝24、丙＝12，預設選乙。</summary>
[Trait("Category", "Postgres")]
public class RowPreviewTests : PartnerEventTestKit
{
    private long _a, _b, _c, _x;

    private async Task SetupAsync()
    {
        await L.ImportBothAsync(Admin);
        var name = await KeyAsync(L.Measure, "name");
        _a = Rows(L.Measure).Single(r => r.Values.GetProperty(name).GetString() == "甲").Id;
        _b = Rows(L.Measure).Single(r => r.Values.GetProperty(name).GetString() == "乙").Id;
        _c = await CreateAsync(L.Measure, new() { ["code"] = "C", ["name"] = "丙", ["places"] = 2 });
        _x = await CreateAsync(L.Thing, new() { ["name"] = "X", ["baseMeasure"] = _a, ["sellMeasure"] = _b, ["price"] = 480 },
            new() { [L.ThingAlt] = [new() { ["measure"] = _b, ["factor"] = 24, ["active"] = true }, new() { ["measure"] = _c, ["factor"] = 12, ["active"] = true }] });
    }

    private async Task<Dictionary<string, object?>> ValuesAsync(Dictionary<string, object?> byLabel)
    {
        var f = await FieldsByLabel(Admin, L.Line);
        return byLabel.ToDictionary(kv => f[kv.Key], kv => kv.Value);
    }

    private Task<HttpResponseMessage> PreviewAsync(HttpClient client, object values, object? previous = null, long? recordId = null) =>
        client.PostAsJsonAsync($"{Base}/modules/{L.Line}/rows/preview", new { values, previous, recordId });

    private static async Task<JsonElement> OkAsync(HttpResponseMessage res)
    {
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private async Task<JsonElement> PatchedAsync(JsonElement body, string field) => body.GetProperty("patch").GetProperty(await KeyAsync(L.Line, field));

    [Fact]
    public async Task NewRow_ThingPicked_PatchHasDefaultMeasureFactorPrice()
    {
        await SetupAsync();
        var body = await OkAsync(await PreviewAsync(Admin, await ValuesAsync(new() { ["thing"] = _x })));
        (await PatchedAsync(body, "measure")).ToString().Should().Be(_b.ToString());
        (await PatchedAsync(body, "factor")).GetDecimal().Should().Be(24);
        (await PatchedAsync(body, "price")).GetDecimal().Should().Be(480);
        body.GetProperty("references").GetProperty(await KeyAsync(L.Line, "measure")).GetProperty("title").GetString().Should().Be("乙");
    }

    [Fact]
    public async Task ChangeMeasure_PatchHasFactorAndScaledPrice()
    {
        await SetupAsync();
        var previous = await ValuesAsync(new() { ["thing"] = _x, ["measure"] = _b, ["factor"] = 24, ["price"] = 480 });
        var body = await OkAsync(await PreviewAsync(Admin, await ValuesAsync(new() { ["measure"] = _c }), previous));
        (await PatchedAsync(body, "factor")).GetDecimal().Should().Be(12);
        (await PatchedAsync(body, "price")).GetDecimal().Should().Be(240);
    }

    [Fact]
    public async Task Scales_ForQtyAndBaseQty_AndFormula()
    {
        await SetupAsync();
        var body = await OkAsync(await PreviewAsync(Admin, await ValuesAsync(new() { ["thing"] = _x, ["measure"] = _c, ["qty"] = 2 })));
        var scales = body.GetProperty("scales");
        scales.GetProperty(await KeyAsync(L.Line, "qty")).GetInt32().Should().Be(2);
        scales.GetProperty(await KeyAsync(L.Line, "baseQty")).GetInt32().Should().Be(0);
        (await PatchedAsync(body, "baseQty")).GetDecimal().Should().Be(24);
        body.GetProperty("patch").TryGetProperty(await KeyAsync(L.Line, "qty"), out _).Should().BeFalse("使用者填的值不在 patch");
    }

    [Fact]
    public async Task NoReadOnHeader_403()
    {
        await SetupAsync();
        var res = await PreviewAsync(App.AsUser("sales01"), await ValuesAsync(new() { ["thing"] = _x }));
        res.StatusCode.Should().Be(HttpStatusCode.Forbidden, await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task UnknownRowId_404()
    {
        await SetupAsync();
        var res = await PreviewAsync(Admin, await ValuesAsync(new() { ["thing"] = _x }), recordId: _x);
        res.StatusCode.Should().Be(HttpStatusCode.NotFound, await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task DoesNotWrite()
    {
        await SetupAsync();
        (int, int) Count() => Db(db => (db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().AsNoTracking().Count(), db.Set<RecordHistory>().AsNoTracking().Count()));
        var before = Count();
        await OkAsync(await PreviewAsync(Admin, await ValuesAsync(new() { ["thing"] = _x })));
        Count().Should().Be(before);
    }
}
