using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s2g4 審查 R1：可用量 API（單點與報表）套用帳的資料範圍、欄位遮罩與維度參照記錄的讀取權，fail closed。
/// </summary>
public sealed partial class AllocationCoreTests
{
    private const string Viewer = "sales01";

    private async Task<long> GroupWithViewerAsync()
    {
        var res = await _admin.PostAsJsonAsync($"{Base}/admin/groups", new { name = "可用量檢視", locale = "zh-TW" });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        var id = (await JsonOf(res)).GetProperty("id").GetInt64();
        (await _admin.PutAsJsonAsync($"{Base}/admin/groups/{id}/members", new { userIds = new[] { Viewer } })).EnsureSuccessStatusCode();
        return id;
    }

    private async Task GrantAsync(string module, long group, string scope = "all", params string[] hiddenLabels)
    {
        var res = await PutGrantAsync(module, group, scope, hiddenLabels);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    private async Task<HttpResponseMessage> PutGrantAsync(string module, long group, string scope, params string[] hiddenLabels)
    {
        var keys = await FieldsByLabel(_admin, module);
        var schema = await JsonOf(await _admin.GetAsync($"{Base}/modules/{module}"));
        var ids = schema.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .ToDictionary(f => f.GetProperty("key").GetString()!, f => f.GetProperty("id").GetInt64());
        return await _admin.PutAsJsonAsync($"{Base}/modules/{module}/permissions", new
        {
            groups = new[] { new { groupId = group, privileges = new { read = true, add = false, edit = false, delete = false, printExport = false, pricing = false, approve = false }, scope } },
            users = Array.Empty<object>(),
            fields = hiddenLabels.Select(l => (object)new { fieldId = ids[keys[l]], groupId = group, access = "hidden" }).ToArray(),
            options = Array.Empty<object>()
        });
    }

    private Task<HttpResponseMessage> ViewerAvailableAsync(long thing) => _app.AsUser(Viewer).GetAsync($"{Base}/allocations/{Hold}/available?dims={thing}");
    private Task<HttpResponseMessage> ViewerReportAsync() => _app.AsUser(Viewer).GetAsync($"{Base}/allocations/{Hold}/availability");

    [Fact]
    public async Task R1_FullScopeAndVisibleFields_Ok_DimTitleNeedsReadOnTarget()
    {
        var thing = await SetupAsync();
        var group = await GroupWithViewerAsync();
        await GrantAsync(Stock, group);
        await GrantAsync(Hold, group);

        var single = await ViewerAvailableAsync(thing);
        single.StatusCode.Should().Be(HttpStatusCode.Forbidden, "看不到物件主檔，不能查它的可用量");

        var report = await ViewerReportAsync();
        report.StatusCode.Should().Be(HttpStatusCode.OK, await Body(report));
        var row = (await JsonOf(report)).GetProperty("rows").EnumerateArray().Single();
        row.GetProperty("available").GetDecimal().Should().Be(10m);
        var dim = row.GetProperty("dims")[0];
        dim.GetProperty("id").GetInt64().Should().Be(thing);
        (dim.TryGetProperty("title", out var title) ? title.ValueKind : JsonValueKind.Null).Should().Be(JsonValueKind.Null, "沒有物件主檔的讀取權，不給標題");
        (await Body(report)).Should().NotContain("測試物件");

        await GrantAsync(Thing, group);
        (await ViewerAvailableAsync(thing)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await JsonOf(await ViewerReportAsync())).GetProperty("rows")[0].GetProperty("dims")[0].GetProperty("title").GetString().Should().Be("測試物件");
    }

    [Theory]
    [InlineData("stock-own")]
    [InlineData("hold-own")]
    [InlineData("stock-qty-hidden")]
    [InlineData("hold-dim-hidden")]
    public async Task R1_RestrictedScopeOrHiddenField_Forbidden_NoNumbers(string restriction)
    {
        var thing = await SetupAsync();
        var group = await GroupWithViewerAsync();
        await GrantAsync(Thing, group);
        await GrantAsync(Stock, group, restriction == "stock-own" ? "own" : "all", restriction == "stock-qty-hidden" ? ["數量"] : []);
        await GrantAsync(Hold, group, restriction == "hold-own" ? "own" : "all", restriction == "hold-dim-hidden" ? ["物件"] : []);

        foreach (var res in new[] { await ViewerAvailableAsync(thing), await ViewerReportAsync() })
        {
            var body = await Body(res);
            res.StatusCode.Should().Be(HttpStatusCode.Forbidden, body);
            body.Should().Contain("AvailabilityRestricted").And.NotContain("\"available\"");
        }
    }
}
