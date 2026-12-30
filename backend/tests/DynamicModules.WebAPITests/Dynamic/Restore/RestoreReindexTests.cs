using System.Net;
using System.Net.Http.Json;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;

namespace DynamicModules.WebAPITests.Dynamic.Restore;

/// <summary>
/// 刪除期間重建資料範圍欄位的索引（階段 5 設計 §8.6a）：只有「自己的」刪除範圍的人仍看得到、能還原自己刪的記錄。
/// 索引少了就查不到，到期會被永久清除。
/// </summary>
[Trait("Category", "Postgres")]
public class RestoreReindexTests(TestApp app) : IClassFixture<TestApp>
{
    private const string Me = "sales03";
    private readonly RestoreRig _rig = new(app);

    private Task SubjectAsync(string module, long? person) => _rig.PutOkAsync($"{Base}/modules/{module}/subject", new { personFieldId = person });

    /// <summary>範圍依據是使用者欄位的模組；兩筆都由管理員建立，一筆是我的、一筆是別人的，都已刪除。</summary>
    private async Task<(RestoreRig.Mod Mod, long Person, long Mine, long Other)> DeletedAsync()
    {
        var m = await _rig.ModuleAsync();
        var person = await AddField(_rig.Admin, m.Key, "user", new { isFilterable = true });
        await _rig.OpenAsync(m);
        await SubjectAsync(m.Key, person.Id);
        await _rig.PermissionsAsync(m.Key, [("sales", RestoreRig.Priv(delete: true), "own")]);
        var mine = await _rig.AddAsync(m, "我的", (person.Key, Me));
        var other = await _rig.AddAsync(m, "別人的", (person.Key, "sales02"));
        await _rig.DeleteAsync(mine, app.AsUser(Me));
        await _rig.DeleteAsync(other);
        await OnlyMineAsync(m, mine);
        return (m, person.Id, mine, other);
    }

    private async Task OnlyMineAsync(RestoreRig.Mod m, long mine)
    {
        var items = (await _rig.BinAsync(m.Key, app.AsUser(Me))).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("recordId").GetInt64());
        items.Should().Equal([mine], "只看得到自己的那筆");
    }

    private async Task RestorableAsync(RestoreRig.Mod m, long mine, long other, Func<Task>? beforeRestore = null)
    {
        await OnlyMineAsync(m, mine);
        if (beforeRestore is not null) await beforeRestore();
        await _rig.RejectedAsync(other, HttpStatusCode.NotFound, client: app.AsUser(Me));
        await _rig.RestoreOkAsync(mine, app.AsUser(Me));
        (await app.AsUser(Me).GetAsync($"{Base}/records/{mine}")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task 重存資料範圍依據後仍看得到也能還原()
    {
        var (m, person, mine, other) = await DeletedAsync();
        await SubjectAsync(m.Key, null);
        await SubjectAsync(m.Key, person);

        await RestorableAsync(m, mine, other);
    }

    /// <summary>已刪除的記錄補回索引後，一般清單與篩選仍不算它們。</summary>
    [Fact]
    public async Task 補回的索引不影響清單與篩選()
    {
        var (m, person, mine, other) = await DeletedAsync();
        await SubjectAsync(m.Key, null);
        await SubjectAsync(m.Key, person);

        var fresh = await _rig.AddAsync(m, "新的", ($"f_{person}", Me));

        (await _rig.CountAsync(m)).Should().Be(1);
        var filter = Uri.EscapeDataString($$"""{"all":[{"field":{{person}},"op":"eq","value":"{{Me}}"}]}""");
        var res = await _rig.Admin.GetAsync($"{Base}/modules/{m.Key}/records/paged?currentPage=1&pagesSize=10&filter={filter}");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        (await JsonOf(res)).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetInt64()).Should().Equal(fresh);
        await RestorableAsync(m, mine, other);
    }

    /// <summary>
    /// 範圍依據經參照指到別的模組的使用者欄位：參照欄位停用後重新啟用會重建索引。補回的索引不算進不重複檢查，還原時才算。
    /// </summary>
    [Fact]
    public async Task 停用再啟用參照欄位後仍看得到也能還原()
    {
        var (customer, quote) = (await _rig.ModuleAsync(), await _rig.ModuleAsync());
        var owner = await AddField(_rig.Admin, customer.Key, "user");
        var by = await _rig.RefAsync(quote, customer);
        await _rig.OpenAsync(customer, quote);
        await SubjectAsync(customer.Key, owner.Id);
        await SubjectAsync(quote.Key, by.Id);
        await _rig.PermissionsAsync(quote.Key, [("sales", RestoreRig.Priv(delete: true), "own")]);
        var (myCustomer, otherCustomer) = (await _rig.AddAsync(customer, "我的客戶", (owner.Key, Me)), await _rig.AddAsync(customer, "別人的客戶", (owner.Key, "sales02")));
        var (mine, other) = (await _rig.AddAsync(quote, "我的", (by.Key, myCustomer)), await _rig.AddAsync(quote, "別人的", (by.Key, otherCustomer)));
        await _rig.DeleteAsync(mine, app.AsUser(Me));
        await _rig.DeleteAsync(other);
        await OnlyMineAsync(quote, mine);

        await SubjectAsync(quote.Key, null);
        await _rig.PutOkAsync($"{Base}/fields/{by.Id}/status", new { status = "inactive" });
        await _rig.PutOkAsync($"{Base}/fields/{by.Id}/status", new { status = "active" });
        await SubjectAsync(quote.Key, by.Id);
        await _rig.UniqueAsync(quote, by.Id, "同一客戶只能一筆");
        var fresh = await _rig.AddAsync(quote, "新的", (by.Key, myCustomer));   // 已刪除的那筆有索引，但不能算進去
        (await _rig.RestoreAsync(mine, app.AsUser(Me))).IsSuccessStatusCode.Should().BeFalse("還原後同一客戶就有兩筆");
        await RestorableAsync(quote, mine, other, () => _rig.DeleteAsync(fresh));
    }

    /// <summary>升級後啟動時的一次性索引回填；編輯表頭時移除的明細列（沒有批次）不補。</summary>
    [Fact]
    public async Task 啟動時回填索引後仍看得到也能還原()
    {
        var (m, person, mine, other) = await DeletedAsync();
        var removed = await _rig.AddAsync(m, "沒有批次的", ($"f_{person}", Me));
        _rig.Change(db => db.Set<Record>().Single(r => r.Id == removed).DeleteFlag = true);
        using (var scope = app.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<ISystemSettingRepository>().SetAsync(SystemSetting.IndexBackfillVersion, "1", CancellationToken.None);
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        }
        using (var scope = app.Services.CreateScope())
            (await scope.ServiceProvider.GetRequiredService<IndexBackfillJob>().RunAsync(CancellationToken.None)).Should().BeTrue();

        _rig.Query(db => db.Set<RecordIndex>().Count(i => i.RecordId == removed && i.FieldId == person)).Should().Be(0);
        await RestorableAsync(m, mine, other);
    }
}
