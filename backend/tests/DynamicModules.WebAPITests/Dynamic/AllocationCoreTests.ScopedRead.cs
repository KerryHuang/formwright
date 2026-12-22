using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.TestSupport;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Repositories.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// #539：可用量的維度標題只採帶範圍那次查詢的值。物件是管理員的（檢視者只看自己的），可用量第一次讀到它之後、判範圍之前，
/// 被改成檢視者的並改名；回應不能帶出它還在範圍外時的舊名稱。
/// </summary>
public sealed partial class AllocationCoreTests
{
    [Theory]
    [InlineData("available")]
    [InlineData("availability")]
    public async Task Availability_dim_title_is_read_with_the_scope_check_in_one_query(string endpoint)
    {
        await SetupAsync();
        var group = await GroupWithViewerAsync();
        await GrantAsync(Stock, group);
        await GrantAsync(Hold, group);
        await GrantAsync(Hold2, group);
        await GrantAsync(Thing, group, "own");
        var secret = await CreateAsync(Thing, ("名稱", "機密物件"));
        await CreateAsync(Stock, ("物件", secret), ("數量", 3), ("說明", "期初"));
        var name = (await FieldsByLabel(_admin, Thing))["名稱"];

        _app.HookMethods = [nameof(IRecordRepository.GetAsync)];
        _app.AfterScopeCheck = (secret, () =>
        {
            using var scope = _app.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            var node = JsonNode.Parse(db.Set<Record>().AsNoTracking().Single(r => r.Id == secret).ValuesJson)!.AsObject();
            node[name] = "公開物件";
            var json = node.ToJsonString();
            db.Set<Record>().Where(r => r.Id == secret).ExecuteUpdate(u => u
                .SetProperty(r => r.ValuesJson, json).SetProperty(r => r.OwnerUserId, Viewer).SetProperty(r => r.Title, "公開物件"));
        });
        var res = endpoint == "available" ? await ViewerAvailableAsync(secret) : await ViewerReportAsync();
        var body = await res.Content.ReadAsStringAsync();
        _app.AfterScopeCheck.Should().BeNull("掛鉤要在讀物件時觸發");
        res.StatusCode.Should().Be(HttpStatusCode.OK, body);
        body.Should().NotContain("機密物件").And.Contain("公開物件");
    }

    /// <summary>
    /// #539 修正第一輪（必修 5）：看不到的維度記錄不解析它的值。物件是管理員的（檢視者只看自己的），單位欄位空白或有值，
    /// 回應都一樣（確認不了單位 → 不合計），不能從合計反推隱藏的單位欄位有沒有填。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Availability_totals_do_not_reveal_whether_an_invisible_dim_has_a_unit(bool unitFilled)
    {
        var thing = await SetupAsync(UnitPackage());   // 管理員建的物件，期初 10
        if (unitFilled)
        {
            var bottle = await CreateAsync("tal-unit", ("名稱", "瓶"));
            var keys = await FieldsByLabel(_admin, Thing);
            var current = await JsonOf(await _admin.GetAsync($"{Base}/records/{thing}"));
            (await _admin.PutAsJsonAsync($"{Base}/records/{thing}", new
            {
                values = new Dictionary<string, object?> { [keys["單位"]] = bottle }, rowVersion = current.GetProperty("rowVersion").GetString()
            })).StatusCode.Should().Be(HttpStatusCode.OK);
        }
        var group = await GroupWithViewerAsync();
        await GrantAsync(Thing, group, "own");
        await GrantAsync("tal-unit", group);
        foreach (var m in new[] { Stock, Hold, Hold2 }) await GrantAsync(m, group);

        var res = await ViewerReportAsync();
        var body = await Body(res);
        res.StatusCode.Should().Be(HttpStatusCode.OK, body);
        var totals = (await JsonOf(res)).GetProperty("totals");
        totals.GetProperty("mixedUnits").GetBoolean().Should().BeTrue("確認不了單位就不合計，不論單位欄位有沒有填");
        (totals.TryGetProperty("onHand", out var onHand) ? onHand.ValueKind : JsonValueKind.Null).Should().Be(JsonValueKind.Null);
        body.Should().NotContain("瓶");
    }

    /// <summary>#539 修正第一輪（必修 5）：維度記錄看得到但標題欄位隱藏時，可用量（單點與報表）不帶標題（同記錄回應的 TitleVisibleTo）。</summary>
    [Fact]
    public async Task Availability_dim_title_is_masked_when_the_title_field_is_hidden()
    {
        var thing = await SetupAsync();
        var group = await GroupWithViewerAsync();
        foreach (var m in new[] { Thing, Stock, Hold, Hold2 }) await GrantAsync(m, group);
        var name = (await FieldsByLabel(_admin, Thing))["名稱"];
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            db.Set<FieldPermission>().Add(new FieldPermission { GroupId = group, FieldId = long.Parse(name[2..]), Access = FieldAccess.Hidden });
            db.SaveForTests();
        }

        var single = await ViewerAvailableAsync(thing);
        var singleBody = await Body(single);
        single.StatusCode.Should().Be(HttpStatusCode.OK, singleBody);
        var report = await ViewerReportAsync();
        var reportBody = await Body(report);
        report.StatusCode.Should().Be(HttpStatusCode.OK, reportBody);
        singleBody.Should().NotContain("測試物件");
        reportBody.Should().NotContain("測試物件");
    }
}
