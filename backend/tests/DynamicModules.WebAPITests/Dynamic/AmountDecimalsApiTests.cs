using System.Collections.Concurrent;
using System.Data.Common;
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
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// #532：金額依每筆實際位數（scaleFrom）補零——記錄回應、匯出、報表；只補零不捨位，沒有位數來源的維持原狀。
/// #531：列印的數字公式跟畫面一樣加千分位。
/// </summary>
[Trait("Category", "Postgres")]
public class AmountDecimalsApiTests : IDisposable
{
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;
    private readonly CommandLog _log = new();

    public AmountDecimalsApiTests()
    {
        _app.Interceptors.Add(_log);
        _admin = _app.AsUser();
    }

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

    // ---- 審查後的修正（#532 修正輪） ----

    /// <summary>記 EF 送出的讀取指令：用來看查詢數是否隨列數成長、有沒有載入記錄（只有載記錄的查詢會取 ValuesJson）。</summary>
    private sealed class CommandLog : DbCommandInterceptor
    {
        private readonly ConcurrentQueue<string> _commands = new();

        public int Count => _commands.Count;

        public int RecordReads => _commands.Count(c => c.Contains("ValuesJson", StringComparison.Ordinal));

        /// <summary>讀記錄內容的查詢（不含寫入）。</summary>
        public int RecordSelects => _commands.Count(c => c.TrimStart().StartsWith("SELECT", StringComparison.Ordinal) && c.Contains("ValuesJson", StringComparison.Ordinal));

        public void Reset() => _commands.Clear();

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            _commands.Enqueue(command.CommandText);
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            _commands.Enqueue(command.CommandText);
            return result;
        }
    }

    private async Task<long> NewRecord(string module, Dictionary<string, object?> values, Dictionary<string, object[]>? details = null)
    {
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{module}/records", new { values, details });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    /// <summary>品項當主模組、訂單明細當子模組：表頭（訂單）不是主模組。回傳 (品項模組, 明細模組, 明細的品項欄, 單價欄, 加一張訂單)。</summary>
    private async Task<(string Item, string Line, long ItemRef, Money Price, long ItemId, Func<int, Task> AddOrder)> MakeItemLinesAsync()
    {
        var item = await CreateModule(_admin);
        await Activate(_admin, item);
        var order = await CreateModule(_admin);
        var places = await AddField(_admin, order, "integer", new { });
        var line = await CreateModule(_admin);
        await AddField(_admin, line, "reference", new { refTarget = new { kind = "module", key = order }, relation = "detail" });
        var itemRef = await AddField(_admin, line, "reference", new { refTarget = new { kind = "module", key = item } });
        var price = await AddField(_admin, line, "currency", new { scale = 6 });
        await Activate(_admin, order);
        await Activate(_admin, line);
        SetScaleFrom(price.Id, places.Id, parent: true);
        foreach (var m in new[] { item, order, line }) _app.GrantBusinessGroups(m);
        var itemTitle = await TitleKey(_admin, item);
        var orderTitle = await TitleKey(_admin, order);
        var lineTitle = await TitleKey(_admin, line);
        var itemId = await NewRecord(item, new() { [itemTitle] = "螺絲" });
        var n = 0;
        async Task AddOrder(int decimals)
        {
            n++;
            await NewRecord(order, new() { [orderTitle] = $"單{n}", [places.Key] = decimals }, new()
            {
                [line] = [new { values = new Dictionary<string, object> { [lineTitle] = $"列{n}", [itemRef.Key] = itemId, [price.Key] = n } }],
            });
        }
        return (item, line, itemRef.Id, new Money(price.Id, price.Key), itemId, AddOrder);
    }

    private static object LineReport(string main, string child, long link, long column) => new Dictionary<string, object?>
    {
        ["version"] = 1, ["mainModuleKey"] = main, ["child"] = new { moduleKey = child, linkFieldId = link },
        ["columns"] = new[] { new { source = "child", fieldId = column, viaFieldId = (long?)null } },
        ["groups"] = Array.Empty<object>(), ["measures"] = Array.Empty<object>(), ["filters"] = Array.Empty<object>(),
        ["primaryDateField"] = null, ["dateRange"] = null, ["sort"] = Array.Empty<object>(), ["viz"] = "table",
    };

    private static List<(decimal Value, int? Scale)> DetailAmounts(JsonElement result)
    {
        var rows = result.GetProperty("detailRows").EnumerateArray().ToList();
        var scales = result.GetProperty("detailDecimals").EnumerateArray().ToList();
        scales.Should().HaveCount(rows.Count);
        return rows.Select((r, i) => (r[0].GetDecimal(), scales[i][0].ValueKind == JsonValueKind.Number ? scales[i][0].GetInt32() : (int?)null))
            .OrderBy(x => x.Item1).ToList();
    }

    [Fact]
    public async Task Report_ChildRowsWhoseHeaderIsNotTheMainModule_PadPerRow_WithoutAQueryPerRow()
    {
        var w = await MakeItemLinesAsync();
        await w.AddOrder(2);
        await w.AddOrder(0);
        var definition = LineReport(w.Item, w.Line, w.ItemRef, w.Price.Id);
        async Task<(int Queries, List<(decimal, int?)> Rows)> Run()
        {
            _log.Reset();
            var result = await PreviewAsync(definition);
            return (_log.Count, DetailAmounts(result));
        }

        var few = await Run();
        few.Rows.Should().Equal((1m, 2), (2m, 0));
        for (var i = 0; i < 5; i++) await w.AddOrder(1);
        var many = await Run();

        many.Rows.Should().HaveCount(7).And.ContainInOrder((1m, 2), (2m, 0), (3m, 1));
        many.Queries.Should().Be(few.Queries, "表頭要一次查回，不是一列查一次");
    }

    /// <summary>同一個金額欄在明細放兩次（驗證器允許）：兩欄都補，不丟例外。</summary>
    [Fact]
    public async Task Report_SameAmountColumnTwice_PadsBoth()
    {
        var m = await MakeSmallAsync();
        await NewSmall(m, 2, 1.5m);
        var column = new { source = "main", fieldId = m.Amount.Id, viaFieldId = (long?)null };

        var result = await PreviewAsync(new Dictionary<string, object?>
        {
            ["version"] = 1, ["mainModuleKey"] = m.Module, ["child"] = null, ["columns"] = new[] { column, column },
            ["groups"] = Array.Empty<object>(), ["measures"] = Array.Empty<object>(), ["filters"] = Array.Empty<object>(),
            ["primaryDateField"] = null, ["dateRange"] = null, ["sort"] = Array.Empty<object>(), ["viz"] = "table",
        });

        result.GetProperty("detailDecimals")[0].EnumerateArray().Select(x => x.GetInt32()).Should().Equal(2, 2);
    }

    private sealed record Small(string Module, string Title, Money Places, Money Amount);

    private async Task<Small> MakeSmallAsync(bool amountIndexed = false, bool placesIndexed = false)
    {
        var module = await CreateModule(_admin);
        var places = await AddField(_admin, module, "integer", new { isFilterable = placesIndexed });
        var amount = await AddField(_admin, module, "currency", new { scale = 2, isFilterable = amountIndexed });
        await Activate(_admin, module);
        SetScaleFrom(amount.Id, places.Id);
        _app.GrantBusinessGroups(module);
        return new Small(module, await TitleKey(_admin, module), new(places.Id, places.Key), new(amount.Id, amount.Key));
    }

    private static object SumReport(Small m, object[]? filters = null) => new Dictionary<string, object?>
    {
        ["version"] = 1, ["mainModuleKey"] = m.Module, ["child"] = null, ["columns"] = Array.Empty<object>(),
        ["groups"] = Array.Empty<object>(), ["measures"] = new[] { Sum(m.Amount.Id) }, ["filters"] = filters ?? [],
        ["primaryDateField"] = null, ["dateRange"] = null, ["sort"] = Array.Empty<object>(), ["viz"] = "table",
    };

    private static object Where(long field, string op, object value) =>
        new { field = new { source = "main", fieldId = field, viaFieldId = (long?)null }, op, value };

    private Task<long> NewSmall(Small m, long? places, decimal amount)
    {
        var values = new Dictionary<string, object?> { [m.Title] = $"{places}/{amount}", [m.Amount.Key] = amount };
        if (places is not null) values[m.Places.Key] = places;
        return NewRecord(m.Module, values);
    }

    private async Task<int?> TotalDecimals(object definition) =>
        AmountDecimalsOf((await PreviewAsync(definition)).GetProperty("columns")[0]);

    /// <summary>加總的位數和清單一樣夾在 0 到欄位位數之間：大於欄位位數、負數、超大值。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Report_TotalDecimals_AreClampedToTheFieldScale(bool indexed)
    {
        var m = await MakeSmallAsync(indexed, indexed);
        // 金額用整數：位數是負數的那筆輸入驗證只收整數
        await NewSmall(m, 4, 1);
        await NewSmall(m, -1, 2);
        await NewSmall(m, 3_000_000_000, 3);
        object Of(decimal amount) => SumReport(m, [Where(m.Amount.Id, "eq", amount)]);

        (await TotalDecimals(Of(1))).Should().Be(2);
        (await TotalDecimals(Of(2))).Should().Be(0);
        (await TotalDecimals(Of(3))).Should().Be(2);
    }

    /// <summary>範圍內有任何一筆位數空白就不補（手冊「全部相同才補」）。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Report_Totals_AreNotPadded_WhenAnyRecordHasNoDecimals(bool indexed)
    {
        var m = await MakeSmallAsync(indexed, indexed);
        await NewSmall(m, 2, 1.5m);
        (await TotalDecimals(SumReport(m))).Should().Be(2);

        await NewSmall(m, null, 2.5m);

        (await TotalDecimals(SumReport(m))).Should().BeNull();
    }

    /// <summary>位數探測不為了補零另外載記錄：SQL 路徑只用 SQL 探測（位數欄沒索引就不補），記憶體路徑用已載入的列。</summary>
    [Theory]
    [InlineData(true, false, "sql", null, 0)]
    [InlineData(true, true, "sql", 2, 0)]
    [InlineData(false, false, "memory", 2, 1)]
    public async Task Report_DecimalsProbe_NeverAddsARecordLoad(bool amountIndexed, bool placesIndexed, string engine, int? decimals, int loads)
    {
        var m = await MakeSmallAsync(amountIndexed, placesIndexed);
        await NewSmall(m, 2, 1.5m);
        _log.Reset();

        var result = await PreviewAsync(SumReport(m));

        result.GetProperty("engine").GetString().Should().Be(engine);
        AmountDecimalsOf(result.GetProperty("columns")[0]).Should().Be(decimals);
        _log.RecordReads.Should().Be(loads);
    }

    [Fact]
    public async Task Report_Statement_PadsOnlyWhenAllRecordsShareDecimals()
    {
        var m = await MakeSmallAsync();
        await NewSmall(m, 2, 1.5m);
        object Statement() => new Dictionary<string, object?>
        {
            ["version"] = 1, ["mainModuleKey"] = m.Module, ["child"] = null, ["columns"] = Array.Empty<object>(),
            ["groups"] = Array.Empty<object>(), ["measures"] = new[] { Sum(m.Amount.Id) }, ["filters"] = Array.Empty<object>(),
            ["primaryDateField"] = null, ["dateRange"] = null, ["sort"] = Array.Empty<object>(), ["viz"] = "table",
            ["layout"] = new
            {
                kind = "statement", columnGroup = (object?)null,
                lines = new[]
                {
                    new
                    {
                        id = "a", type = "data", label = new Dictionary<string, string> { ["zh-TW"] = "合計" }, filters = Array.Empty<object>(),
                        valueField = (object?)null, expand = (object?)null, expression = (string?)null, negate = false, indent = 0, bold = false,
                        format = "number", decimals = (int?)null,
                    },
                },
            },
        };
        async Task<int?> Decimals() => AmountDecimalsOf((await PreviewAsync(Statement())).GetProperty("statement").GetProperty("columns")[0]);

        (await Decimals()).Should().Be(2);
        await NewSmall(m, null, 2.5m);
        (await Decimals()).Should().BeNull();
    }

    [Fact]
    public async Task Report_ChildRows_PadByTheMainRecordsDecimals()
    {
        var w = await MakeWorldAsync();
        var link = (await GetAsync($"{Base}/modules/{w.Line}")).GetProperty("blocks").EnumerateArray()
            .SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("type").GetString() == "reference").GetProperty("id").GetInt64();

        var result = await PreviewAsync(LineReport(w.Module, w.Line, link, w.Price.Id));

        result.GetProperty("detailDecimals").EnumerateArray()
            .Select(r => r[0].ValueKind == JsonValueKind.Number ? r[0].GetInt32() : (int?)null)
            .Should().BeEquivalentTo(new int?[] { 2, 0, null });
    }

    /// <summary>
    /// #594：位數經兩層參照（帳戶 → 幣別）取得、每筆都指向不同的帳戶與幣別時，清單、明細、關聯清單、匯出與公式整批重算的查詢次數都不隨筆數成長。
    /// </summary>
    [Fact]
    public async Task Issue594_DecimalsThroughReferences_WithoutAQueryPerRow()
    {
        async Task<(string Key, string Title)> Module() { var k = await CreateModule(_admin); return (k, await TitleKey(_admin, k)); }
        Task<(long Id, string Key, long BlockId)> Ref(string holder, string target, string? relation = null) => AddField(_admin, holder, "reference",
            relation is null ? new { refTarget = new { kind = "module", key = target } } : new { refTarget = new { kind = "module", key = target }, relation });
        var (currency, account, owner, order, line) = (await Module(), await Module(), await Module(), await Module(), await Module());
        var places = await AddField(_admin, currency.Key, "integer", new { });
        var ofCurrency = await Ref(account.Key, currency.Key);
        var ofAccount = await Ref(order.Key, account.Key);
        var ofOwner = await Ref(order.Key, owner.Key);
        var amount = await AddField(_admin, order.Key, "currency", new { scale = 6 });
        var total = await AddField(_admin, order.Key, "formula", new { formula = $"{{{amount.Id}}} / 3 * 1", resultType = "currency", scale = 6, isFilterable = true });
        await Ref(line.Key, order.Key, "detail");
        var lineAccount = await Ref(line.Key, account.Key);
        var price = await AddField(_admin, line.Key, "currency", new { scale = 6 });
        foreach (var m in new[] { currency, account, owner, order, line }) await Activate(_admin, m.Key);
        foreach (var m in new[] { currency, account, owner, order, line }) _app.GrantBusinessGroups(m.Key);
        SetScaleFrom(amount.Id, places.Id, via: [ofAccount.Id, ofCurrency.Id]);
        SetScaleFrom(total.Id, places.Id, via: [ofAccount.Id, ofCurrency.Id]);
        SetScaleFrom(price.Id, places.Id, via: [lineAccount.Id, ofCurrency.Id]);
        var ownerId = await NewRecord(owner.Key, new() { [owner.Title] = "業主" });
        async Task<long> Account(int decimals) => await NewRecord(account.Key, new()
        {
            [account.Title] = "帳戶", [ofCurrency.Key] = await NewRecord(currency.Key, new() { [currency.Title] = $"幣別{decimals}", [places.Key] = decimals })
        });
        // 第 i 筆的位數是 i % 4；明細列數等於參數，每列也各指一個帳戶
        async Task<long> Order(int decimals, int lines)
        {
            var rows = new List<object>();
            for (var i = 0; i < lines; i++)
                rows.Add(new { values = new Dictionary<string, object> { [line.Title] = "列", [lineAccount.Key] = await Account(i % 4), [price.Key] = 7 } });
            return await NewRecord(order.Key, new() { [order.Title] = "單", [ofAccount.Key] = await Account(decimals), [ofOwner.Key] = ownerId, [amount.Key] = 5 },
                new() { [line.Key] = [.. rows] });
        }
        async Task<(int Count, T Value)> Measure<T>(Func<Task<T>> run, bool recordsOnly = false)
        {
            await run();   // 排除第一次載入的快取
            _log.Reset();
            var value = await run();
            return (recordsOnly ? _log.RecordSelects : _log.Count, value);
        }
        async Task<List<int>> Items(string url) => (await GetAsync(url)).GetProperty("items").EnumerateArray().OrderBy(i => i.GetProperty("id").GetInt64())
            .Select(i => ScalesOf(i)[amount.Key]).ToList();
        var multiplier = 1;
        // 重算後每張單存的值與索引，依編號：除不盡的小數才看得出有沒有依各自的位數取位
        List<(decimal Stored, long? Scaled)> Totals()
        {
            using var scope = _app.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            var moduleId = db.Set<Module>().Single(m => m.Key == order.Key).Id;
            var indexed = db.Set<RecordIndex>().Where(i => i.FieldId == total.Id).ToDictionary(i => i.RecordId, i => i.ScaledValue);
            return [.. db.Set<Domain.Entities.Dynamic.Record>().Where(r => r.ModuleId == moduleId).OrderBy(r => r.Id).ToList()
                .Select(r => (JsonDocument.Parse(r.ValuesJson).RootElement.GetProperty(total.Key).GetDecimal(), indexed.GetValueOrDefault(r.Id)))];
        }
        // 第 i 筆取 i % 4 位；索引照欄位的 6 位小數存成整數
        List<(decimal, long?)> Expected(int rows) => [.. Enumerable.Range(0, rows).Select(i => Math.Round(5m / 3 * multiplier, i % 4, MidpointRounding.AwayFromZero))
            .Select(v => (v, (long?)(v * 1_000_000)))];
        async Task<bool> Recalculate()
        {
            var res = await _admin.PutAsJsonAsync($"{Base}/fields/{total.Id}", new
            {
                type = "formula", label = new Dictionary<string, string> { ["zh-TW"] = "合計" }, blockId = total.BlockId,
                config = new { formula = $"{{{amount.Id}}} / 3 * {++multiplier}", resultType = "currency", scale = 6, isFilterable = true }
            });
            res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
            return true;
        }
        async Task<(int[] Counts, List<int> List, List<int> Related, List<int> Lines, string[] Csv)> Run(long withLines)
        {
            var list = await Measure(() => Items($"{Base}/modules/{order.Key}/records/paged?pagesSize=50"));
            var related = await Measure(() => Items($"{Base}/records/{ownerId}/related/{ofOwner.Id}/paged?size=50"));
            var detail = await Measure(async () => (await GetAsync($"{Base}/records/{withLines}")).GetProperty("details").GetProperty(line.Key).EnumerateArray()
                .Select(x => ScalesOf(x)[price.Key]).ToList());
            var csv = await Measure(async () =>
            {
                var res = await _admin.GetAsync($"{Base}/modules/{order.Key}/export?format=csv");
                res.StatusCode.Should().Be(HttpStatusCode.OK);
                return Encoding.UTF8.GetString(await res.Content.ReadAsByteArrayAsync());
            });
            var recalculated = await Measure(Recalculate, recordsOnly: true);
            return ([list.Count, related.Count, detail.Count, csv.Count, recalculated.Count], list.Value, related.Value, detail.Value,
                [.. new[] { "5", "5.0", "5.00", "5.000" }.Where(x => csv.Value.Split("\r\n").Any(r => r.Split(',').Contains(x)))]);
        }

        var two = await Order(0, 2);
        await Order(1, 1);
        var few = await Run(two);
        Totals().Should().Equal(Expected(2));
        var six = await Order(2, 6);
        for (var i = 3; i < 6; i++) await Order(i % 4, 1);
        var many = await Run(six);
        Totals().Should().Equal(Expected(6), "0、1、2、3 位各自取位");

        few.List.Should().Equal(0, 1);
        many.List.Should().Equal(0, 1, 2, 3, 0, 1);
        many.Related.Should().Equal(many.List);
        few.Lines.Should().Equal(0, 1);
        many.Lines.Should().Equal(0, 1, 2, 3, 0, 1);
        many.Csv.Should().Equal("5", "5.0", "5.00", "5.000");
        many.Counts.Should().Equal(few.Counts, "依序是清單、關聯清單、明細、匯出、公式重算（只算讀記錄的查詢）");
    }

    [Fact]
    public async Task Board_Cards_CarryAmountDecimals_OnlyForCardFields_WithoutAQueryPerCard()
    {
        var module = await CreateModule(_admin);
        var status = await AddField(_admin, module, "enum", new { isFilterable = true });
        (await _admin.PostAsJsonAsync($"{Base}/fields/{status.Id}/options", new { label = new Dictionary<string, string> { ["zh-TW"] = "新" }, color = "blue" }))
            .EnsureSuccessStatusCode();
        var places = await AddField(_admin, module, "integer", new { });
        var amount = await AddField(_admin, module, "currency", new { scale = 6 });
        var offCard = await AddField(_admin, module, "currency", new { scale = 6 });
        await Activate(_admin, module);
        SetScaleFrom(amount.Id, places.Id);
        SetScaleFrom(offCard.Id, places.Id);
        _app.GrantBusinessGroups(module);
        var title = await TitleKey(_admin, module);
        Task<long> Card() => NewRecord(module, new() { [title] = "卡", [places.Key] = 2, [amount.Key] = 5, [offCard.Key] = 6 });
        // 用存好的檢視：卡片欄位對某人隱藏時照常回看板（臨時設定帶隱藏欄位會直接被擋）
        var saved = await _admin.PostAsJsonAsync($"{Base}/modules/{module}/views", new
        {
            name = new Dictionary<string, string> { ["zh-TW"] = "看板" }, shared = true, columns = Array.Empty<long>(),
            sort = Array.Empty<object>(), isDefault = false, display = "board",
            config = new { version = 1, groupBy = status.Id, cardFields = new[] { amount.Id } },
        });
        saved.StatusCode.Should().Be(HttpStatusCode.Created, await saved.Content.ReadAsStringAsync());
        var view = (await JsonOf(saved)).GetProperty("id").GetInt64();
        async Task<(int Queries, List<Dictionary<string, int>> Cards)> Run(HttpClient client)
        {
            _log.Reset();
            var res = await client.PostAsJsonAsync($"{Base}/modules/{module}/board", new { viewId = view });
            res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
            var queries = _log.Count;
            return (queries, (await JsonOf(res)).GetProperty("columns").EnumerateArray()
                .SelectMany(c => c.GetProperty("cards").EnumerateArray()).Select(c => ScalesOf(c.GetProperty("record"))).ToList());
        }

        await Card();
        await Card();
        var few = await Run(_admin);
        few.Cards.Should().HaveCount(2).And.OnlyContain(s => s.Count == 1 && s[amount.Key] == 2);
        for (var i = 0; i < 4; i++) await Card();
        var many = await Run(_admin);
        many.Cards.Should().HaveCount(6).And.OnlyContain(s => s.Count == 1 && s[amount.Key] == 2);
        many.Queries.Should().Be(few.Queries);

        Hide(amount.Id);
        (await Run(_app.AsUser("sales01"))).Cards.Should().HaveCount(6).And.OnlyContain(s => s.Count == 0);
    }

    /// <summary>位數來源事後宣告時，既有資料可能比位數多：列印照手冊保留多的位數，金額欄位也一樣。</summary>
    [Fact]
    public async Task Print_KeepsDigitsBeyondTheRecordsDecimals()
    {
        var module = await CreateModule(_admin);
        var places = await AddField(_admin, module, "integer", new { });
        var amount = await AddField(_admin, module, "currency", new { scale = 6 });
        var total = await AddField(_admin, module, "formula", new { formula = $"{{{amount.Id}}} * 1", resultType = "currency", scale = 6 });
        await Activate(_admin, module);
        _app.GrantBusinessGroups(module);
        var id = await NewRecord(module, new() { [await TitleKey(_admin, module)] = "多位", [places.Key] = 2, [amount.Key] = 1234.5678m });
        SetScaleFrom(amount.Id, places.Id);
        SetScaleFrom(total.Id, places.Id);
        var template = await _admin.PostAsJsonAsync($"{Base}/modules/{module}/print-templates", new
        {
            key = "amounts", name = new Dictionary<string, string> { ["zh-TW"] = "範本" }, active = true,
            body = $"<p>[{{{{{amount.Key}}}}}]</p><p>[{{{{{total.Key}}}}}]</p>",
        });
        template.StatusCode.Should().Be(HttpStatusCode.Created, await template.Content.ReadAsStringAsync());

        var res = await _admin.GetAsync($"{Base}/records/{id}/print/amounts");

        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        (await res.Content.ReadAsStringAsync()).Should().Contain("<p>[1,234.5678]</p><p>[1,234.5678]</p>");
    }
}
