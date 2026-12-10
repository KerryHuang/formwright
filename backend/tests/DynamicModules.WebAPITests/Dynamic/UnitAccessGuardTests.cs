using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.TestSupport;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using L = DynamicModules.WebAPITests.Dynamic.AppTestPackagesLookup;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>s2g1 修正輪 A2～A4：權限不足的使用者不能經查表、候選、位數訊息改寫或探查資料。甲 0 位、乙 3 位。</summary>
[Trait("Category", "Postgres")]
public class UnitAccessGuardTests : PartnerEventTestKit
{
    private long _a, _b, _x;
    private HttpClient Sales => App.AsUser("sales01");

    private async Task SetupAsync()
    {
        await L.ImportBothAsync(Admin);
        var name = await KeyAsync(L.Measure, "name");
        _a = Rows(L.Measure).Single(r => r.Values.GetProperty(name).GetString() == "甲").Id;
        _b = Rows(L.Measure).Single(r => r.Values.GetProperty(name).GetString() == "乙").Id;
        _x = await CreateAsync(L.Thing, new() { ["name"] = "X", ["baseMeasure"] = _a, ["price"] = 10 },
            new() { [L.ThingAlt] = [new() { ["measure"] = _b, ["factor"] = 24, ["active"] = true }] });
    }

    private async Task<Dictionary<string, object?>> ValuesAsync(string module, Dictionary<string, object?> byLabel)
    {
        var f = await FieldsByLabel(Admin, module);
        return byLabel.ToDictionary(kv => f[kv.Key], kv => kv.Value);
    }

    private async Task<object> DocBodyAsync(Dictionary<string, object?> line) => new
    {
        values = await ValuesAsync(L.Doc, new() { ["no"] = "D1" }),
        details = new Dictionary<string, object> { [L.Line] = new[] { new { values = await ValuesAsync(L.Line, line) } } }
    };

    private async Task<long> NewDocAsync(HttpClient client, Dictionary<string, object?> line)
    {
        var res = await client.PostAsJsonAsync($"{Base}/modules/{L.Doc}/records", await DocBodyAsync(line));
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    private async Task<HttpResponseMessage> SaveLineAsync(HttpClient client, long id, Dictionary<string, object?> line)
    {
        var record = await RecordAsync(id);
        var row = record.GetProperty("details").GetProperty(L.Line)[0];
        return await client.PutAsJsonAsync($"{Base}/records/{id}", new
        {
            values = new Dictionary<string, object?>(),
            rowVersion = record.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object>
            {
                [L.Line] = new[] { new { id = row.GetProperty("id").GetInt64(), rowVersion = row.GetProperty("rowVersion").GetString(),
                    values = await ValuesAsync(L.Line, line) } }
            }
        });
    }

    private async Task ReadOnlyForSalesAsync(string module, string field)
    {
        var fieldKey = await KeyAsync(module, field);
        Db(db =>
        {
            var id = db.Set<Field>().Single(f => f.Key == fieldKey).Id;
            var group = db.Set<PermissionGroup>().Single(g => g.Key == "sales");
            db.Set<FieldPermission>().Add(new FieldPermission { GroupId = group.Id, FieldId = id, Access = FieldAccess.ReadOnly });
            return db.SaveForTests();
        });
    }

    private async Task<string> LineNumberAsync(string field) =>
        Rows(L.Line).Last().Values.GetProperty(await KeyAsync(L.Line, field)).ToString();

    [Fact]
    public async Task A2_ForgedReadOnlyUnit_Update_KeepsStoredFactorAndPrice()
    {
        await SetupAsync();
        var id = await NewDocAsync(Admin, new() { ["thing"] = _x, ["measure"] = _a, ["qty"] = 1 });
        Grant(L.Doc, L.Line, L.Thing, L.ThingAlt, L.Measure);
        await ReadOnlyForSalesAsync(L.Line, "measure");
        var res = await SaveLineAsync(Sales, id, new() { ["measure"] = _b, ["qty"] = 2 });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        (await LineNumberAsync("measure")).Should().Be(_a.ToString());
        decimal.Parse(await LineNumberAsync("factor")).Should().Be(1);
        decimal.Parse(await LineNumberAsync("price")).Should().Be(10);
    }

    [Fact]
    public async Task A2_ForgedReadOnlyUnit_CreateAndPreview_UsesServerDefault()
    {
        await SetupAsync();
        Grant(L.Doc, L.Line, L.Thing, L.ThingAlt, L.Measure);
        await ReadOnlyForSalesAsync(L.Line, "measure");
        var preview = await Sales.PostAsJsonAsync($"{Base}/modules/{L.Line}/rows/preview",
            new { values = await ValuesAsync(L.Line, new() { ["thing"] = _x, ["measure"] = _b }), header = new Dictionary<string, object>() });
        var previewBody = await preview.Content.ReadAsStringAsync();
        preview.StatusCode.Should().Be(HttpStatusCode.OK, previewBody);
        var factorKey = await KeyAsync(L.Line, "factor");
        var values = JsonDocument.Parse(previewBody).RootElement.GetProperty("patch");
        values.TryGetProperty(factorKey, out var factor).Should().BeTrue(previewBody);
        factor.ValueKind.Should().Be(JsonValueKind.Number, previewBody);
        factor.GetDecimal().Should().Be(1, previewBody);
        await NewDocAsync(Sales, new() { ["thing"] = _x, ["measure"] = _b, ["qty"] = 1 });
        // 唯讀欄位的偽造值（乙、換算 24）不得影響換算率
        decimal.Parse(await LineNumberAsync("factor")).Should().Be(1);
    }

    /// <summary>不可寫的單價列進 manualKeys（又沒送值）不能擋掉換品項時的帶價（N1）。</summary>
    [Fact]
    public async Task N1_ForgedManualKeys_OnReadOnlyPrice_StillFilled()
    {
        await SetupAsync();
        var y = await CreateAsync(L.Thing, new() { ["name"] = "Y", ["baseMeasure"] = _a, ["price"] = 20 });
        var id = await NewDocAsync(Admin, new() { ["thing"] = _x, ["measure"] = _a, ["qty"] = 1 });
        Grant(L.Doc, L.Line, L.Thing, L.ThingAlt, L.Measure);
        await ReadOnlyForSalesAsync(L.Line, "price");
        var record = await RecordAsync(id);
        var row = record.GetProperty("details").GetProperty(L.Line)[0];
        var price = await KeyAsync(L.Line, "price");
        var values = await ValuesAsync(L.Line, new() { ["thing"] = y });

        var preview = await Sales.PostAsJsonAsync($"{Base}/modules/{L.Line}/rows/preview", new
        {
            values, previous = row.GetProperty("values"), headerValues = new Dictionary<string, object>(),
            recordId = row.GetProperty("id").GetInt64(), manualKeys = new[] { price }
        });
        var previewBody = await preview.Content.ReadAsStringAsync();
        preview.StatusCode.Should().Be(HttpStatusCode.OK, previewBody);
        var patch = JsonDocument.Parse(previewBody).RootElement.GetProperty("patch");
        patch.TryGetProperty(price, out var shown).Should().BeTrue(previewBody);
        shown.GetDecimal().Should().Be(20, previewBody);

        var res = await Sales.PutAsJsonAsync($"{Base}/records/{id}", new
        {
            values = new Dictionary<string, object?>(),
            rowVersion = record.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object>
            {
                [L.Line] = new[] { new { id = row.GetProperty("id").GetInt64(), rowVersion = row.GetProperty("rowVersion").GetString(),
                    values, manualKeys = new[] { price } } }
            }
        });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        decimal.Parse(await LineNumberAsync("price")).Should().Be(20);
    }

    [Fact]
    public async Task A3_LookupCandidates_UnreadableParent_Empty()
    {
        await SetupAsync();
        Grant(L.Doc, L.Line, L.Measure);
        var key = await KeyAsync(L.Line, "measure");
        var res = await Sales.GetAsync($"{Base}/modules/{L.Measure}/records/light?sourceModule={L.Line}&sourceField={key}&parentValue={_x}");
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.OK, body);
        body.Should().NotContain("甲").And.NotContain("乙");
    }

    /// <summary>
    /// 候選模式：值沒改、查表條件改了而重驗時（新參照值驗證不會先擋），讀不到目標模組、或那筆記錄在資料範圍外的人
    /// 看不到它的標題（#277 M1）。
    /// </summary>
    [Theory]
    [InlineData("allVisible", true)]
    [InlineData("noRead", false)]
    [InlineData("outOfScope", false)]
    public async Task LookupNotCandidate_TitleOnlyWhenReadable(string access, bool showsTitle)
    {
        await SetupAsync();
        var y = await CreateAsync(L.Thing, new() { ["name"] = "Y", ["baseMeasure"] = _a, ["price"] = 20 });
        var id = await NewDocAsync(Admin, new() { ["thing"] = _x, ["measure"] = _b, ["qty"] = 1 });
        Grant(L.Doc, L.Line, L.Thing, L.ThingAlt);
        if (access != "noRead") Grant(L.Measure);
        if (access == "outOfScope")
            Db(db =>
            {
                var moduleId = db.Set<Module>().Single(m => m.Key == L.Measure).Id;
                foreach (var group in db.Set<PermissionGroup>().Where(g => g.Key != "mis").ToList())
                    db.Set<ModuleDataScope>().Add(new ModuleDataScope { ModuleId = moduleId, GroupId = group.Id, Scope = DataScope.Own });
                return 0;
            });

        var record = await RecordAsync(id);
        var row = record.GetProperty("details").GetProperty(L.Line)[0];
        // 單位當成手填的值保留原值（帶值鏈不重算），查表條件（品項）改了才會重驗它
        var res = await Sales.PutAsJsonAsync($"{Base}/records/{id}", new
        {
            values = new Dictionary<string, object?>(),
            rowVersion = record.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object>
            {
                [L.Line] = new[] { new { id = row.GetProperty("id").GetInt64(), rowVersion = row.GetProperty("rowVersion").GetString(),
                    values = await ValuesAsync(L.Line, new() { ["thing"] = y, ["measure"] = _b }),
                    manualKeys = new[] { await KeyAsync(L.Line, "measure") } } }
            }
        });

        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("可選的範圍內");
        if (showsTitle) body.Should().Contain("乙");
        else body.Should().NotContain("乙");
    }

    [Fact]
    public async Task A4_ScaleMessage_UnreadableSource_NoTitle()
    {
        await SetupAsync();
        var id = await NewDocAsync(Admin, new() { ["thing"] = _x, ["measure"] = _a, ["qty"] = 1 });
        Grant(L.Doc, L.Line, L.Thing, L.ThingAlt);
        var res = await SaveLineAsync(Sales, id, new() { ["qty"] = 1.5m });
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("0").And.NotContain("甲");
    }
}
