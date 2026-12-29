using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using ClosedXML.Excel;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// #532：金額依每筆實際位數（scaleFrom）補零——記錄回應、匯出、報表；只補零不捨位，沒有位數來源的維持原狀。
/// #531：列印的數字公式跟畫面一樣加千分位。
/// </summary>
public class AmountDecimalsApiTests : IDisposable
{
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public AmountDecimalsApiTests() => _admin = _app.AsUser();

    public void Dispose()
    {
        _app.Dispose();
        GC.SuppressFinalize(this);
    }

    private sealed record Money(long Id, string Key);

    private sealed record World(
        string Module, string Line, string Title, string LineTitle, Money Places, Money Amount, Money Total, Money Plain, Money Number, Money Price,
        long TwoPlaces, long NoDecimals, long NoSource);

    /// <summary>位數來源只能由積木包宣告（設計器不收）：直接寫進欄位設定。</summary>
    private void SetScaleFrom(long field, long source, bool parent = false, params long[] via)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var target = db.Set<Field>().Single(f => f.Id == field);
        target.Config = target.Config with { ScaleFrom = new ScaleFromConfig(source, parent, via.Length == 0 ? null : [.. via], false) };
        db.SaveChanges();
    }

    private async Task<World> MakeWorldAsync()
    {
        var module = await CreateModule(_admin);
        async Task<Money> Add(string m, string type, object config)
        {
            var f = await AddField(_admin, m, type, config);
            return new Money(f.Id, f.Key);
        }
        var places = await Add(module, "integer", new { });
        var amount = await Add(module, "currency", new { scale = 6 });
        var total = await Add(module, "formula", new { formula = $"{{{amount.Id}}} * 1", resultType = "currency", scale = 6 });
        var plain = await Add(module, "currency", new { scale = 2 });
        var number = await Add(module, "formula", new { formula = $"{{{amount.Id}}} * 10", resultType = "number", scale = 6 });
        var line = await CreateModule(_admin);
        await AddField(_admin, line, "reference", new { refTarget = new { kind = "module", key = module }, relation = "detail" });
        var price = await Add(line, "currency", new { scale = 6 });
        await Activate(_admin, module);
        await Activate(_admin, line);
        SetScaleFrom(amount.Id, places.Id);
        SetScaleFrom(total.Id, places.Id);
        SetScaleFrom(price.Id, places.Id, parent: true);
        _app.GrantBusinessGroups(module);
        _app.GrantBusinessGroups(line);
        var title = await TitleKey(_admin, module);
        var lineTitle = await TitleKey(_admin, line);

        async Task<long> Create(string name, int? decimals, decimal value)
        {
            var values = new Dictionary<string, object?> { [title] = name, [amount.Key] = value, [plain.Key] = 1 };
            if (decimals is not null) values[places.Key] = decimals;
            var res = await _admin.PostAsJsonAsync($"{Base}/modules/{module}/records", new
            {
                values,
                details = new Dictionary<string, object[]> { [line] = [new { values = new Dictionary<string, object> { [lineTitle] = "列", [price.Key] = 3 } }] },
            });
            res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
            return (await JsonOf(res)).GetProperty("id").GetInt64();
        }

        var two = await Create("兩位", 2, 1234.5m);
        var zero = await Create("零位", 0, 1000m);
        var none = await Create("未定", null, 5.5m);
        return new World(module, line, title, lineTitle, places, amount, total, plain, number, price, two, zero, none);
    }

    private async Task<JsonElement> GetAsync(string url)
    {
        var res = await _admin.GetAsync(url);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private static Dictionary<string, int> ScalesOf(JsonElement record) =>
        record.TryGetProperty("amountScales", out var s) && s.ValueKind == JsonValueKind.Object
            ? s.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetInt32())
            : [];

    [Fact]
    public async Task Records_CarryEachRecordsAmountDecimals_ListDetailAndLines()
    {
        var w = await MakeWorldAsync();

        var items = (await GetAsync($"{Base}/modules/{w.Module}/records/paged?pagesSize=50")).GetProperty("items").EnumerateArray().ToList();
        Dictionary<string, int> Listed(long id) => ScalesOf(items.Single(i => i.GetProperty("id").GetInt64() == id));
        Listed(w.TwoPlaces).Should().BeEquivalentTo(new Dictionary<string, int> { [w.Amount.Key] = 2, [w.Total.Key] = 2 });
        Listed(w.NoDecimals).Should().BeEquivalentTo(new Dictionary<string, int> { [w.Amount.Key] = 0, [w.Total.Key] = 0 });
        Listed(w.NoSource).Should().BeEmpty();

        var record = await GetAsync($"{Base}/records/{w.TwoPlaces}");
        ScalesOf(record).Should().BeEquivalentTo(new Dictionary<string, int> { [w.Amount.Key] = 2, [w.Total.Key] = 2 });
        ScalesOf(record.GetProperty("details").GetProperty(w.Line)[0]).Should().BeEquivalentTo(new Dictionary<string, int> { [w.Price.Key] = 2 });
    }

    private void Hide(params long[] fieldIds)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        foreach (var group in db.Set<PermissionGroup>().Where(g => g.Key != "mis").ToList())
            foreach (var id in fieldIds) db.Set<FieldPermission>().Add(new FieldPermission { GroupId = group.Id, FieldId = id, Access = FieldAccess.Hidden });
        db.SaveForTests();
    }

    /// <summary>#532 的位數只跟著看得到的金額走：位數來源欄看不到時，記錄照補（位數不是機密）、報表加總不補（位數探測走同一套授權）；隱藏的金額欄不列。</summary>
    [Fact]
    public async Task HiddenFields_AreNotListed_AndAHiddenSourceLeavesReportTotalsUnpadded()
    {
        var w = await MakeWorldAsync();
        var viewer = _app.AsUser("sales01");
        async Task<JsonElement> RecordAsync()
        {
            var res = await viewer.GetAsync($"{Base}/records/{w.TwoPlaces}");
            res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
            return await JsonOf(res);
        }

        Hide(w.Places.Id);
        ScalesOf(await RecordAsync()).Should().ContainKey(w.Amount.Key);
        var preview = await viewer.PostAsJsonAsync($"{Base}/reports/preview", Definition(w, [Sum(w.Amount.Id)]));
        var body = await preview.Content.ReadAsStringAsync();
        preview.StatusCode.Should().Be(HttpStatusCode.OK, body);
        var result = await JsonOf(preview);
        result.GetProperty("state").GetString().Should().Be("ok", body);
        AmountDecimalsOf(result.GetProperty("columns")[0]).Should().BeNull();

        Hide(w.Amount.Id);
        var masked = await RecordAsync();
        masked.GetProperty("values").TryGetProperty(w.Amount.Key, out _).Should().BeFalse();
        ScalesOf(masked).Keys.Should().NotContain(w.Amount.Key);
    }

    [Fact]
    public async Task Export_Csv_PadsToTheRecordsDecimals_NoThousands()
    {
        var w = await MakeWorldAsync();

        var res = await _admin.GetAsync($"{Base}/modules/{w.Module}/export?format=csv");
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        var csv = Encoding.UTF8.GetString(await res.Content.ReadAsByteArrayAsync()).TrimStart('\uFEFF')
            .Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split(',')).ToList();
        // 測試欄位的標籤都一樣：匯出欄序就是模組結構的欄位順序
        var order = (await GetAsync($"{Base}/modules/{w.Module}")).GetProperty("blocks").EnumerateArray()
            .SelectMany(b => b.GetProperty("fields").EnumerateArray()).Select(f => f.GetProperty("key").GetString()!).ToList();
        string Cell(string title, string key) => csv.Skip(1).Single(r => r[order.IndexOf(w.Title)] == title)[order.IndexOf(key)];

        Cell("兩位", w.Amount.Key).Should().Be("1234.50");
        Cell("兩位", w.Total.Key).Should().Be("1234.50");
        Cell("零位", w.Amount.Key).Should().Be("1000");
        Cell("未定", w.Amount.Key).Should().Be("5.500000");   // 沒有位數來源的值：照欄位位數，維持原狀
        Cell("兩位", w.Plain.Key).Should().Be("1.00");
    }

    [Fact]
    public async Task Export_Xlsx_StaysNumeric_WithTheRecordsNumberFormat()
    {
        var w = await MakeWorldAsync();

        var res = await _admin.GetAsync($"{Base}/modules/{w.Module}/export?format=xlsx");
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        using var book = new XLWorkbook(new MemoryStream(await res.Content.ReadAsByteArrayAsync()));
        var cells = book.Worksheets.First().CellsUsed().Where(c => c.Value.IsNumber).ToList();
        List<string> Formats(double value) => cells.Where(c => c.Value.GetNumber() == value).Select(c => c.Style.NumberFormat.Format).ToList();

        Formats(1234.5).Should().HaveCount(2).And.OnlyContain(f => f == "#,##0.00####");
        Formats(1000).Should().HaveCount(2).And.OnlyContain(f => f == "#,##0");
        Formats(5.5).Should().HaveCount(2).And.OnlyContain(f => f == "" || f == "General");
    }

    private object Definition(World w, object[] measures, object[]? columns = null, int? placesFilter = null)
    {
        object Ref(long field) => new { source = "main", fieldId = field, viaFieldId = (long?)null };
        return new Dictionary<string, object?>
        {
            ["version"] = 1, ["mainModuleKey"] = w.Module, ["child"] = null, ["columns"] = (columns ?? []).Select(c => Ref((long)c)).ToArray(),
            ["groups"] = Array.Empty<object>(), ["measures"] = measures,
            ["filters"] = placesFilter is { } p ? [new { field = Ref(w.Places.Id), op = "eq", value = p }] : Array.Empty<object>(),
            ["primaryDateField"] = null, ["dateRange"] = null, ["sort"] = Array.Empty<object>(), ["viz"] = "table",
        };
    }

    private static object Sum(long field, string id = "s") =>
        new { id, kind = "sum", field = new { source = "main", fieldId = field, viaFieldId = (long?)null }, condition = (object?)null };

    private async Task<JsonElement> PreviewAsync(object body)
    {
        var res = await _admin.PostAsJsonAsync($"{Base}/reports/preview", body);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var result = await JsonOf(res);
        result.GetProperty("state").GetString().Should().Be("ok");
        return result;
    }

    private static int? AmountDecimalsOf(JsonElement column) =>
        column.TryGetProperty("amountDecimals", out var d) && d.ValueKind == JsonValueKind.Number ? d.GetInt32() : null;

    [Fact]
    public async Task Report_Totals_PadOnlyWhenEveryRecordUsesTheSameDecimals()
    {
        var w = await MakeWorldAsync();
        object[] measures = [Sum(w.Amount.Id), Sum(w.Plain.Id, "p")];

        var uniform = await PreviewAsync(Definition(w, measures, placesFilter: 2));
        var columns = uniform.GetProperty("columns").EnumerateArray().ToDictionary(c => c.GetProperty("key").GetString()!);
        AmountDecimalsOf(columns["s"]).Should().Be(2);
        AmountDecimalsOf(columns["p"]).Should().BeNull();   // 沒有位數來源

        var mixed = await PreviewAsync(Definition(w, measures));
        AmountDecimalsOf(mixed.GetProperty("columns")[0]).Should().BeNull();
    }

    [Fact]
    public async Task Report_DetailRows_PadEachRowToItsOwnDecimals()
    {
        var w = await MakeWorldAsync();

        var result = await PreviewAsync(Definition(w, [], columns: [w.Places.Id, w.Amount.Id]));

        var rows = result.GetProperty("detailRows").EnumerateArray().ToList();
        var scales = result.GetProperty("detailDecimals").EnumerateArray().ToList();
        scales.Should().HaveCount(rows.Count);
        int? ScaleOfAmount(decimal amount)
        {
            var i = rows.FindIndex(r => r[1].GetDecimal() == amount);
            scales[i][0].ValueKind.Should().Be(JsonValueKind.Null);   // 位數欄自己不是金額
            return scales[i][1].ValueKind == JsonValueKind.Number ? scales[i][1].GetInt32() : null;
        }
        ScaleOfAmount(1234.5m).Should().Be(2);
        ScaleOfAmount(1000m).Should().Be(0);
        ScaleOfAmount(5.5m).Should().BeNull();
    }

    [Fact]
    public async Task Report_Export_FormatsAmountCells()
    {
        var w = await MakeWorldAsync();
        var created = await _admin.PostAsJsonAsync($"{Base}/reports", new { name = "金額", definition = Definition(w, [Sum(w.Amount.Id)], columns: [w.Amount.Id]) });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var id = (await JsonOf(created)).GetProperty("id").GetInt64();

        var res = await _admin.GetAsync($"{Base}/reports/{id}/export");

        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        using var book = new XLWorkbook(new MemoryStream(await res.Content.ReadAsByteArrayAsync()));
        var cells = book.Worksheets.First().CellsUsed().Where(c => c.Value.IsNumber).ToList();
        cells.Single(c => c.Value.GetNumber() == 1234.5).Style.NumberFormat.Format.Should().Be("#,##0.00##");
        cells.Single(c => c.Value.GetNumber() == 1000).Style.NumberFormat.Format.Should().Be("#,##0");
        cells.Single(c => c.Value.GetNumber() == 5.5).Style.NumberFormat.Format.Should().BeOneOf("", "General");
    }

    /// <summary>會計套件有很多金額是「數字公式／小數欄位＋直接取位數」（含稅總計、已收金額）；經參照取位數的是單位數量，不算金額。</summary>
    [Fact]
    public async Task NumberAndDecimalAmounts_WithADirectSource_PadLikeCurrency_UnitQuantitiesDoNot()
    {
        var unit = await CreateModule(_admin);
        var unitDecimals = await AddField(_admin, unit, "integer", new { });
        await Activate(_admin, unit);
        var module = await CreateModule(_admin);
        var places = await AddField(_admin, module, "integer", new { });
        var amount = await AddField(_admin, module, "currency", new { scale = 6 });
        var sum = await AddField(_admin, module, "formula", new { formula = $"{{{amount.Id}}} * 10", resultType = "number", scale = 6 });
        var received = await AddField(_admin, module, "decimal", new { scale = 6 });
        var unitRef = await AddField(_admin, module, "reference", new { refTarget = new { kind = "module", key = unit } });
        var quantity = await AddField(_admin, module, "decimal", new { scale = 3 });
        await Activate(_admin, module);
        SetScaleFrom(sum.Id, places.Id);
        SetScaleFrom(received.Id, places.Id);
        SetScaleFrom(quantity.Id, unitDecimals.Id, false, unitRef.Id);
        _app.GrantBusinessGroups(unit);
        _app.GrantBusinessGroups(module);
        var unitRecord = await _admin.PostAsJsonAsync($"{Base}/modules/{unit}/records", new
        {
            values = new Dictionary<string, object> { [await TitleKey(_admin, unit)] = "公斤", [unitDecimals.Key] = 2 },
        });
        unitRecord.StatusCode.Should().Be(HttpStatusCode.Created, await unitRecord.Content.ReadAsStringAsync());
        var title = await TitleKey(_admin, module);
        var created = await _admin.PostAsJsonAsync($"{Base}/modules/{module}/records", new
        {
            values = new Dictionary<string, object>
            {
                [title] = "單", [places.Key] = 2, [amount.Key] = 1234.5m, [received.Key] = 2000, [quantity.Key] = 3,
                [unitRef.Key] = (await JsonOf(unitRecord)).GetProperty("id").GetInt64(),
            },
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var id = (await JsonOf(created)).GetProperty("id").GetInt64();

        ScalesOf(await GetAsync($"{Base}/records/{id}")).Should()
            .BeEquivalentTo(new Dictionary<string, int> { [sum.Key] = 2, [received.Key] = 2 });

        var template = await _admin.PostAsJsonAsync($"{Base}/modules/{module}/print-templates", new
        {
            key = "amounts", name = new Dictionary<string, string> { ["zh-TW"] = "範本" }, active = true,
            body = $"<p>[{{{{{sum.Key}}}}}]</p><p>[{{{{{received.Key}}}}}]</p><p>[{{{{{quantity.Key}}}}}]</p>",
        });
        template.StatusCode.Should().Be(HttpStatusCode.Created, await template.Content.ReadAsStringAsync());
        var printed = await _admin.GetAsync($"{Base}/records/{id}/print/amounts");
        printed.StatusCode.Should().Be(HttpStatusCode.OK, await printed.Content.ReadAsStringAsync());
        (await printed.Content.ReadAsStringAsync()).Should().Contain("<p>[12,345.00]</p>").And.Contain("<p>[2,000.00]</p>").And.Contain("<p>[3]</p>");
    }

    [Fact]
    public async Task Print_531_NumberFormulaGroupsThousands_LikeTheScreen()
    {
        var w = await MakeWorldAsync();
        var template = await _admin.PostAsJsonAsync($"{Base}/modules/{w.Module}/print-templates", new
        {
            key = "amounts", name = new Dictionary<string, string> { ["zh-TW"] = "範本" }, active = true,
            body = $"<p>[{{{{{w.Number.Key}}}}}]</p><p>[{{{{{w.Amount.Key}}}}}]</p>",
        });
        template.StatusCode.Should().Be(HttpStatusCode.Created, await template.Content.ReadAsStringAsync());

        var res = await _admin.GetAsync($"{Base}/records/{w.TwoPlaces}/print/amounts");

        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        (await res.Content.ReadAsStringAsync()).Should().Contain("<p>[12,345]</p>").And.Contain("<p>[1,234.50]</p>");
    }
}
