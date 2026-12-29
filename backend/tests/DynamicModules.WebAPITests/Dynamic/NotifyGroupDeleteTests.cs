using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Amendments;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using A = DynamicModules.WebAPITests.Dynamic.AppTestPackagesAmend;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// #544（使用者裁決 2026-12-24）：刪除群組時一併從事件的「不能自動調整時通知的群組」移除。被刪的是某通知唯一的對象時，
/// 刪除前的影響清單列出那個通知；清單清空後留空清單（不是 null），事件照常再存檔。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class NotifyGroupDeleteTests : AmendTestKit
{
    private const long Stale = 999999;

    private long PlannerGroup() => EventOf(A.Event).Definition.Amend!.NotifyGroupIds!.Single();

    private void SetNotifyGroups(params long[] ids) => Db(db =>
    {
        var e = db.Set<ModuleEvent>().Single(x => x.Key == A.Event);
        e.Definition = e.Definition with { Amend = e.Definition.Amend! with { NotifyGroupIds = [.. ids] } };
        return 0;
    });

    private async Task<long> NewGroupAsync(string name)
    {
        var res = await Admin.PostAsJsonAsync($"{Base}/admin/groups", new { name, locale = "zh-TW" });
        res.IsSuccessStatusCode.Should().BeTrue(await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    private async Task<List<string>> SilencedAsync(long group)
    {
        var res = await Admin.GetAsync($"{Base}/admin/groups/{group}/impact");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("silencedNotifications").EnumerateArray().Select(x => x.GetString()!).ToList();
    }

    private async Task DeleteGroupAsync(long group)
    {
        var res = await Admin.DeleteAsync($"{Base}/admin/groups/{group}");
        res.IsSuccessStatusCode.Should().BeTrue(await res.Content.ReadAsStringAsync());
    }

    private async Task ResaveEventAsync()
    {
        var node = JsonNode.Parse(await Admin.GetStringAsync($"{Base}/events/{A.Event}"))!;
        var ev = (node is JsonArray arr ? arr[0] : node)!.DeepClone().AsObject();
        ev.Remove("warnings");
        ev.Remove("integrationApp");
        var res = await Admin.PutAsJsonAsync($"{Base}/events/{A.Event}", ev);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyNotifyGroup_ListedInImpact_RemovedOnDelete_EventResaves_544(bool active)
    {
        await SetupAmendAsync();
        var planner = PlannerGroup();
        // 清單裡另一個早就失效的舊 Id 不算「還有對象」
        SetNotifyGroups(planner, Stale);
        if (!active) Db(db => { db.Set<ModuleEvent>().Single(x => x.Key == A.Event).Active = false; return 0; });

        var silenced = await SilencedAsync(planner);
        silenced.Should().ContainSingle().Which.Should().Contain(EventOf(A.Event).NameI18n.Resolve("zh-TW"));

        await DeleteGroupAsync(planner);

        EventOf(A.Event).Definition.Amend!.NotifyGroupIds.Should().NotBeNull().And.BeEmpty();
        await ResaveEventAsync();
        EventOf(A.Event).Definition.Amend!.NotifyGroupIds.Should().NotBeNull().And.BeEmpty();
    }

    [Fact]
    public async Task OtherNotifyGroupRemains_NotListed_OnlyDeletedAndStaleRemoved_544()
    {
        await SetupAmendAsync();
        var planner = PlannerGroup();
        var other = await NewGroupAsync("第二通知群組");
        SetNotifyGroups(planner, Stale, other);

        (await SilencedAsync(planner)).Should().BeEmpty();
        await DeleteGroupAsync(planner);

        EventOf(A.Event).Definition.Amend!.NotifyGroupIds.Should().Equal(other);
        await ResaveEventAsync();
    }

    [Fact]
    public async Task UnrelatedGroupDelete_LeavesNotifyList_544()
    {
        await SetupAmendAsync();
        var planner = PlannerGroup();
        var unrelated = await NewGroupAsync("無關群組");

        (await SilencedAsync(unrelated)).Should().BeEmpty();
        await DeleteGroupAsync(unrelated);

        EventOf(A.Event).Definition.Amend!.NotifyGroupIds.Should().Equal(planner);
    }

    /// <summary>清單清空後，不能自動調整的情況照舊提示「通知對象群組沒有成員」，不會連提示都消失。</summary>
    [Fact]
    public async Task AfterOnlyGroupDeleted_UnadjustableTarget_MarkedNotifyGroupsEmpty_544()
    {
        await SetupAmendAsync();
        var doc = await ConfirmedDocAsync("SO-N1", ("a", 10));
        var job = Rows(A.Job).Single().Id;
        (await SetStatusAsync(A.Job, job, "已發放")).StatusCode.Should().Be(HttpStatusCode.OK);
        await DeleteGroupAsync(PlannerGroup());

        (await EnterAsync(doc.Id)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await EditAsync(doc.Id, null, new LineEdit(doc.Lines[0], new() { ["qty"] = 12 }))).StatusCode.Should().Be(HttpStatusCode.OK);
        var done = await TransitAsync(doc.Id, "已確認");
        done.StatusCode.Should().Be(HttpStatusCode.OK, await done.Content.ReadAsStringAsync());

        AmendmentDiffData.Parse(Amendments(doc.Id).Single().DiffJson!).NotifyGroupsEmpty.Should().BeTrue();
    }

    /// <summary>刪掉通知群組之後，匯出與原封不動升版都照常，升版預覽不把事件報成客戶修改。</summary>
    [Fact]
    public async Task AfterDelete_ExportAndUpgradePreview_NoEventDiff_544()
    {
        await SetupAmendAsync();
        await DeleteGroupAsync(PlannerGroup());

        var export = await Admin.GetAsync($"{Apps}/{A.Id}/export");
        export.StatusCode.Should().Be(HttpStatusCode.OK, await export.Content.ReadAsStringAsync());
        (await ImportAsync(A.Package(version: "1.1.0"))).IsSuccessStatusCode.Should().BeTrue();
        var res = await Admin.PostAsJsonAsync($"{Apps}/{A.Id}/upgrade/preview", new { });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        (await JsonOf(res)).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString())
            .Should().NotContain(id => id!.StartsWith("event:"));
    }
}

/// <summary>#544 的整合事件：刪掉通知群組後，整合不能被判成「定義被改過」，關閉再重開夥伴應用程式仍是已安裝。</summary>
[Trait("Category", "Postgres")]
public sealed class NotifyGroupDeleteIntegrationTests : OrderWorkorderKit
{
    private ModuleEvent TheEvent() => _sales.Db(db => db.Set<ModuleEvent>().AsNoTracking().Single(e => e.Key == Event));

    private List<(string Code, bool Installed, string? Reason)> Integrations() => _sales.Db(db =>
        db.Set<AppIntegration>().AsNoTracking().OrderBy(x => x.AppId).ThenBy(x => x.Code).ToList()
            .Select(x => (x.Code, x.Installed, (string?)x.Reason)).ToList());

    [Fact]
    public async Task DeleteNotifyGroup_ThenReopenPartner_IntegrationStaysInstalled_544()
    {
        await OpenAsync();
        var group = TheEvent().Definition.Amend!.NotifyGroupIds!.Single();
        var before = Integrations();
        // planner 同時是工令等狀態轉移唯一能推進的群組（#534 會擋刪除）：先替那些轉移補第二個群組
        var created = await _admin.PostAsJsonAsync($"{Base}/admin/groups", new { name = "第二推進群組", locale = "zh-TW" });
        var other = (await JsonOf(created)).GetProperty("id").GetInt64();
        _sales.Db(db =>
        {
            foreach (var wf in db.Set<Workflow>().ToList())
                wf.Transitions = wf.Transitions.Select(t => t.GroupIds.Contains(group) ? t with { GroupIds = [.. t.GroupIds, other] } : t).ToList();
            return db.SaveChanges();
        });

        var deleted = await _admin.DeleteAsync($"{Base}/admin/groups/{group}");
        deleted.IsSuccessStatusCode.Should().BeTrue(await deleted.Content.ReadAsStringAsync());
        await _sales.CloseAsync("sales");
        (await _admin.PostAsync($"{Base}/apps/sales/reopen", null)).EnsureSuccessStatusCode();

        Integrations().Should().Equal(before);
        var after = TheEvent();
        after.Active.Should().BeTrue();
        after.Definition.Amend!.NotifyGroupIds.Should().NotBeNull().And.BeEmpty();
    }
}
