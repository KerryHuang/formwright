using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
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

    // ---- #539 修正第二輪（必修 2）：讀取範圍與觸發動作範圍一次套用 ----

    private string CandidatesUrl => $"{Apps}/{P.X}/integrations/{P.ToZ}/catch-up-candidates?event={P.Post}";

    /// <summary>管理員建的報工，之後才符合 when（直接改庫）：沒有事實，是候選。</summary>
    private async Task<long> CandidateAsync()
    {
        await SetupAsync();
        var job = await CreateAsync(P.Job, new() { ["qty"] = 1, ["入帳倉"] = await CreateAsync(P.Store, new() { ["name"] = "W1" }) });
        var rep = await CreateAsync(P.Rep, new() { ["no"] = "T-1", ["job"] = job, ["good"] = 0 });
        var good = await KeyAsync(P.Rep, "good");
        SetValues(rep, null, (good, 7));
        return rep;
    }

    private void SetValues(long id, string? owner, params (string Key, JsonNode? Value)[] values) => Db(db =>
    {
        var row = db.Set<Record>().Single(r => r.Id == id);
        var node = JsonNode.Parse(row.ValuesJson)!.AsObject();
        foreach (var (k, v) in values) node[k] = v;
        row.ValuesJson = node.ToJsonString();
        if (owner is not null) row.OwnerUserId = owner;
        return 0;
    });

    private static async Task<JsonElement> ItemsAsync(HttpResponseMessage res)
    {
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("items");
    }

    /// <summary>
    /// 逐動作範圍不同（讀取全部、新增只限本人）：候選查詢讀到別人的報工之後，另一筆交易把它改成操作者的、同時改成不符合條件。
    /// 資格要和範圍取自同一次查詢；不能先用讀取範圍讀到的舊值判斷、再另外判斷新增範圍（那時已是操作者的）而列出它。
    /// </summary>
    [Fact]
    public async Task Candidates_apply_read_and_trigger_scopes_in_one_query()
    {
        var rep = await CandidateAsync();
        var good = await KeyAsync(P.Rep, "good");
        Db(db =>
        {
            var module = db.Set<Module>().Single(m => m.Key == P.Rep).Id;
            foreach (var g in db.Set<PermissionGroup>().Where(g => g.Key != "mis").Select(g => g.Id).ToList())
            {
                db.Set<ModuleActionScope>().Add(new ModuleActionScope { ModuleId = module, GroupId = g, Action = PermissionAction.Read, Scope = DataScope.All });
                db.Set<ModuleActionScope>().Add(new ModuleActionScope { ModuleId = module, GroupId = g, Action = PermissionAction.Add, Scope = DataScope.Own });
            }
            return 0;
        });

        Hook.HookMethods = [nameof(IRecordRepository.ListInScopeAsync)];
        Hook.AfterScopeCheck = (rep, () => SetValues(rep, "sales01", (good, 0)));
        var items = await ItemsAsync(await App.AsUser("sales01").GetAsync(CandidatesUrl));
        Hook.AfterScopeCheck.Should().BeNull("掛鉤要在候選查詢讀到報工時觸發");
        items.GetArrayLength().Should().Be(0, "查詢當下不在新增範圍內；移入時已不符合條件");
    }

    /// <summary>批次掃到之後被並行刪除：候選查詢排除已刪除的記錄（非管理員）。</summary>
    [Fact]
    public async Task Candidates_exclude_records_deleted_after_the_batch_scan()
    {
        var rep = await CandidateAsync();
        Hook.HookMethods = [nameof(IRecordRepository.ListBatchByModuleAsync)];
        Hook.AfterScopeCheck = (rep, () => Db(db => db.Set<Record>().Where(r => r.Id == rep).ExecuteUpdate(u => u.SetProperty(r => r.DeleteFlag, true))));
        var items = await ItemsAsync(await App.AsUser("sales01").GetAsync(CandidatesUrl));
        Hook.AfterScopeCheck.Should().BeNull("掛鉤要在批次讀到報工時觸發");
        items.GetArrayLength().Should().Be(0);
    }

    /// <summary>契約：標題欄位對讀者隱藏時，候選不帶 title 鍵（HTTP 序列化省略 null）；看得到時照常帶。</summary>
    [Fact]
    public async Task Candidate_omits_title_when_the_title_field_is_hidden()
    {
        var rep = await CandidateAsync();
        var reader = App.AsUser("sales01");
        (await ItemsAsync(await reader.GetAsync(CandidatesUrl))).EnumerateArray().Single().GetProperty("title").GetString().Should().Be("T-1");

        var no = long.Parse((await KeyAsync(P.Rep, "no"))[2..], System.Globalization.CultureInfo.InvariantCulture);
        Db(db =>
        {
            foreach (var g in db.Set<PermissionGroup>().Where(g => g.Key != "mis").Select(g => g.Id).ToList())
                db.Set<FieldPermission>().Add(new FieldPermission { GroupId = g, FieldId = no, Access = FieldAccess.Hidden });
            return 0;
        });
        var item = (await ItemsAsync(await reader.GetAsync(CandidatesUrl))).EnumerateArray().Single();
        item.GetProperty("id").GetInt64().Should().Be(rep);
        item.TryGetProperty("title", out _).Should().BeFalse("看不到標題欄位時不帶 title");
    }
}
