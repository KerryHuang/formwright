using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ClosedXML.Excel;
using DynamicModules.Domain.Entities.Dynamic;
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

    /// <summary>依主模組標題分組計數，條件是明細追溯欄位本身。</summary>
    private async Task<long> SaveTraceReportAsync(SubRig r, string op)
    {
        var definition = new Dictionary<string, object?>
        {
            ["version"] = 1, ["mainModuleKey"] = r.Main, ["child"] = null, ["columns"] = Array.Empty<object>(),
            ["groups"] = new object[] { new { field = new { source = "main", fieldId = IdOf(r.MainTitle), viaFieldId = (long?)null }, bucket = (string?)null } },
            ["measures"] = new object[] { new { id = "m1", kind = "countMain", field = (object?)null, condition = (object?)null } },
            ["filters"] = new object[]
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
