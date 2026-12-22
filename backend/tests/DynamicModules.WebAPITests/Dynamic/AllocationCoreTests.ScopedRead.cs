using System.Net;
using System.Text.Json.Nodes;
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
}
