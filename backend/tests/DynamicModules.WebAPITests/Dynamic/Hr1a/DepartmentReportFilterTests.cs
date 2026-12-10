using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic.Hr1a;

/// <summary>
/// HRM 設計 §7.1：報表依部門參照欄位篩選可選「含下級」（運算子 inTree），沿用 DepartmentScope.Expand 把所選部門展開成部門 Id 清單再比對；
/// 經過停用的下層部門照走。「是其中之一」（in）只比對所選部門本身。inTree 只能用在指向部門的參照欄位。
/// 雙跑：篩選走報表的 SQL 路徑（RecordIndex.RefKey）。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class DepartmentReportFilterTests : IDisposable
{
    private const string Reports = Base + "/reports";
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public DepartmentReportFilterTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private static async Task Expect(HttpResponseMessage res, HttpStatusCode status) =>
        res.StatusCode.Should().Be(status, await res.Content.ReadAsStringAsync());

    private async Task<long> DeptAsync(string code, long? parentId = null, bool active = true)
    {
        var res = await _admin.PostAsJsonAsync($"{Base}/departments", new
        {
            code, name = new Dictionary<string, string> { ["zh-TW"] = code }, parentId, managerUserId = (string?)null, sortOrder = 0, active = true,
        });
        await Expect(res, HttpStatusCode.Created);
        var id = (await JsonOf(res)).GetProperty("id").GetInt64();
        if (!active)
            await Expect(await _admin.PutAsJsonAsync($"{Base}/departments/{id}", new
            {
                code, name = new Dictionary<string, string> { ["zh-TW"] = code }, parentId, managerUserId = (string?)null, sortOrder = 0, active = false,
            }), HttpStatusCode.OK);
        return id;
    }

    private static object Def(string module, long fieldId, string op, long[] departments) => new Dictionary<string, object?>
    {
        ["version"] = 1, ["mainModuleKey"] = module, ["child"] = null, ["columns"] = Array.Empty<object>(), ["groups"] = Array.Empty<object>(),
        ["measures"] = new[] { new { id = "n", kind = "countMain", field = (object?)null, condition = (object?)null } },
        ["filters"] = new[] { new { field = new { source = "main", fieldId, viaFieldId = (long?)null }, op, value = departments.Select(d => d.ToString()).ToArray() } },
        ["primaryDateField"] = null, ["dateRange"] = null, ["sort"] = Array.Empty<object>(), ["viz"] = "table",
    };

    private async Task<decimal> CountAsync(string module, long fieldId, string op, params long[] departments)
    {
        var created = await _admin.PostAsJsonAsync(Reports, new { name = "部門篩選", definition = Def(module, fieldId, op, departments) });
        await Expect(created, HttpStatusCode.Created);
        var id = (await JsonOf(created)).GetProperty("id").GetInt64();
        var run = await _admin.PostAsJsonAsync($"{Reports}/{id}/run", new { });
        await Expect(run, HttpStatusCode.OK);
        return (await JsonOf(run)).GetProperty("total").GetProperty("n").GetDecimal();
    }

    [Fact]
    public async Task InTree_IncludesDescendants_InMatchesOnlySelected()
    {
        var root = await DeptAsync("t-rpt-root");
        var child = await DeptAsync("t-rpt-child", root, active: false);
        var grandchild = await DeptAsync("t-rpt-grand", child);
        var other = await DeptAsync("t-rpt-other");

        var module = await CreateModule(_admin);
        var title = await TitleKey(_admin, module);
        var dept = await AddField(_admin, module, "reference", new { refTarget = new { kind = "entity", key = "department" } });
        await Activate(_admin, module);
        foreach (var (name, d) in new[] { ("根", root), ("孫", grandchild), ("其他", other) })
            await Expect(await _admin.PostAsJsonAsync($"{Base}/modules/{module}/records",
                new { values = new Dictionary<string, object> { [title] = name, [dept.Key] = d.ToString() } }), HttpStatusCode.Created);

        (await CountAsync(module, dept.Id, "inTree", root)).Should().Be(2, "根＋孫（經停用的子部門）");
        (await CountAsync(module, dept.Id, "in", root)).Should().Be(1);
        (await CountAsync(module, dept.Id, "inTree", other)).Should().Be(1);
        (await CountAsync(module, dept.Id, "inTree", child)).Should().Be(1, "只有孫");
    }

    [Fact]
    public async Task InTree_OnlyForDepartmentReference()
    {
        var module = await CreateModule(_admin);
        var shift = await AddField(_admin, module, "reference", new { refTarget = new { kind = "entity", key = "workSchedule" } });
        await Activate(_admin, module);
        var res = await _admin.PostAsJsonAsync(Reports, new { name = "班別篩選", definition = Def(module, shift.Id, "inTree", [1]) });
        await Expect(res, HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain("inTree");
    }
}
