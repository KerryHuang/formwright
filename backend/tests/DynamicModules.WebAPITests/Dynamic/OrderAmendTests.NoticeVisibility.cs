using System.Data.Common;
using System.Net;
using System.Text.Json;
using DynamicModules.Application.Common.Security;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 變更通知照每位收件人自己的讀取權、資料範圍與欄位可見性組字（#618）：看不到的改成不含值的字句，照樣通知；看得到的人內容不變。
/// </summary>
public partial class OrderAmendTests
{
    public OrderAmendTests() { }

    /// <summary>要換主機設定的案例自己建一份。</summary>
    private OrderAmendTests(Action<TestApp> configure) : base(configure) { }

    private const string GenericTitle = "有單據變更已確認，以下工令需要人工確認：";
    private const string HiddenChange = "沒有權限查看的變更", HiddenRecord = "沒有權限查看的單據";

    /// <summary>一種收件人：對訂單與工令的讀取範圍（null＝沒有讀取權）與看不到的欄位（模組鍵／欄位標籤）。</summary>
    private sealed record Audience(DataScope? Order, DataScope? Workorder, params (string Module, string Field)[] Hidden);

    private static readonly Dictionary<string, Audience> Audiences = new()
    {
        ["full"] = new(DataScope.All, DataScope.All),
        ["source-none"] = new(null, DataScope.All),
        ["source-outside"] = new(DataScope.Own, DataScope.All),
        ["source-title"] = new(DataScope.All, DataScope.All, (R.Order, "訂單號")),
        ["source-qty"] = new(DataScope.All, DataScope.All, (R.OrderLine, "庫存單位數量")),
        ["source-qty-input"] = new(DataScope.All, DataScope.All, (R.OrderLine, "數量")),   // 庫存單位數量由它算出
        ["target-none"] = new(DataScope.All, null),
        ["target-outside"] = new(DataScope.All, DataScope.Own),
        ["target-title"] = new(DataScope.All, DataScope.All, (R.Workorder, "工令號")),
        ["target-qty"] = new(DataScope.All, DataScope.All, (R.Workorder, "工令數量")),
        ["target-both"] = new(DataScope.All, DataScope.All, (R.Workorder, "工令數量"), (R.Workorder, "交期")),
        ["target-status"] = new(DataScope.All, DataScope.All, (R.Workorder, "狀態")),
        ["nothing"] = new(null, null),
    };

    /// <summary>內建的生管沒有訂單的讀取權；要核對變更前後的值時先給（只給讀取、全部範圍）。</summary>
    private void PlannerReadsOrders() => _sales.Db(db =>
    {
        var order = db.Set<Module>().Single(m => m.Key == R.Order);
        var user = db.Set<AppUser>().Single(u => u.UserId == "planner01");
        var group = new PermissionGroup { Key = "planner-orders", NameI18n = new() };
        db.Set<PermissionGroup>().Add(group);
        db.SaveForTests();
        db.Set<UserGroupMapping>().Add(new UserGroupMapping { UserId = user.UserId, GroupId = group.Id });
        db.Set<GroupProgramPrivilege>().Add(new GroupProgramPrivilege { GroupId = group.Id, ProgramCode = order.ProgramCode, CanRead = true });
        db.Set<ModuleDataScope>().Add(new ModuleDataScope { ModuleId = order.Id, GroupId = group.Id, Scope = DataScope.All });
        return 0;
    });

    /// <summary>每種收件人一個帳號、一個權限群組；全部放進通知群組（這個群組本身沒有任何權限）。</summary>
    private void WatchAs(IEnumerable<(string User, Audience Sees)> people) => _sales.Db(db =>
    {
        var watch = db.Set<PermissionGroup>().SingleOrDefault(g => g.Key == "amend-watch");
        if (watch is null)
        {
            watch = new PermissionGroup { Key = "amend-watch", NameI18n = new() };
            db.Set<PermissionGroup>().Add(watch);
            db.SaveForTests();
            var ev = db.Set<ModuleEvent>().Single(e => e.Key == Event);
            ev.Definition = ev.Definition with { Amend = ev.Definition.Amend! with { NotifyGroupIds = [watch.Id] } };
        }
        var modules = db.Set<Module>().Where(m => m.Key == R.Order || m.Key == R.OrderLine || m.Key == R.Workorder).ToDictionary(m => m.Key);
        foreach (var (user, sees) in people)
        {
            var group = new PermissionGroup { Key = "g-" + user, NameI18n = new() };
            db.Set<AppUser>().Add(new AppUser { UserId = user, DisplayName = user, IsActive = true });
            db.Set<PermissionGroup>().Add(group);
            db.SaveForTests();
            db.Set<UserGroupMapping>().AddRange(new UserGroupMapping { UserId = user, GroupId = watch.Id }, new UserGroupMapping { UserId = user, GroupId = group.Id });
            foreach (var (key, scope) in new[] { (R.Order, sees.Order), (R.Workorder, sees.Workorder) })
            {
                if (scope is not { } s) continue;
                db.Set<GroupProgramPrivilege>().Add(new GroupProgramPrivilege { GroupId = group.Id, ProgramCode = modules[key].ProgramCode, CanRead = true });
                db.Set<ModuleDataScope>().Add(new ModuleDataScope { ModuleId = modules[key].Id, GroupId = group.Id, Scope = s });
            }
            foreach (var (key, label) in sees.Hidden)
            {
                var moduleId = modules[key].Id;
                var field = db.Set<Field>().Where(f => f.ModuleId == moduleId).AsEnumerable().Single(f => f.LabelI18n.Resolve("zh-TW") == label);
                db.Set<FieldPermission>().Add(new FieldPermission { GroupId = group.Id, FieldId = field.Id, Access = FieldAccess.Hidden });
            }
        }
        return 0;
    });

    private Dictionary<string, (string Title, string Link, List<string> Lines)> NoticesByUser(long afterId = 0) => _sales.Db(db =>
        db.Set<Notification>().Where(n => n.Kind == NoticeKind && n.Id > afterId).ToList().ToDictionary(n => n.UserId, n => (n.TitleSnapshot, n.Link,
            JsonDocument.Parse(n.DataJson!).RootElement.GetProperty("lines").EnumerateArray().Select(x => x.GetString()!).ToList())));

    private long LastNotice() => _sales.Db(db => db.Set<Notification>().Max(n => (long?)n.Id) ?? 0);

    [Fact]
    public async Task Notice_EachRecipient_OnlyWhatTheyCanRead()   // #618：無讀取權、範圍外、欄位隱藏
    {
        var (order, lines, wos) = await ConfirmedWithWorkordersAsync(10);
        await ReleaseAsync(wos[0]);
        WatchAs(Audiences.Select(a => (a.Key, a.Value)));
        await AmendAsync(order, (lines[0], new() { ["數量"] = 12, ["交期"] = "2030-04-15" }));

        var so = TitleOf(order);
        var wo = TitleOf(wos[0]);
        var title = $"{so} 第 1 次變更已確認，以下工令需要人工確認：";
        var link = $"/dynamic/{R.Order}/{order}#amendments";
        const string qty = "工令數量 10 → 12", due = "交期 2030-03-01 → 2030-04-15";
        var expected = new Dictionary<string, (string Title, string Link, string Line)>
        {
            ["full"] = (title, link, $"{wo}（已發放）：{qty}、{due}"),
            ["source-none"] = (GenericTitle, "", $"{wo}（已發放）：{HiddenChange}"),
            ["source-outside"] = (GenericTitle, "", $"{wo}（已發放）：{HiddenChange}"),
            ["source-title"] = (GenericTitle, link, $"{wo}（已發放）：{qty}、{due}"),
            ["source-qty"] = (title, link, $"{wo}（已發放）：{due}、{HiddenChange}"),
            ["source-qty-input"] = (title, link, $"{wo}（已發放）：{due}、{HiddenChange}"),
            ["target-none"] = ($"{so} 第 1 次變更已確認，以下單據需要人工確認：", link, HiddenRecord),
            ["target-outside"] = (title, link, HiddenRecord),
            ["target-title"] = (title, link, HiddenRecord),
            ["target-qty"] = (title, link, $"{wo}（已發放）：{due}、{HiddenChange}"),
            ["target-both"] = (title, link, $"{wo}（已發放）：{HiddenChange}"),
            ["target-status"] = (title, link, $"{wo}（…）：{qty}、{due}"),
            ["nothing"] = ("有單據變更已確認，以下單據需要人工確認：", "", HiddenRecord),
        };
        var got = NoticesByUser();
        got.Keys.Should().BeEquivalentTo(Audiences.Keys, "組不出完整內容也要通知");
        foreach (var (who, want) in expected)
        {
            got[who].Title.Should().Be(want.Title, who);
            got[who].Link.Should().Be(want.Link, who);
            got[who].Lines.Should().Equal([want.Line], who);
        }
        // 不變式：看不到的東西不論寫在哪裡都不出現
        foreach (var (who, sees) in Audiences)
        {
            var all = string.Join("\n", [got[who].Title, got[who].Link, .. got[who].Lines]);
            var hidden = sees.Hidden.Select(h => h.Field).ToHashSet();
            if (sees.Order != DataScope.All) all.Should().NotContain(so, who).And.NotContain(R.Order, who).And.NotContain("→", who);
            if (hidden.Contains("訂單號")) all.Should().NotContain(so, who);
            if (sees.Workorder != DataScope.All || hidden.Contains("工令號")) all.Should().NotContain(wo, who).And.NotContain("→", who).And.NotContain("已發放", who);
            if (hidden.Overlaps(["庫存單位數量", "數量", "工令數量"])) all.Should().NotContain("工令數量", who).And.NotContain("10 →", who);
            if (hidden.Contains("狀態")) all.Should().NotContain("已發放", who);
        }
    }

    [Fact]
    public async Task Notice_Reopen_HidesLineAndReasonFromThoseWhoCannotReadTheOrder()   // #618
    {
        var (order, lines, wos) = await ConfirmedWithWorkordersAsync(10);
        await AmendAsync(order, Qty(lines[0], 0));
        WatchAs(Audiences.Select(a => (a.Key, a.Value)));
        await AmendAsync(order, Qty(lines[0], 5));

        var wo = TitleOf(wos[0]);
        var got = NoticesByUser();
        string reopen = $"#1 原工令 {wo} 已取消，需重新開立", hidden = $"{wo}（已取消）：{HiddenChange}";
        var expected = new Dictionary<string, string>
        {
            ["full"] = reopen, ["source-title"] = reopen, ["target-qty"] = reopen, ["target-both"] = reopen,
            ["source-qty"] = reopen,   // 庫存單位數量不是判斷的依據
            ["source-none"] = hidden, ["source-outside"] = hidden,
            // 「要重新開立」是因為那一列變更後數量大於零：看不到數量就不能說
            ["source-qty-input"] = hidden,
            ["target-status"] = $"{wo}（…）：{HiddenChange}",
            ["target-none"] = HiddenRecord, ["target-outside"] = HiddenRecord, ["target-title"] = HiddenRecord, ["nothing"] = HiddenRecord,
        };
        got.Keys.Should().BeEquivalentTo(Audiences.Keys);
        foreach (var (who, line) in expected) got[who].Lines.Should().Equal([line], who);
    }

    /// <summary>下游模組的 program 停用：和沒有讀取權一樣，不放行。來源的 program 停用時連變更都送不出去，沒有這種通知。</summary>
    [Fact]
    public async Task Notice_TargetProgramInactive_TreatedAsUnreadable()
    {
        var (order, lines, wos) = await ConfirmedWithWorkordersAsync(10);
        await ReleaseAsync(wos[0]);
        WatchAs([("full", Audiences["full"])]);
        _sales.Db(db =>
        {
            var code = db.Set<Module>().Single(m => m.Key == R.Workorder).ProgramCode;
            db.Set<DynamicProgram>().Single(p => p.ProgramCode == code).Active = false;
            return 0;
        });
        await AmendAsync(order, Qty(lines[0], 12));
        NoticesByUser()["full"].Lines.Should().Equal(HiddenRecord);
    }

    /// <summary>收件匣 API 看到的和寫下的一樣；停用的帳號、送出前退出通知群組的人不會收到。</summary>
    [Fact]
    public async Task Notice_Inbox_ActiveMembersOnly()
    {
        var (order, lines, wos) = await ConfirmedWithWorkordersAsync(10);
        await ReleaseAsync(wos[0]);
        WatchAs(new[] { "full", "source-qty", "gone", "left" }.Select(u => (u, Audiences.GetValueOrDefault(u) ?? Audiences["full"])));
        _sales.Db(db =>
        {
            db.Set<AppUser>().Single(u => u.UserId == "gone").IsActive = false;
            var watch = db.Set<PermissionGroup>().Single(g => g.Key == "amend-watch").Id;
            db.Set<UserGroupMapping>().Remove(db.Set<UserGroupMapping>().Single(m => m.UserId == "left" && m.GroupId == watch));
            return 0;
        });
        await AmendAsync(order, Qty(lines[0], 12));

        NoticesByUser().Keys.Should().BeEquivalentTo(["full", "source-qty"]);
        var wo = TitleOf(wos[0]);
        (await InboxAsync("full")).Should().Equal($"{wo}（已發放）：工令數量 10 → 12");
        (await InboxAsync("source-qty")).Should().Equal($"{wo}（已發放）：{HiddenChange}");
        (await InboxAsync("left")).Should().BeNull();

        async Task<List<string>?> InboxAsync(string user)
        {
            var items = (await JsonOf(await _app.AsUser(user).GetAsync($"{Base}/notifications?take=20"))).GetProperty("items").EnumerateArray()
                .Where(n => n.GetProperty("kind").GetString() == NoticeKind).ToList();
            return items.Count == 0 ? null : items.Single().GetProperty("lines").EnumerateArray().Select(x => x.GetString()!).ToList();
        }
    }

    /// <summary>多筆都看不到時只說一次，也不說有幾筆。</summary>
    [Fact]
    public async Task Notice_ManyHiddenTargets_OneLineWithoutCount()
    {
        var (order, lines, wos) = await ConfirmedWithWorkordersAsync(Enumerable.Repeat(1m, 21).ToArray());
        foreach (var wo in wos) await ReleaseAsync(wo);
        WatchAs(new[] { "full", "target-none" }.Select(k => (k, Audiences[k])));
        await AmendAsync(order, lines.Select(l => Qty(l, 2)).ToArray());
        NoticesByUser()["full"].Lines.Should().HaveCount(21).And.EndWith("…共 21 筆");
        NoticesByUser()["target-none"].Lines.Should().Equal(HiddenRecord);
    }

    /// <summary>觸發的人走 AI 通道時「不提供給 AI」只遮他自己的請求，收件人是在畫面上看通知的人。</summary>
    [Fact]
    public async Task Notice_TriggeredFromAiChannel_RecipientsNotMasked()
    {
        var channel = new SwitchChannel();
        using var t = new OrderAmendTests(app => app.ExtraServices = s =>
        {
            // 只讓權限輸入走 AI 通道：寫入請求本身要經 MCP 工具上膛，不是這裡要驗的
            var current = s.Last(d => d.ServiceType == typeof(IPermissionRepository)).ImplementationFactory!;
            s.Replace(ServiceDescriptor.Scoped<IPermissionRepository>(sp => new ChannelPermissionRepository((IPermissionRepository)current(sp), channel)));
        });
        await t.TriggeredFromAiChannelAsync(channel);
    }

    private async Task TriggeredFromAiChannelAsync(SwitchChannel channel)
    {
        var (order, lines, wos) = await ConfirmedWithWorkordersAsync(10);
        await ReleaseAsync(wos[0]);
        WatchAs([("full", Audiences["full"])]);
        _sales.Db(db =>
        {
            var wo = db.Set<Module>().Single(m => m.Key == R.Workorder).Id;
            db.Set<Field>().Where(f => f.ModuleId == wo).AsEnumerable().Single(f => f.LabelI18n.Resolve("zh-TW") == "工令數量").ExcludeFromAi = true;
            return 0;
        });
        (await EnterChangingAsync(order)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await EditLinesAsync(order, Qty(lines[0], 12))).StatusCode.Should().Be(HttpStatusCode.OK);
        channel.Channel = RequestChannel.Mcp;
        var reconfirm = await ReconfirmAsync(order);
        channel.Channel = RequestChannel.Ui;
        reconfirm.StatusCode.Should().Be(HttpStatusCode.OK, await reconfirm.Content.ReadAsStringAsync());
        NoticesByUser()["full"].Lines.Should().Equal($"{TitleOf(wos[0])}（已發放）：工令數量 10 → 12");
    }

    private sealed class SwitchChannel : IRequestChannel
    {
        public RequestChannel Channel { get; set; } = RequestChannel.Ui;
        public long? TokenId => null;
        public IReadOnlyList<string> Scopes => [];
    }

    /// <summary>收件人變多，再確認的讀取次數不變：權限輸入整批載入，資料範圍相同的人共用一次查詢。</summary>
    [Fact]
    public async Task Notice_MoreRecipients_SameNumberOfReads()
    {
        var count = new SelectCounter();
        using var t = new OrderAmendTests(app => app.Interceptors.Add(count));
        await t.MoreRecipientsAsync(count);
    }

    /// <summary>每個人的資料範圍都不同（各看自己建的）：同一批記錄要照各人的範圍各查一次，所以會隨人數成長；這裡鎖住每多一人最多多幾次。</summary>
    [Fact]
    public async Task Notice_RecipientsWithDifferentScopes_ReadsPerPerson()
    {
        var count = new SelectCounter();
        using var t = new OrderAmendTests(app => app.Interceptors.Add(count));
        await t.DifferentScopesAsync(count);
    }

    private async Task DifferentScopesAsync(SelectCounter count)
    {
        var (order, lines, wos) = await ConfirmedWithWorkordersAsync(10);
        await ReleaseAsync(wos[0]);
        var own = new Audience(DataScope.Own, DataScope.Own);
        WatchAs([("own-0", own)]);
        await AmendAsync(order, Qty(lines[0], 12));
        var few = await ReconfirmReadsAsync(count, order, lines[0], 13);
        WatchAs(Enumerable.Range(1, 10).Select(i => ($"own-{i}", own)));
        var many = await ReconfirmReadsAsync(count, order, lines[0], 14);
        ((many - few) / 10m).Should().Be(2, $"來源與下游各一次（1 人 {few} 次、11 人 {many} 次）");
    }

    private async Task<int> ReconfirmReadsAsync(SelectCounter count, long order, long line, decimal qty)
    {
        (await EnterChangingAsync(order)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await EditLinesAsync(order, Qty(line, qty))).StatusCode.Should().Be(HttpStatusCode.OK);
        count.Take();
        (await ReconfirmAsync(order)).StatusCode.Should().Be(HttpStatusCode.OK);
        return count.Take();
    }

    private async Task MoreRecipientsAsync(SelectCounter count)
    {
        var (order, lines, wos) = await ConfirmedWithWorkordersAsync(10);
        await ReleaseAsync(wos[0]);
        string[] kinds = ["full", "source-none", "target-qty"];
        WatchAs(kinds.Select(k => ($"{k}-0", Audiences[k])));
        await AmendAsync(order, Qty(lines[0], 12));   // 暖身：第一次變更與之後的讀取次數不同

        var few = await ReconfirmReadsAsync(count, order, lines[0], 13);
        WatchAs(Enumerable.Range(1, 10).SelectMany(i => kinds.Select(k => ($"{k}-{i}", Audiences[k]))));
        var before = LastNotice();
        var many = await ReconfirmReadsAsync(count, order, lines[0], 14);
        NoticesByUser(before).Should().HaveCount(33);
        many.Should().BeLessThanOrEqualTo(few + 3, $"3 位收件人讀 {few} 次");
    }

    internal sealed class SelectCounter : DbCommandInterceptor
    {
        private int _reads;

        public int Take() => Interlocked.Exchange(ref _reads, 0);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            if (!TestApp.IsWriteCommand(command.CommandText)) Interlocked.Increment(ref _reads);
            return base.ReaderExecutingAsync(command, eventData, result, ct);
        }
    }
}
