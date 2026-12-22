using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Repositories.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using P = DynamicModules.WebAPITests.Dynamic.AppTestPackagesPartnerEvent;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// #539 修正第一輪（必修 3）：補連動候選的資格、原因與標題只用帶範圍那次查詢讀到的記錄，批次掃描只提供 Id 與游標。
/// 以 <see cref="ScopeHookApp"/> 在批次讀到來源記錄之後，模擬另一筆交易改了它（改標題）；候選清單不能列出批次讀到的舊標題。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class CatchUpRaceTests() : PartnerEventTestKit(new ScopeHookApp())
{
    private ScopeHookApp Hook => (ScopeHookApp)App;

    [Fact]
    public async Task Candidates_use_the_records_read_with_the_scope_check()
    {
        await SetupAsync();
        var job = await CreateAsync(P.Job, new() { ["qty"] = 1, ["入帳倉"] = await CreateAsync(P.Store, new() { ["name"] = "W1" }) });
        var rep = await CreateAsync(P.Rep, new() { ["no"] = "T-舊", ["job"] = job, ["good"] = 0 });   // when 不成立：建立時不連動
        var good = await KeyAsync(P.Rep, "good");
        var no = await KeyAsync(P.Rep, "no");
        Db(db =>
        {
            var row = db.Set<Record>().Single(r => r.Id == rep);
            var values = JsonNode.Parse(row.ValuesJson)!.AsObject();
            values[good] = 7;   // 直接改庫：之後才符合 when，沒有事實，是候選
            row.ValuesJson = values.ToJsonString();
            return 0;
        });

        Hook.HookMethods = [nameof(IRecordRepository.ListBatchByModuleAsync)];
        Hook.AfterScopeCheck = (rep, () => Db(db =>
        {
            var values = JsonNode.Parse(db.Set<Record>().AsNoTracking().Single(r => r.Id == rep).ValuesJson)!.AsObject();
            values[no] = "T-新";
            var json = values.ToJsonString();
            return db.Set<Record>().Where(r => r.Id == rep).ExecuteUpdate(u => u.SetProperty(r => r.ValuesJson, json).SetProperty(r => r.Title, "T-新"));
        }));
        var res = await Admin.GetAsync($"{Apps}/{P.X}/integrations/{P.ToZ}/catch-up-candidates?event={P.Post}");
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.OK, body);
        Hook.AfterScopeCheck.Should().BeNull("掛鉤要在批次讀到來源記錄時觸發");
        JsonDocument.Parse(body).RootElement.GetProperty("items").EnumerateArray()
            .Select(x => (x.GetProperty("id").GetInt64(), x.GetProperty("title").GetString())).Should().Equal([(rep, "T-新")], "標題取自帶範圍那次查詢");
    }
}
