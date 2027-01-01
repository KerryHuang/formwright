using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic.PeriodLocks;

/// <summary>
/// #607：彙總改了結果型別（數字↔日期），已固定父單據不重算，舊型別的索引列要清掉、改回來要補上（比照公式 #597）。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class RollupResultTypeIndexTests(TestApp app) : IClassFixture<TestApp>
{
    private readonly PeriodLockRig _rig = new(app);
    private HttpClient Admin => _rig.Admin;

    private (bool Number, bool Date) Index(long fieldId, long recordId)
    {
        using var scope = app.Services.CreateScope();
        var rows = scope.ServiceProvider.GetRequiredService<DynamicDbContext>().Set<RecordIndex>()
            .Where(i => i.FieldId == fieldId && i.RecordId == recordId).ToList();
        return (rows.Any(r => r.NumberValue is not null), rows.Any(r => r.DateValue is not null));
    }

    private async Task<JsonElement> FieldAsync(string module, long id) =>
        (await JsonOf(await Admin.GetAsync($"{Base}/modules/{module}"))).GetProperty("blocks").EnumerateArray()
            .SelectMany(b => b.GetProperty("fields").EnumerateArray()).Single(f => f.GetProperty("id").GetInt64() == id);

    private async Task UpdateAsync(string module, long id, long blockId, string type, object config)
    {
        var field = await FieldAsync(module, id);
        var res = await Admin.PutAsJsonAsync($"{Base}/fields/{id}", new
        {
            blockId, type, label = new Dictionary<string, string> { ["zh-TW"] = "欄位" }, config,
            rowVersion = field.TryGetProperty("rowVersion", out var rv) ? rv.GetString() : null,
        });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    private async Task<(PeriodLockRig.Doc Doc, long Locked, long RefId, long LineDate)> SetupAsync()
    {
        var d = await _rig.SetupAsync(allowOpen: true);
        var reference = (await JsonOf(await Admin.GetAsync($"{Base}/modules/{d.Line}"))).GetProperty("blocks").EnumerateArray()
            .SelectMany(b => b.GetProperty("fields").EnumerateArray()).Single(f => f.GetProperty("type").GetString() == "reference");
        var lineDate = await AddField(Admin, d.Line, "date");
        return (d, 0, reference.GetProperty("id").GetInt64(), lineDate.Id);
    }

    [Fact]
    public async Task ChangingRollupBetweenNumberAndDate_RebuildsFrozenParentIndex_607()
    {
        var (d, _, refId, lineDate) = await SetupAsync();
        object Sum() => new { rollup = new { sourceFieldId = refId, function = "sum", aggregateFieldId = d.QtyId }, isFilterable = true };
        var rollup = await AddField(Admin, d.Key, "rollup", Sum());
        var locked = await _rig.DocAsync(d, "2020-10-15", null, 3);
        await _rig.LockAsync(d, "2020-10-31");
        Index(rollup.Id, locked).Should().Be((true, false));

        await UpdateAsync(d.Key, rollup.Id, rollup.BlockId, "rollup",
            new { rollup = new { sourceFieldId = refId, function = "max", aggregateFieldId = lineDate }, isFilterable = true });
        Index(rollup.Id, locked).Should().Be((false, false), "固定的單據保留舊值，舊型別的索引列要清掉");

        await UpdateAsync(d.Key, rollup.Id, rollup.BlockId, "rollup", Sum());
        Index(rollup.Id, locked).Should().Be((true, false), "改回數字後補上");
    }

    [Fact]
    public async Task SourceFormulaChangingResultType_RebuildsFrozenParentRollupIndex_607()
    {
        var (d, _, refId, lineDate) = await SetupAsync();
        var formula = await AddField(Admin, d.Line, "formula", new { formula = $"{{{d.QtyId}}}", resultType = "number", scale = 0 });
        var rollup = await AddField(Admin, d.Key, "rollup",
            new { rollup = new { sourceFieldId = refId, function = "max", aggregateFieldId = formula.Id }, isFilterable = true });
        var locked = await _rig.DocAsync(d, "2020-10-15", null, 3);
        await _rig.LockAsync(d, "2020-10-31");
        Index(rollup.Id, locked).Should().Be((true, false));

        await UpdateAsync(d.Line, formula.Id, formula.BlockId, "formula", new { formula = $"{{{lineDate}}}", resultType = "date" });
        Index(rollup.Id, locked).Should().Be((false, false));

        await UpdateAsync(d.Line, formula.Id, formula.BlockId, "formula", new { formula = $"{{{d.QtyId}}}", resultType = "number", scale = 0 });
        Index(rollup.Id, locked).Should().Be((true, false));
    }
}
