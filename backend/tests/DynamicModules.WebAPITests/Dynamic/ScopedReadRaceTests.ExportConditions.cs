using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ClosedXML.Excel;
using DynamicModules.Application.Dynamic.ExportService;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// #635：匯出時拿參照欄位當條件，目標的範圍和匯出標題相同（讀取且列印匯出）；看不到的目標一律不符合，肯定與否定的運算子都一樣，
/// 所以猜哪個目標結果都相同，筆數不透露哪幾列參照了它。畫面清單照讀取範圍，不變。
/// </summary>
public partial class ScopedReadRaceTests
{
    private const string None = "誘餌", Theirs = "R-1", Mine = "R-2";

    public static TheoryData<string, string, string, bool> ExportConditionCases()
    {
        var data = new TheoryData<string, string, string, bool>();
        foreach (var (read, export) in new[] { ("all", "own"), ("own", "all"), ("all", "all"), ("all", "none") })
            foreach (var by in new[] { "record", "report" })
                foreach (var trace in new[] { false, true })
                    if (by == "record" || export != "none") data.Add(read, export, by, trace);   // 對來源單完全不能匯出時報表整張擋下，見 U4
        return data;
    }

    [Theory]
    [MemberData(nameof(ExportConditionCases))]
    public async Task V635_Reference_conditions_follow_the_export_scope(string read, string export, string by, bool trace)
    {
        var (r, plain, _, _, _, _) = await ExportRigAsync(read, export);
        var fieldId = trace ? r.Trace.Id : IdOf(plain);
        Db(db =>
        {
            var field = db.Set<Field>().Single(f => f.Id == fieldId);
            field.Config = field.Config with { IsFilterable = true };
        });
        var (theirs, mine) = trace ? (r.SubId, IdByTitle("自己的細項")) : (r.HeadId, IdByTitle("自己的單"));
        // 每一列參照的目標（沒填是 null）；shown 是匯出時看得到別人的目標
        var rows = new Dictionary<string, long?> { [Theirs] = theirs, [Mine] = mine, [None] = null };
        var shown = read == "all" && export != "own";

        (string Op, object? Value, Func<long?, bool> Matches)[] conditions =
        [
            ("eq", mine, x => x == mine), ("eq", theirs, x => x == theirs), ("in", new[] { mine, theirs }, x => x is not null),
            ("ne", mine, x => x != mine), ("ne", theirs, x => x != theirs), ("notIn", new[] { theirs }, x => x != theirs),
            ("notIn", new[] { mine, theirs }, x => x is null), ("isNotEmpty", null, x => x is not null), ("isEmpty", null, x => x is null)
        ];
        foreach (var (op, value, matches) in conditions)
        {
            string[] Expect(bool seesTheirs) => rows.Where(x => (seesTheirs || x.Key != Theirs) && matches(x.Value)).Select(x => x.Key).ToArray();
            var exported = by == "record" ? await ExportTitlesAsync(r, Leaf(op, value)) : await ReportTitlesAsync(r, fieldId, op, value);
            exported.Should().BeEquivalentTo(Expect(shown), $"匯出 {op} {JsonSerializer.Serialize(value)}");
            if (by == "record") (await ListTitlesAsync(r, Leaf(op, value))).Should().BeEquivalentTo(Expect(seesTheirs: true), $"畫面清單不變 {op}");
        }
        if (by == "report") return;
        // 巢狀群組裡的條件逐一套用：任一成立時，看不到的那一支不成立，另一支照常
        (await ExportTitlesAsync(r, new { any = new[] { Leaf("eq", theirs), Leaf("isEmpty", null) } }))
            .Should().BeEquivalentTo(shown ? [Theirs, None] : new[] { None });

        object Leaf(string op, object? value) => value is null ? new { field = fieldId, op } : new { field = fieldId, op, value };
    }

    /// <summary>
    /// 目標已刪除、或明細追溯的上層鏈失效：標題不帶出來，條件也一律不符合；讀取與匯出的範圍都不限也一樣（沒有範圍要套不代表目標還在）。
    /// 單據匯出與報表一致，畫面清單照索引值比對，不變。
    /// </summary>
    [Theory]
    [MemberData(nameof(BrokenTargetCases))]
    public async Task V635_Deleted_or_broken_targets_match_nothing(string broken, bool trace, string by)
    {
        var (r, plain, _, _, _, _) = await ExportRigAsync("all", "all");
        var fieldId = trace ? r.Trace.Id : IdOf(plain);
        Db(db =>
        {
            var field = db.Set<Field>().Single(f => f.Id == fieldId);
            field.Config = field.Config with { IsFilterable = true };
        });
        var (theirs, mine) = trace ? (r.SubId, IdByTitle("自己的細項")) : (r.HeadId, IdByTitle("自己的單"));
        if (broken == "targetDeleted") SoftDelete(theirs);
        else Break(r, broken);

        (string Op, object? Value, string[] Others, bool ListHasTheirs)[] conditions =
        [
            ("eq", theirs, [], true), ("in", new[] { mine, theirs }, [Mine], true), ("ne", mine, [None], true),
            ("notIn", new[] { mine }, [None], true), ("isNotEmpty", null, [Mine], true), ("isEmpty", null, [None], false)
        ];
        foreach (var (op, value, rest, listHasTheirs) in conditions)
        {
            object leaf = value is null ? new { field = fieldId, op } : new { field = fieldId, op, value };
            var because = $"{broken} {op} {JsonSerializer.Serialize(value)}";
            (by == "record" ? await ExportTitlesAsync(r, leaf) : await ReportTitlesAsync(r, fieldId, op, value)).Should().BeEquivalentTo(rest, because);
            if (by == "record") (await ListTitlesAsync(r, leaf)).Should().BeEquivalentTo(listHasTheirs ? [Theirs, .. rest] : rest, "畫面清單不變 " + because);
        }
    }

    public static TheoryData<string, bool, string> BrokenTargetCases()
    {
        var data = new TheoryData<string, bool, string>();
        foreach (var by in new[] { "record", "report" })
        {
            data.Add("targetDeleted", false, by);
            foreach (var broken in new[] { "targetDeleted", "rootDeleted", "midDeleted", "midWrongModule" }) data.Add(broken, true, by);
        }
        return data;
    }

    /// <summary>匯出上限用套過參照範圍的筆數判斷：看不到的那一筆不算，剛好等於上限可以匯出、多一筆就擋，錯誤也不透露被排除的筆數。</summary>
    [Theory]
    [InlineData("all", 2, HttpStatusCode.OK)]
    [InlineData("all", 1, HttpStatusCode.BadRequest)]
    [InlineData("own", 1, HttpStatusCode.OK)]
    public async Task V635_Export_limit_counts_only_matching_rows(string export, int max, HttpStatusCode expected)
    {
        var (r, plain, _, _, _, _) = await ExportRigAsync("all", export);
        Db(db =>
        {
            var id = IdOf(plain);
            var field = db.Set<Field>().Single(f => f.Id == id);
            field.Config = field.Config with { IsFilterable = true };
        });
        _app.Services.GetRequiredService<ExportOptions>().MaxRecords = max;
        var res = await _sales.GetAsync($"{Base}/modules/{r.Main}/export?format=xlsx&filter={FilterOf(new { field = IdOf(plain), op = "isNotEmpty" })}");
        var body = res.StatusCode == HttpStatusCode.OK ? "" : await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(expected, body);
        if (expected != HttpStatusCode.OK) body.Should().Contain($"匯出最多 {max} 筆");
    }

    private static string FilterOf(object node) => Uri.EscapeDataString(JsonSerializer.Serialize(node));

    private static string[] TitlesIn(IEnumerable<string> texts)
    {
        var all = texts.ToList();
        return new[] { Theirs, Mine, None }.Where(all.Contains).ToArray();
    }

    private async Task<string[]> ExportTitlesAsync(SubRig r, object filter)
    {
        var res = await _sales.GetAsync($"{Base}/modules/{r.Main}/export?format=xlsx&filter={FilterOf(filter)}");
        var bytes = await res.Content.ReadAsByteArrayAsync();
        var titles = TitlesIn(CellsOf(bytes, res.StatusCode));
        using var book = new XLWorkbook(new MemoryStream(bytes));
        (book.Worksheets.Single().RowsUsed().Count() - 1).Should().Be(titles.Length, "資料列數（扣掉表頭）");
        return titles;
    }

    private async Task<string[]> ListTitlesAsync(SubRig r, object filter)
    {
        var body = JsonDocument.Parse(await Body(await _sales.GetAsync($"{Base}/modules/{r.Main}/records/paged?filter={FilterOf(filter)}"), HttpStatusCode.OK)).RootElement;
        var titles = TitlesIn(StringsOf(body));
        body.GetProperty("totalCount").GetInt32().Should().Be(titles.Length);
        return titles;
    }

    private async Task<string[]> ReportTitlesAsync(SubRig r, long fieldId, string op, object? value)
    {
        static object Ref(long id) => new { source = "main", fieldId = id, viaFieldId = (long?)null };
        var definition = new Dictionary<string, object?>
        {
            ["version"] = 1, ["mainModuleKey"] = r.Main, ["child"] = null, ["columns"] = Array.Empty<object>(),
            ["groups"] = new object[] { new { field = Ref(IdOf(r.MainTitle)), bucket = (string?)null } },
            ["measures"] = new object[] { new { id = "m1", kind = "countMain", field = (object?)null, condition = (object?)null } },
            ["filters"] = new object[] { new { field = Ref(fieldId), op, value } },
            ["primaryDateField"] = null, ["dateRange"] = null, ["sort"] = Array.Empty<object>(), ["viz"] = "table",
        };
        var id = JsonDocument.Parse(await Body(await _sales.PostAsJsonAsync($"{Base}/reports", new { name = "參照條件", definition }), HttpStatusCode.Created))
            .RootElement.GetProperty("id").GetInt64();
        var res = await _sales.GetAsync($"{Base}/reports/{id}/export");
        var bytes = await res.Content.ReadAsByteArrayAsync();
        var titles = TitlesIn(CellsOf(bytes, res.StatusCode));
        using var book = new XLWorkbook(new MemoryStream(bytes));
        var counted = book.Worksheets.SelectMany(w => w.RowsUsed()).Where(row => titles.Contains(row.FirstCellUsed()!.GetString())).ToList();
        counted.Select(row => row.LastCellUsed()!.GetString()).Should().Equal(titles.Select(_ => "1"), "每組的筆數（countMain）");
        return titles;
    }

    private static List<string> CellsOf(byte[] bytes, HttpStatusCode status)
    {
        status.Should().Be(HttpStatusCode.OK, System.Text.Encoding.UTF8.GetString(bytes));
        using var book = new XLWorkbook(new MemoryStream(bytes));
        return book.Worksheets.SelectMany(w => w.CellsUsed()).Select(c => c.GetString()).ToList();
    }
}
