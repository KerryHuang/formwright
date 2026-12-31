using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ClosedXML.Excel;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using Module = DynamicModules.Domain.Entities.Dynamic.Module;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 報表條件用到指向明細的參照欄位（明細追溯）本身（vg1 U3 第二輪 C2、C3）：目錄、存檔、執行、鑽取、匯出用同一套判斷，
/// 授權取自根表頭；明細模組自己的授權列不算數。
/// </summary>
public partial class ScopedReadRaceTests
{
    /// <summary>isNotEmpty 是目錄現在提供的；eq、in 是改版前就存下來、設計器已不能新選的條件，照常執行。</summary>
    [Theory]
    [InlineData("isNotEmpty")]
    [InlineData("eq")]
    [InlineData("in")]
    public async Task VG46_Report_condition_on_a_line_trace_needs_only_the_root_header(string op)
    {
        var r = await SubLineRigAsync("all");
        await GrantAsync(r.Head, "all", printExport: true);
        await GrantAsync(r.Main, "all", printExport: true);
        RemovePrivileges(r.Line, r.Sub);   // 只有根表頭的授權，明細與子表沒有自己的授權列

        var field = await TraceInCatalogAsync(r);
        field.Should().NotBeNull("目錄列出這個欄位");

        var id = await SaveTraceReportAsync(r, op);
        var run = await Body(await _sales.PostAsJsonAsync($"{Base}/reports/{id}/run", new { range = (object?)null }), HttpStatusCode.OK);
        JsonDocument.Parse(run).RootElement.GetProperty("state").GetString().Should().Be("ok", run);
        run.Should().Contain("R-1").And.NotContain("誘餌");
        var drill = await Body(await _sales.PostAsJsonAsync($"{Base}/reports/{id}/drill", new { groupKeys = new[] { "R-1" } }), HttpStatusCode.OK);
        JsonDocument.Parse(drill).RootElement.GetProperty("state").GetString().Should().Be("ok", drill);
        drill.Should().Contain("R-1");
        var export = await _sales.GetAsync($"{Base}/reports/{id}/export");
        export.StatusCode.Should().Be(HttpStatusCode.OK, await export.Content.ReadAsStringAsync());
        using var book = new XLWorkbook(new MemoryStream(await export.Content.ReadAsByteArrayAsync()));
        var texts = book.Worksheets.SelectMany(w => w.CellsUsed()).Select(c => c.GetString()).ToList();
        texts.Should().Contain("R-1").And.NotContain("誘餌");
        field!.Value.GetProperty("refIsDetail").GetBoolean().Should().BeTrue("設計器據此只給不必挑值的運算子");
    }

    /// <summary>
    /// 反向：明細與子表自己的授權列都在，根表頭沒有讀取權（或匯出時沒有列印匯出權）就擋下。上一層明細的標題看不到時，
    /// 追溯的每一格都是無權限，條件只會得到假的空結果，也整張擋下。
    /// </summary>
    [Theory]
    [InlineData("noRead")]
    [InlineData("noExport")]
    [InlineData("noUpperTitle")]
    public async Task VG46_Report_condition_on_a_line_trace_is_blocked_without_the_root_header(string missing)
    {
        var r = await SubLineRigAsync("all");
        await GrantAsync(r.Head, "all", printExport: missing != "noExport");
        await GrantAsync(r.Main, "all", printExport: true);
        var id = await SaveTraceReportAsync(r, "isNotEmpty");
        if (missing == "noRead") RemovePrivileges(r.Head);
        if (missing == "noUpperTitle") Db(db =>
        {
            var title = db.Set<Module>().Single(m => m.Key == r.Line).TitleFieldId!.Value;
            foreach (var group in db.Set<PermissionGroup>().Where(g => g.Key != "mis").Select(g => g.Id).ToList())
                db.Set<FieldPermission>().Add(new FieldPermission { FieldId = title, GroupId = group, Access = FieldAccess.Hidden });
        });

        (await TraceInCatalogAsync(r) is not null).Should().Be(missing != "noRead");
        var run = await Body(await _sales.PostAsJsonAsync($"{Base}/reports/{id}/run", new { range = (object?)null }), HttpStatusCode.OK);
        var drill = await Body(await _sales.PostAsJsonAsync($"{Base}/reports/{id}/drill", new { groupKeys = new[] { "R-1" } }), HttpStatusCode.OK);
        foreach (var body in new[] { run, drill })
        {
            JsonDocument.Parse(body).RootElement.GetProperty("state").GetString().Should().Be(missing == "noExport" ? "ok" : "restricted", body);
            body.Contains("R-1").Should().Be(missing == "noExport", body);
        }
        var export = await _sales.GetAsync($"{Base}/reports/{id}/export");
        export.StatusCode.Should().Be(missing == "noUpperTitle" ? HttpStatusCode.BadRequest : HttpStatusCode.Forbidden, await export.Content.ReadAsStringAsync());
    }

    /// <summary>
    /// 根表頭的讀取與列印匯出範圍不同（共用主檔的逐動作範圍）：畫面與鑽取照讀取範圍，匯出要兩者都符合。直接參照明細的欄位放在條件裡，
    /// 彙總數字只算範圍內的；拿來分組，範圍外那一列照算、標題不出現。明細與子表自己的授權是全部，不能拿它代替根表頭；
    /// 關聯種類是明細追溯或一般參照都一樣（設計器建不出指向明細的一般參照，只有直接改資料庫才有）。
    /// </summary>
    [Theory]
    [MemberData(nameof(ActionScopeCases))]
    public async Task VG46_Direct_reference_to_a_line_follows_the_read_and_export_scopes(string read, string export, string use, ReferenceRelation? relation)
    {
        var r = await SubLineRigAsync("all");
        await GrantAsync(r.Main, "all", printExport: true);
        await GrantAsync(r.Head, "all", printExport: true);
        await AddOwnTraceAsync(r);
        SetActionScopes(r.Head, read, export);
        Db(db =>
        {
            var field = db.Set<Field>().Single(f => f.Id == r.Trace.Id);
            field.Config = field.Config with { Relation = relation, LinePick = relation is null ? null : field.Config.LinePick };
        });
        var id = await SaveTraceReportAsync(r, use == "group" ? null : "isNotEmpty", groupByTrace: true);

        // 依參照分組，標題就是組名：自己的那張（R-2 → 自己的細項）一律看得到，別人的那張（R-1 → 子表列）看範圍。
        // 沒放條件時三列都算（含沒填參照的誘餌），看不到的那一列歸在無權限那組，不出現標題
        static void ShouldShow(IReadOnlyCollection<string> texts, bool others, string where)
        {
            texts.Should().Contain(x => x.Contains("自己的細項"), where);
            texts.Any(x => x.Contains("子表列")).Should().Be(others, $"{where}：別人單據底下的標題");
        }
        decimal Total(bool others) => use == "group" ? 3 : others ? 2 : 1;
        var run = JsonDocument.Parse(await Body(await _sales.PostAsJsonAsync($"{Base}/reports/{id}/run", new { range = (object?)null }), HttpStatusCode.OK)).RootElement;
        run.GetProperty("state").GetString().Should().Be("ok", run.GetRawText());
        ShouldShow(StringsOf(run).ToList(), read == "all", "畫面");
        run.GetProperty("total").GetProperty("m1").GetDecimal().Should().Be(Total(read == "all"));
        var drill = await Body(await _sales.PostAsJsonAsync($"{Base}/reports/{id}/drill", new { groupKeys = new[] { r.SubId.ToString() } }), HttpStatusCode.OK);
        drill.Contains("子表列").Should().Be(read == "all", drill);
        drill.Contains("R-1").Should().Be(read == "all", drill);

        var res = await _sales.GetAsync($"{Base}/reports/{id}/export");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        using var book = new XLWorkbook(new MemoryStream(await res.Content.ReadAsByteArrayAsync()));
        var cells = book.Worksheets.SelectMany(w => w.CellsUsed()).ToList();
        ShouldShow(cells.Select(c => c.GetString()).ToList(), others: false, "匯出（兩種範圍都要符合）");
        // 每組筆數都是 1，總計是最大的數字
        cells.Where(c => c.DataType == XLDataType.Number).Max(c => c.GetDouble()).Should().Be((double)Total(others: false), "匯出的彙總只算兩種範圍都符合的");
    }

    public static TheoryData<string, string, string, ReferenceRelation?> ActionScopeCases()
    {
        var data = new TheoryData<string, string, string, ReferenceRelation?>();
        foreach (var (read, export) in new[] { ("all", "own"), ("own", "all") })
            foreach (var use in new[] { "filter", "group" })
                foreach (var relation in new ReferenceRelation?[] { ReferenceRelation.LineTrace, null }) data.Add(read, export, use, relation);
        return data;
    }

    private static IEnumerable<string> StringsOf(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => [e.GetString()!],
        JsonValueKind.Array => e.EnumerateArray().SelectMany(StringsOf),
        JsonValueKind.Object => e.EnumerateObject().SelectMany(p => StringsOf(p.Value)),
        _ => []
    };

    /// <summary>業務自己的來源單（三層），加上追溯到它的主模組記錄 R-2。</summary>
    private async Task AddOwnTraceAsync(SubRig r)
    {
        var created = JsonDocument.Parse(await Body(await _admin.PostAsJsonAsync($"{Base}/modules/{r.Head}/records", new
        {
            values = new Dictionary<string, object> { [await TitleKey(_admin, r.Head)] = "自己的單", [r.Subject.Key] = "admin" },
            details = new Dictionary<string, object[]>
            {
                [r.Line] = [new
                {
                    values = new Dictionary<string, object> { [await TitleKey(_admin, r.Line)] = "自己的中層" },
                    details = new Dictionary<string, object[]> { [r.Sub] = [new { values = new Dictionary<string, object> { [await TitleKey(_admin, r.Sub)] = "自己的細項" } }] }
                }]
            }
        }), HttpStatusCode.Created)).RootElement;
        SetOwner(created.GetProperty("id").GetInt64(), Sales);
        var sub = created.GetProperty("details").GetProperty(r.Line)[0].GetProperty("details").GetProperty(r.Sub)[0].GetProperty("id").GetInt64();
        SetRef(await CreateAsync(_sales, r.Main, new() { [r.MainTitle] = "R-2" }), r.Trace.Key, sub);
    }

    /// <summary>這個模組每個群組的逐動作範圍：讀取與列印匯出照指定，其餘動作全部。</summary>
    private void SetActionScopes(string module, string read, string export) => Db(db =>
    {
        var id = db.Set<Module>().Single(m => m.Key == module).Id;
        foreach (var group in db.Set<ModuleDataScope>().Where(s => s.ModuleId == id).Select(s => s.GroupId).ToList())
            foreach (var action in Enum.GetValues<PermissionAction>())
                db.Set<ModuleActionScope>().Add(new ModuleActionScope
                {
                    ModuleId = id, GroupId = group, Action = action,
                    Scope = (action switch { PermissionAction.Read => read, PermissionAction.PrintExport => export, _ => "all" }) == "all" ? DataScope.All : DataScope.Own
                });
    });

    private void RemovePrivileges(params string[] modules) => Db(db =>
    {
        var codes = db.Set<Module>().Where(m => modules.Contains(m.Key)).Select(m => m.ProgramCode).ToList();
        db.Set<GroupProgramPrivilege>().Where(p => codes.Contains(p.ProgramCode)).ExecuteDelete().Should().BePositive();
    });

    private async Task<JsonElement?> TraceInCatalogAsync(SubRig r)
    {
        var body = JsonDocument.Parse(await Body(await _sales.GetAsync($"{Base}/reports/catalog/{r.Main}"), HttpStatusCode.OK)).RootElement;
        return body.GetProperty("fields").EnumerateArray().Where(f => f.GetProperty("id").GetInt64() == r.Trace.Id).Select(f => (JsonElement?)f).SingleOrDefault();
    }

    /// <summary>條件是明細追溯欄位本身（不給運算子就沒有條件），依主模組標題分組計數；<paramref name="groupByTrace"/> 時依追溯欄位分組，鑽取列出兩個欄位。</summary>
    private async Task<long> SaveTraceReportAsync(SubRig r, string? op, bool groupByTrace = false)
    {
        var definition = new Dictionary<string, object?>
        {
            ["version"] = 1, ["mainModuleKey"] = r.Main, ["child"] = null, ["columns"] = groupByTrace
                ? new object[] { new { source = "main", fieldId = IdOf(r.MainTitle), viaFieldId = (long?)null }, new { source = "main", fieldId = r.Trace.Id, viaFieldId = (long?)null } }
                : [],
            ["groups"] = new object[] { new { field = new { source = "main", fieldId = groupByTrace ? r.Trace.Id : IdOf(r.MainTitle), viaFieldId = (long?)null }, bucket = (string?)null } },
            ["measures"] = new object[] { new { id = "m1", kind = "countMain", field = (object?)null, condition = (object?)null } },
            ["filters"] = op is null ? [] : new object[]
            {
                new
                {
                    field = new { source = "main", fieldId = r.Trace.Id, viaFieldId = (long?)null }, op,
                    value = op switch { "eq" => (object?)r.SubId, "in" => new[] { r.SubId }, _ => null }
                }
            },
            ["primaryDateField"] = null, ["dateRange"] = null, ["sort"] = Array.Empty<object>(), ["viz"] = "table",
        };
        return JsonDocument.Parse(await Body(await _sales.PostAsJsonAsync($"{Base}/reports", new { name = "追溯條件", definition }), HttpStatusCode.Created))
            .RootElement.GetProperty("id").GetInt64();
    }
}
