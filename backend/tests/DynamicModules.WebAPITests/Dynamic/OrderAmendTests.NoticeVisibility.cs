using System.Data.Common;
using System.Net;
using System.Text.Json;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.EventService.Amend;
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
        string reopen = $"#1 原工令 {wo} 已取消，需重新開立";
        var expected = new Dictionary<string, string>
        {
            ["full"] = reopen, ["source-title"] = reopen, ["target-qty"] = reopen, ["target-both"] = reopen,
            ["source-qty"] = reopen,   // 庫存單位數量不是判斷的依據
        };
        got.Keys.Should().BeEquivalentTo(Audiences.Keys);
        // 「要重新開立」是因為那一列變更後數量大於零，指得出哪一張就等於說出那一列有數量：看不到任何一個依據都只有同一句，不指名、不帶狀態
        foreach (var who in Audiences.Keys) got[who].Lines.Should().Equal([expected.GetValueOrDefault(who) ?? HiddenChange], who);
    }

    /// <summary>兩張已取消的工令只有一列數量回升：看不到依據的人，不論是哪一列回升都收到一模一樣的內容，也不知道有幾張；兩列都回升也一樣。</summary>
    [Theory]
    [InlineData(5, 0)]
    [InlineData(0, 5)]
    [InlineData(5, 5)]
    public async Task Notice_Reopen_HiddenHint_DoesNotTellWhichOrHowMany(int first, int second)   // #618
    {
        var (order, lines, wos) = await ConfirmedWithWorkordersAsync(10, 10);
        await AmendAsync(order, Qty(lines[0], 0), Qty(lines[1], 0));
        WatchAs(Audiences.Select(a => (a.Key, a.Value)));
        // 兩列都改交期，沒回升的那一列也算「有改」：幾種情況的差異只在數量
        await AmendAsync(order, (lines[0], new() { ["數量"] = first, ["交期"] = "2030-04-15" }), (lines[1], new() { ["數量"] = second, ["交期"] = "2030-04-15" }));

        var got = NoticesByUser();
        got["full"].Lines.Should().Equal(new[] { first, second }.Select((q, i) => (Qty: q, Line: $"#{i + 1} 原工令 {TitleOf(wos[i])} 已取消，需重新開立"))
            .Where(x => x.Qty > 0).Select(x => x.Line));
        foreach (var who in new[] { "source-none", "source-outside", "source-qty-input", "target-none", "target-outside", "target-title", "target-status", "nothing" })
        {
            got[who].Lines.Should().Equal([HiddenChange], who);
            foreach (var wo in wos) got[who].Title.Should().NotContain(TitleOf(wo), who);
        }
    }

    /// <summary>同一次變更可能由幾個事件各自通知：看得到的人每則都收到，隱藏的重新開立提示同一位收件人只有一則；下一次變更重新算。</summary>
    [Fact]
    public async Task Notice_Reopen_HiddenHint_OncePerAmendment()   // #618
    {
        var (order, lines, wos) = await ConfirmedWithWorkordersAsync(10);
        await AmendAsync(order, Qty(lines[0], 0));
        await AmendAsync(order, Qty(lines[0], 5));
        WatchAs(new[] { "full", "source-qty-input" }.Select(k => (k, Audiences[k])));
        var qty = long.Parse((await _sales.KeysAsync(R.OrderLine))["數量"][2..]);
        var before = LastNotice();

        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            var modules = scope.ServiceProvider.GetRequiredService<IModuleRepository>();
            async Task<Module> ModuleAsync(string key) => (await modules.GetByKeyAsync(key, includeChildren: true, default))!;
            var watch = db.Set<PermissionGroup>().Single(g => g.Key == "amend-watch").Id;
            var rows = db.Set<RecordAmendment>().Where(a => a.RecordId == order).OrderBy(a => a.Seq).ToList();
            rows.Should().HaveCount(2);
            var notifier = scope.ServiceProvider.GetRequiredService<AmendNotifier>();
            foreach (var row in new[] { rows[0], rows[0], rows[1] })
                await notifier.NotifyAsync(await ModuleAsync(R.Order), order, await ModuleAsync(R.OrderLine), await ModuleAsync(R.Workorder),
                    [new AmendNotice(wos[0], new AmendNoticeReopen(1, AmendInputs.OfLine(qty)), null, [])], [watch], row, default);
            db.SaveForTests();
        }

        var sent = _sales.Db(db => db.Set<Notification>().Where(n => n.Kind == NoticeKind && n.Id > before).ToList())
            .GroupBy(n => n.UserId).ToDictionary(g => g.Key, g => g.Count());
        sent.Should().BeEquivalentTo(new Dictionary<string, int> { ["full"] = 3, ["source-qty-input"] = 2 });
    }

    /// <summary>
    /// 一般變更占滿行數時，隱藏的重新開立提示仍寫得進通知：附在截斷之後，「共 N 筆」只算一般變更；同一次變更的下一個事件不再重複。
    /// 全部看得到的人照舊：重新開立是其中一筆，一起截斷、一起計數。
    /// </summary>
    [Theory]
    [InlineData(19)]
    [InlineData(20)]
    [InlineData(21)]
    public async Task Notice_Reopen_HiddenHint_SurvivesTheLineLimit(int changes)   // #618
    {
        var (order, lines, wos) = await ConfirmedWithWorkordersAsync(10);
        await AmendAsync(order, Qty(lines[0], 12));
        WatchAs(new[] { "full", "source-qty-input" }.Select(k => (k, Audiences[k])));
        var lineKeys = await _sales.KeysAsync(R.OrderLine);
        var (qty, due) = (long.Parse(lineKeys["數量"][2..]), long.Parse(lineKeys["交期"][2..]));
        var before = LastNotice();

        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            var modules = scope.ServiceProvider.GetRequiredService<IModuleRepository>();
            async Task<Module> ModuleAsync(string key) => (await modules.GetByKeyAsync(key, includeChildren: true, default))!;
            var watch = db.Set<PermissionGroup>().Single(g => g.Key == "amend-watch").Id;
            var row = db.Set<RecordAmendment>().Single(a => a.RecordId == order);
            var workorder = await ModuleAsync(R.Workorder);
            var dueField = workorder.Blocks.SelectMany(b => b.Fields).Single(f => f.LabelI18n.Resolve("zh-TW") == "交期");
            var change = new AmendNotice(wos[0], null, null, [new AmendNoticeChange(dueField, "A", "B", AmendInputs.OfLine(due))]);
            var reopen = new AmendNotice(wos[0], new AmendNoticeReopen(1, AmendInputs.OfLine(qty)), null, []);
            var notifier = scope.ServiceProvider.GetRequiredService<AmendNotifier>();
            foreach (var notices in new AmendNotice[][] { [.. Enumerable.Repeat(change, changes), reopen], [change, reopen] })
                await notifier.NotifyAsync(await ModuleAsync(R.Order), order, await ModuleAsync(R.OrderLine), workorder, notices, [watch], row, default);
            db.SaveForTests();
        }

        var sent = _sales.Db(db => db.Set<Notification>().Where(n => n.Kind == NoticeKind && n.Id > before).OrderBy(n => n.Id).ToList())
            .GroupBy(n => n.UserId).ToDictionary(g => g.Key, g => g.Select(LinesOf).ToList());
        var wo = TitleOf(wos[0]);
        string item = $"{wo}（）：交期 A → B", named = $"#1 原工令 {wo} 已取消，需重新開立";
        List<string> Listed(IEnumerable<string> all) => all.Count() > 20 ? [.. all.Take(20), $"…共 {all.Count()} 筆"] : [.. all];
        var general = Enumerable.Repeat(item, changes);
        sent["full"][0].Should().Equal(Listed(general.Append(named)));
        sent["full"][1].Should().Equal(item, named);
        sent["source-qty-input"][0].Should().Equal(Listed(general).Append(HiddenChange));
        sent["source-qty-input"][1].Should().Equal(item);
    }

    private static List<string> LinesOf(Notification n) =>
        JsonDocument.Parse(n.DataJson!).RootElement.GetProperty("lines").EnumerateArray().Select(x => x.GetString()!).ToList();

    /// <summary>實際走變更再確認：第一列要重新開立，其餘 20 列改交期，看不到數量的人兩種都收得到。</summary>
    [Fact]
    public async Task Notice_Reopen_HiddenHint_WithTwentyChangedWorkorders()   // #618
    {
        var (order, lines, wos) = await ConfirmedWithWorkordersAsync(Enumerable.Repeat(1m, 21).ToArray());
        await AmendAsync(order, Qty(lines[0], 0));
        foreach (var wo in wos.Skip(1)) await ReleaseAsync(wo);
        WatchAs(new[] { "full", "source-qty-input" }.Select(k => (k, Audiences[k])));
        await AmendAsync(order, [Qty(lines[0], 5), .. lines.Skip(1).Select(l => (l, new Dictionary<string, object?> { ["交期"] = "2030-04-15" }))]);

        var got = NoticesByUser();
        got["full"].Lines.Should().HaveCount(21).And.StartWith($"#1 原工令 {TitleOf(wos[0])} 已取消，需重新開立").And.EndWith("…共 21 筆");
        got["source-qty-input"].Lines.Should().HaveCount(21).And.EndWith(HiddenChange);
        got["source-qty-input"].Lines.Take(20).Should().OnlyContain(l => l.EndsWith("（已發放）：交期 2030-03-01 → 2030-04-15"));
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
