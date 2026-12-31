using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Application.Dynamic.OpsService.Scheduling;
using DynamicModules.Application.Dynamic.PlanService;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.TestSupport;
using DynamicModules.WebAPITests.Ops;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

public abstract partial class PlanReorderTests
{
    protected const string PlanKey = "purchase.pur-reorder", JobKey = "plan.schedule";
    private ManualClock? _clock;

    // ---- 排程設定與觸發 ----

    private protected async Task<JsonElement> SettingAsync(string key = PlanKey) =>
        (await R.OkAsync(await Admin.GetAsync($"{Base}/plans/settings"), HttpStatusCode.OK)).GetProperty("plans").EnumerateArray().Single(p => p.GetProperty("key").GetString() == key);

    private protected async Task<HttpResponseMessage> PutScheduleAsync(bool active, string? runAs, string? time = null, string key = PlanKey, HttpClient? c = null) =>
        await (c ?? Admin).PutAsJsonAsync($"{Base}/plans/settings/{key}",
            new { active, time, runAsUserId = runAs, rowVersion = (await SettingAsync(key)).TryGetProperty("rowVersion", out var v) ? v.GetString() : null });

    private protected async Task ScheduleAsync(string runAs, string? time = null, bool active = true, string key = PlanKey) =>
        await OkAsync(await PutScheduleAsync(active, runAs, time, key));

    /// <summary>每一輪檢查：排程器時鐘往前一個週期、跑到期的工作。<paramref name="onScope"/> 在工作開第 n 個 DI scope（一個交易一個）之前呼叫。</summary>
    private protected async Task TickAsync(Action<int>? onScope = null, bool crashAfter = false)
    {
        _clock ??= new ManualClock(DateTimeOffset.UtcNow);
        var s = App.Services;
        IScheduledJob job = new PlanScheduleJob(new HookedScopes(s.GetRequiredService<IServiceScopeFactory>(), onScope), s.GetRequiredService<IDatabaseErrors>(), s.GetRequiredService<ILogger<PlanScheduleJob>>());
        if (crashAfter) job = new CrashAfter(job);
        var runner = SchedulerTestKit.Runner(App, _clock, [job]);
        await runner.EnsureJobsAsync(CancellationToken.None);
        _clock.Advance(TimeSpan.FromMinutes(61));
        await runner.TickAsync(CancellationToken.None);
    }

    private sealed class HookedScopes(IServiceScopeFactory inner, Action<int>? before) : IServiceScopeFactory
    {
        private int _count;

        public IServiceScope CreateScope()
        {
            before?.Invoke(++_count);
            return inner.CreateScope();
        }
    }

    /// <summary>工作的寫入都提交了，結束之前行程中斷。</summary>
    private sealed class CrashAfter(IScheduledJob inner) : IScheduledJob
    {
        public string Key => inner.Key;
        public Domain.Policies.PolicyDefinition Interval => inner.Interval;

        public async Task<JobOutcome> RunAsync(JobRunContext context, CancellationToken ct)
        {
            await inner.RunAsync(context, ct);
            throw new InvalidOperationException("行程中斷（測試）");
        }
    }

    private protected void At(int day, string time) => App.Clock.Fixed = new DateOnly(2027, 1, day).ToDateTime(TimeOnly.Parse(time));

    private protected List<Notification> Notices(string kind) => Db(db => db.Set<Notification>().AsNoTracking().Where(n => n.Kind == kind).OrderBy(n => n.Id).ToList());

    private protected async Task<List<Result>> RunsAsync()
    {
        var runs = new List<Result>();
        foreach (var r in (await ListAsync(Run)).Select(R.Id).Order()) runs.Add(await ReadRunAsync(r));
        return runs;
    }

    private protected string StatusOf(Result run) => OptionLabel(run.Header["狀態"]);

    private protected void SetActive(string user, bool active) => Db(db => { db.Set<AppUser>().Single(u => u.UserId == user).IsActive = active; return db.SaveForTests(); });

    /// <summary>每天排程與執行身分（K-07、T-P28）。</summary>
    [Trait("Category", "Postgres")]
    public sealed class Schedule : PlanReorderTests
    {
        /// <summary>T-P28 第 1 步：沒指定執行身分不能開；只有系統管理員看得到、改得了。</summary>
        [Fact]
        public async Task TP28_1_RunAsRequired_SystemAdminOnly()
        {
            await OpenAsync();
            var s = await SettingAsync();
            (s.GetProperty("active").GetBoolean(), s.GetProperty("schedulable").GetBoolean(), s.GetProperty("defaultTime").GetString(), s.GetProperty("action").GetString())
                .Should().Be((false, true, "06:00", "立即檢查"), "出廠一律關閉");
            await RejectedAsync(await PutScheduleAsync(true, null), HttpStatusCode.BadRequest, "PlanRunAsRequired");
            await RejectedAsync(await PutScheduleAsync(true, "no-such-user"), HttpStatusCode.BadRequest, "PlanRunAsRequired");
            await RejectedAsync(await PutScheduleAsync(true, Buyer, "25:00"), HttpStatusCode.BadRequest, "PlanTimeInvalid");
            SetActive("sales03", false);
            await RejectedAsync(await PutScheduleAsync(true, "sales03"), HttpStatusCode.BadRequest, "PlanRunAsInactive");

            var designers = await GroupAsync("設計者", OnlyPurchase);
            Db(db =>
            {
                db.Set<GroupProgramPrivilege>().Add(new GroupProgramPrivilege { GroupId = designers, ProgramCode = SystemProgramCodes.Designer, CanRead = true, CanEdit = true });
                return db.SaveForTests();
            });
            foreach (var user in new[] { OnlyPurchase, Manager })
            {
                (await PutScheduleAsync(true, Buyer, c: App.AsUser(user))).StatusCode.Should().Be(HttpStatusCode.Forbidden, user);
                (await App.AsUser(user).GetAsync($"{Base}/plans/settings")).StatusCode.Should().Be(HttpStatusCode.Forbidden, user);
            }
            (await SettingAsync()).GetProperty("active").GetBoolean().Should().BeFalse();

            // 兩位管理員同時改：版本不對不能蓋掉
            await ScheduleAsync(Buyer);
            (await Admin.PutAsJsonAsync($"{Base}/plans/settings/{PlanKey}", new { active = false, runAsUserId = Buyer, rowVersion = "old" })).StatusCode.Should().Be(HttpStatusCode.Conflict);
            // 版本過期又有欄位錯誤：先說內容被別人改過（#601 第二輪同類）
            (await Admin.PutAsJsonAsync($"{Base}/plans/settings/{PlanKey}", new { active = true, time = "25:00", runAsUserId = Buyer, rowVersion = "old" })).StatusCode.Should().Be(HttpStatusCode.Conflict);
        }

        /// <summary>T-P28 第 2～5 步：到時間以執行身分跑、一天一次；缺權限與停用帳號留失敗紀錄並通知；關機錯過只補當天一次。</summary>
        [Fact]
        public async Task TP28_2to5_DailyRun_FailuresRecorded_CatchUpOnce()
        {
            await OpenAsync();
            var item = await ItemAsync("螺絲包", 200, 500);
            At(4, "05:59");
            await ScheduleAsync(Buyer);
            await TickAsync();
            await NothingHappenedAsync();

            At(4, "06:10");
            await TickAsync();
            await TickAsync();
            var run = (await RunsAsync()).Should().ContainSingle("同一天只跑一次").Subject;
            (StatusOf(run), OptionLabel(run.Header["觸發方式"]), run.Rows[item].Outcome).Should().Be(("成功", "排程", "已建議"));
            (await Rig.GetAsync(run.Id)).GetProperty("createdUserId").GetString().Should().Be(Buyer);
            (await ListAsync(Pr)).Should().ContainSingle().Which.GetProperty("createdUserId").GetString().Should().Be(Buyer);
            (await SettingAsync()).GetProperty("ranToday").GetBoolean().Should().BeTrue();

            // 3：移出採購群組
            await MembersAsync("採購人員", OnlyPurchase);
            At(5, "06:10");
            await TickAsync();
            await TickAsync();
            var failed = (await RunsAsync()).Should().HaveCount(2, "失敗也算今天跑過，不重試").And.Subject.Last();
            (StatusOf(failed), failed.Rows.Count).Should().Be(("失敗", 0));
            failed.Header["失敗原因"].GetString().Should().StartWith("執行這個計畫需要").And.Contain("請購單").And.NotContain("螺絲包");
            (await Rig.GetAsync(failed.Id)).GetProperty("createdUserId").GetString().Should().Be(Buyer);
            var notices = Notices("planRunFailed");
            notices.Select(n => n.UserId).Should().BeEquivalentTo(["admin", Buyer], "通知執行身分與系統管理員");
            notices.Should().OnlyContain(n => n.TitleSnapshot.Contains("安全庫存補貨") && n.Link == $"/dynamic/{Run}/{failed.Id}" && !(n.DataJson ?? "").Contains("螺絲包"));
            (await ListAsync(Pr)).Should().ContainSingle();

            // 4：帳號停用
            await MembersAsync("採購人員", Buyer, OnlyPurchase);
            SetActive(Buyer, false);
            At(6, "06:10");
            await TickAsync();
            (await RunsAsync()).Last().Header["失敗原因"].GetString().Should().StartWith("執行身分「").And.EndWith("已停用");
            Notices("planRunFailed").Skip(2).Select(n => n.UserId).Should().Equal("admin");
            (await ListAsync(Pr)).Should().ContainSingle();
            (await SettingAsync()).GetProperty("runAsInactive").GetBoolean().Should().BeTrue();

            // 5：主機關了三天，09:00 才開機
            SetActive(Buyer, true);
            At(9, "09:00");
            await TickAsync();
            await TickAsync();
            var runs = await RunsAsync();
            runs.Should().HaveCount(4, "只補當天一次");
            runs.Last().Header["執行日"].GetString().Should().Be("2027-01-09");
        }

        /// <summary>T-P28 第 6、7 步：跨午夜記判定到期的那天、隔天照跑；提交後中斷不重跑。</summary>
        [Fact]
        public async Task TP28_6_7_MidnightAndCrashAfterCommit()
        {
            await OpenAsync();
            await ItemAsync("螺絲包", 200, 500);
            await ScheduleAsync(Buyer, "23:59");
            At(4, "23:59");
            await TickAsync(n => { if (n == 1) At(5, "00:01"); });
            var run = (await RunsAsync()).Should().ContainSingle().Subject;
            run.Header["執行日"].GetString().Should().Be("2027-01-04");
            (await Rig.GetAsync(R.Id((await ListAsync(Pr)).Single()))).GetProperty("values").GetProperty((await KeysAsync(Pr))["需求日"]).GetString().Should().Be("2027-01-04");
            (await SettingAsync()).GetProperty("lastRunDate").GetString().Should().Be("2027-01-04");

            At(5, "23:59");
            await TickAsync(crashAfter: true);
            (await RunsAsync()).Should().HaveCount(2, "隔天照跑");
            await TickAsync();
            (await RunsAsync()).Should().HaveCount(2, "已提交的不再跑");
            (await ListAsync(Pr)).Should().ContainSingle();
        }

        /// <summary>T-P28 第 6 步：跨過午夜才開始算，效期排除與條件裡的「今天」都用判定到期的那天。</summary>
        [Fact]
        public async Task TP28_6_Midnight_ExpiryAndConditionsUseDueDate()
        {
            await OpenAsync();
            At(4, "10:00");
            var supplier = await Inv.SupplierAsync("森和材料");
            var item = await ItemAsync("凝膠墊", 100);
            await SetAsync(ItemModule, item, ("批號控管", true), ("效期控管", true));
            await LotAsync(supplier, Warehouse, item, "L-TODAY", new DateOnly(2027, 1, 4), 40);
            await LotAsync(supplier, Warehouse, item, "L-LATER", new DateOnly(2027, 6, 30), 60);
            await RefillPackage.OpenAsync(Admin, RefillPackage.WithDateCondition);
            async Task<long> ThingAsync(string name, string until) => await CreateAsync(RefillPackage.Thing, await ByLabelAsync(RefillPackage.Thing, ("名稱", name), ("下限", 10), ("到期日", until)));
            await ThingAsync("今天到期", "2027-01-04");
            var overdue = await ThingAsync("昨天到期", "2027-01-03");
            await ScheduleAsync(Buyer, "23:59");
            await ScheduleAsync("admin", "23:59", key: RefillPackage.PlanKey);

            At(4, "23:59");
            await TickAsync(n => { if (n == 1) At(5, "00:01"); });
            var run = (await RunsAsync()).Should().ContainSingle().Subject;
            (StatusOf(run), run.Rows.Count).Should().Be(("成功", 0), "1/4 當天可用量還是 100，沒有低於最低量");
            (await ListAsync(Pr)).Should().BeEmpty();
            var ask = R.Id((await ListAsync(RefillPackage.Ask)).Should().ContainSingle().Subject);
            (await LinesOfAsync(ask, RefillPackage.AskLine)).Select(x => x["耗材"].GetInt64()).Should().Equal(overdue);

            At(5, "10:00");
            (await RunAsync()).Rows[item].Should().BeEquivalentTo(new { Available = 60m, Qty = 40m }, "手動執行照當天");
        }

        private int Outputs() => Db(db => db.Set<PlanOutput>().Count());

        /// <summary>手動與排程同時執行：都成功、各一筆紀錄，請購只有一張、來源表只有那一列，排程日期記在當天。</summary>
        [Fact]
        public async Task ManualAndScheduledAtOnce_OneRequisition()
        {
            await OpenAsync();
            await ItemAsync("螺絲包", 200, 500);
            await ScheduleAsync(Buyer);
            At(4, "06:10");
            var manual = PostRunAsync(App.AsUser(Manager));
            await Task.WhenAll(manual, TickAsync());
            await R.OkAsync(await manual);
            var runs = await RunsAsync();
            runs.Select(StatusOf).Should().Equal("成功", "成功");
            runs.Select(r => OptionLabel(r.Header["觸發方式"])).Should().BeEquivalentTo(["手動", "排程"]);
            runs.Select(r => r.Header["建議項數"].GetInt32()).Should().BeEquivalentTo([0, 1]);
            (await ListAsync(Pr)).Should().ContainSingle();
            Outputs().Should().Be(1);
            var s = await SettingAsync();
            (s.GetProperty("lastRunDate").GetString(), s.GetProperty("lastResult").GetString()).Should().Be(("2027-01-04", "succeeded"));
        }

        /// <summary>第一張請購建好之後第二張被驗證擋下：第一張也不留。手動什麼都沒有；排程只有失敗紀錄與日期。</summary>
        [Fact]
        public async Task SecondRequisitionRejected_FirstRolledBack()
        {
            await OpenAsync();
            var (a, b) = (await Inv.SupplierAsync("甲五金"), await Inv.SupplierAsync("乙五金"));
            await ItemAsync("螺絲包", 200, 300, supplier: a);
            await ItemAsync("墊圈包", 200, 500, supplier: b);
            await PolicyAsync("record.maxDetailRows", "1");
            var qty = (await Rig.FieldsAsync(PrLine)).Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == "數量").GetProperty("id").GetInt64();
            var rules = System.Text.Json.Nodes.JsonNode.Parse((await JsonOf(await Admin.GetAsync($"{Base}/modules/{PrLine}/rules"))).GetRawText())!.AsArray().Select(r => r!.DeepClone()).ToList();
            rules.Add(JsonSerializer.SerializeToNode(new
            {
                kind = "validation", targets = new[] { $"field:{qty}" }, active = true,
                message = new Dictionary<string, string> { ["zh-TW"] = "一次不能超過 499" }, condition = new { field = qty, op = "lt", value = 499 },
            })!);
            await OkAsync(await Admin.PutAsJsonAsync($"{Base}/modules/{PrLine}/rules", new { rules }));

            await RejectedAsync(await PostRunAsync(App.AsUser(Buyer)), HttpStatusCode.Conflict, "PlanOutputRejected");
            await NothingHappenedAsync();
            Outputs().Should().Be(0);

            await ScheduleAsync(Buyer);
            At(4, "06:10");
            await TickAsync();
            StatusOf((await RunsAsync()).Should().ContainSingle().Subject).Should().Be("失敗");
            (await ListAsync(Pr)).Should().BeEmpty();
            Outputs().Should().Be(0);
            var s = await SettingAsync();
            (s.GetProperty("lastRunDate").GetString(), s.GetProperty("lastResult").GetString()).Should().Be(("2027-01-04", "failed"));
        }

        /// <summary>寫失敗紀錄時拋例外（不是回失敗結果）：照樣記下今天跑過、通知，後面的計畫照跑，下一輪不重跑。</summary>
        [Fact]
        public async Task FailureRecordThrows_DateAndNoticeKept_NextPlanRuns()
        {
            await OpenAsync();
            await ItemAsync("螺絲包", 200, 500);
            await RefillPackage.OpenAsync(Admin);
            await CreateAsync(RefillPackage.Thing, await ByLabelAsync(RefillPackage.Thing, ("名稱", "試紙"), ("下限", 10)));
            await ScheduleAsync(Buyer);
            await ScheduleAsync("admin", key: RefillPackage.PlanKey);
            At(4, "06:10");
            await TickAsync(n => { if (n <= 2) throw new InvalidOperationException("資料庫暫時不能用（測試）"); });
            var s = await SettingAsync();
            (s.GetProperty("lastRunDate").GetString(), s.GetProperty("lastResult").GetString()).Should().Be(("2027-01-04", "failed"));
            Notices("planRunFailed").Select(n => n.UserId).Should().BeEquivalentTo(["admin", Buyer]);
            await NothingHappenedAsync();
            (await ListAsync(RefillPackage.Ask)).Should().ContainSingle("前一個計畫失敗不影響後面的");
            await TickAsync();
            (await ListAsync(Run)).Should().BeEmpty("今天跑過了");
        }

        /// <summary>範圍改變過的計畫關排程時拋例外：不跑它、後面的計畫照跑，下一輪再關。</summary>
        [Fact]
        public async Task CloseThrows_NextPlanRuns_ClosedNextTime()
        {
            await OpenAsync();
            await ItemAsync("螺絲包", 200, 500);
            await RefillPackage.OpenAsync(Admin);
            await CreateAsync(RefillPackage.Thing, await ByLabelAsync(RefillPackage.Thing, ("名稱", "試紙"), ("下限", 10)));
            await ScheduleAsync(Buyer);
            await ScheduleAsync("admin", key: RefillPackage.PlanKey);
            PlanSetting Changed(DbContext db) => db.Set<PlanSetting>().Single(x => x.RunAsUserId == Buyer);
            Db(db => { Changed(db).Fingerprint = "changed"; return db.SaveForTests(); });
            At(4, "06:10");
            await TickAsync(n => { if (n == 1) throw new InvalidOperationException("資料庫暫時不能用（測試）"); });
            await NothingHappenedAsync();
            Db(db => Changed(db).Active).Should().BeTrue("這一輪沒關成");
            (await ListAsync(RefillPackage.Ask)).Should().ContainSingle("關不掉不影響後面的");
            await TickAsync();
            Db(db => db.Set<PlanSetting>().Single(x => x.PlanKey != RefillPackage.PlanKey).Active).Should().BeFalse("下一輪關掉");
            await NothingHappenedAsync();
        }

        /// <summary>T-P28 第 8 步：原交易失敗回滾後租約被別的實例接手，原持有者不寫失敗紀錄、不通知。</summary>
        [Fact]
        public async Task TP28_8_LeaseTakenOver_NoFailureRecord()
        {
            await OpenAsync();
            await ItemAsync("螺絲包", 200, 500);
            await ScheduleAsync(OnlyPurchase);
            At(4, "06:10");
            await TickAsync(n =>
            {
                if (n == 2) Db(db => { db.Set<ScheduledJob>().Single(j => j.JobKey == JobKey).LeaseOwner = "other-host"; return db.SaveForTests(); });
            });
            await NothingHappenedAsync();
            Notices("planRunFailed").Should().BeEmpty();
            (await SettingAsync()).TryGetProperty("lastRunDate", out var last).Should().Be(last.ValueKind == JsonValueKind.Null);
        }

        /// <summary>T-P28 第 9、10 步：當天跑過就不再跑、手動不算；到期後才關掉或換人就略過，不算失敗。</summary>
        [Fact]
        public async Task TP28_9_10_RanToday_AndChangedBetweenDueAndRun()
        {
            await OpenAsync();
            await ItemAsync("螺絲包", 200, 500);
            await ScheduleAsync(Buyer);
            At(4, "06:10");
            await TickAsync();
            await ScheduleAsync(Buyer, "08:00");
            At(4, "08:30");
            await TickAsync();
            await ScheduleAsync(Buyer, "08:00", active: false);
            await ScheduleAsync(Buyer, "08:00");
            await TickAsync();
            (await RunsAsync()).Should().ContainSingle("改晚時間、關掉再開都不會當天再跑");

            At(5, "07:00");
            await RunAsync(App.AsUser(Buyer));
            (await SettingAsync()).GetProperty("ranToday").GetBoolean().Should().BeFalse("手動執行不算");
            At(5, "08:10");
            await TickAsync();
            (await RunsAsync()).Select(r => OptionLabel(r.Header["觸發方式"])).Should().Equal("排程", "手動", "排程");

            At(6, "08:10");
            await TickAsync(n => { if (n == 1) Db(db => { db.Set<PlanSetting>().Single().Active = false; return db.SaveForTests(); }); });
            await ScheduleAsync(Buyer, "08:00");
            await TickAsync(n => { if (n == 1) Db(db => { db.Set<PlanSetting>().Single().RunAsUserId = Manager; return db.SaveForTests(); }); });
            (await RunsAsync()).Should().HaveCount(3, "略過：沒有紀錄");
            Notices("planRunFailed").Should().BeEmpty("略過不算失敗");
            await TickAsync();
            (await RunsAsync()).Should().HaveCount(4, "下一輪以新的執行身分跑");
            (await Rig.GetAsync((await RunsAsync()).Last().Id)).GetProperty("createdUserId").GetString().Should().Be(Manager);
        }

        /// <summary>T-P28 第 11 步：產出被驗證擋下，失敗紀錄與通知不帶驗證訊息裡的品項與數量；手動執行的人看得到原因。</summary>
        [Fact]
        public async Task TP28_11_OutputRejected_ReasonWithoutValues()
        {
            await OpenAsync();
            await ItemAsync("螺絲包", 200, 500);
            var qty = (await Rig.FieldsAsync(PrLine)).Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == "數量").GetProperty("id").GetInt64();
            var rules = System.Text.Json.Nodes.JsonNode.Parse((await JsonOf(await Admin.GetAsync($"{Base}/modules/{PrLine}/rules"))).GetRawText())!.AsArray().Select(r => r!.DeepClone()).ToList();
            rules.Add(JsonSerializer.SerializeToNode(new
            {
                kind = "validation", targets = new[] { $"field:{qty}" }, active = true,
                message = new Dictionary<string, string> { ["zh-TW"] = "螺絲包一次不能超過 499" }, condition = new { field = qty, op = "lt", value = 499 },
            })!);
            await OkAsync(await Admin.PutAsJsonAsync($"{Base}/modules/{PrLine}/rules", new { rules }));
            (await RejectedAsync(await PostRunAsync(App.AsUser(Buyer)), HttpStatusCode.Conflict, "PlanOutputRejected")).Should().Contain("請購單").And.Contain("螺絲包一次不能超過 499");
            await NothingHappenedAsync();

            await ScheduleAsync(Buyer);
            At(4, "06:10");
            await TickAsync();
            var run = (await RunsAsync()).Should().ContainSingle().Subject;
            (StatusOf(run), run.Header["失敗原因"].GetString()).Should().Be(("失敗", "「請購單」存不進去"));
            Notices("planRunFailed").Should().NotBeEmpty().And.OnlyContain(n => !(n.TitleSnapshot + n.DataJson).Contains("螺絲包") && !(n.TitleSnapshot + n.DataJson).Contains("499"));
            (await ListAsync(Pr)).Should().BeEmpty();
        }

        /// <summary>T-P50 的排程面：供應商權限唯讀時只留失敗紀錄，原因和手動看到的同一句。</summary>
        [Fact]
        public async Task TP50_ReadOnlyOutputField_ScheduleFails_SameReason()
        {
            await OpenAsync();
            await ItemAsync("螺絲包", 200, 500);
            var group = (await JsonOf(await Admin.GetAsync($"{Base}/admin/groups"))).EnumerateArray()
                .Single(g => g.GetProperty("nameI18n").GetProperty("zh-TW").GetString() == "採購人員").GetProperty("id").GetInt64();
            await GrantAsync(PrLine, group, [], readOnly: ["供應商"]);
            var manual = await RejectedAsync(await PostRunAsync(App.AsUser(Buyer)), HttpStatusCode.Forbidden, "PlanForbidden");
            manual.Should().Contain("「請購明細」的欄位寫入");
            await ScheduleAsync(Buyer);
            At(4, "06:10");
            await TickAsync();
            var run = (await RunsAsync()).Should().ContainSingle().Subject;
            StatusOf(run).Should().Be("失敗");
            manual.Should().Contain(run.Header["失敗原因"].GetString());
            (await ListAsync(Pr)).Should().BeEmpty();
        }

        /// <summary>T-P28 第 12 步：同一輪兩個計畫各用各的執行身分，前一個人的權限不會帶到下一個。</summary>
        [Fact]
        public async Task TP28_12_TwoPlans_EachWithItsOwnIdentity()
        {
            await OpenAsync();
            await ItemAsync("螺絲包", 200, 500);
            await RefillPackage.OpenAsync(Admin);
            await CreateAsync(RefillPackage.Thing, await ByLabelAsync(RefillPackage.Thing, ("名稱", "試紙"), ("下限", 10)));
            var group = await GroupAsync("耗材管理", Buyer);
            foreach (var m in RefillPackage.Headers) await GrantAsync(m, group, ["read", "add"]);
            await ScheduleAsync(Buyer);
            await ScheduleAsync(OnlyPurchase, key: RefillPackage.PlanKey);
            At(4, "06:10");
            await TickAsync();
            StatusOf((await RunsAsync()).Should().ContainSingle().Subject).Should().Be("成功");
            (await ListAsync(RefillPackage.Ask)).Should().BeEmpty("甲看得到耗材，乙看不到；乙的計畫不能沿用甲的權限");
            (await SettingAsync(RefillPackage.PlanKey)).GetProperty("lastResult").GetString().Should().Be("failed");

            await ScheduleAsync(Buyer, key: RefillPackage.PlanKey);
            At(5, "06:10");
            await TickAsync();
            (await ListAsync(RefillPackage.Ask)).Should().ContainSingle("換成有權限的人就照跑");
        }
    }

    /// <summary>T-P59 第 5 步：產出觸發的自動動作超過一次寫入的上限。</summary>
    [Trait("Category", "Postgres")]
    public sealed class WriteLimit : PlanReorderTests
    {
        public WriteLimit() : base(s => s.AddSingleton<IEffectHandler, NoteWriter>()) { }

        private sealed class NoteWriter : IEffectHandler
        {
            public string Name => "note-writer";
            public IReadOnlyList<string> ValidateArgs(JsonElement? args) => [];
            public IReadOnlyList<EffectWrite> DeclareWrites(JsonElement? args) => [new EffectWrite(args!.Value.GetProperty("module").GetString()!, Create: true)];

            public async Task<EffectResult> ApplyAsync(EffectContext context, CancellationToken ct)
            {
                var (module, title) = (context.Args!.Value.GetProperty("module").GetString()!, context.Args.Value.GetProperty("title").GetString()!);
                for (var i = 0; i < 2; i++)
                    if (await context.Writer.CreateAsync(module, new Dictionary<string, JsonElement?> { [title] = JsonSerializer.SerializeToElement($"外掛 {i}") }, ct) is { IsSuccess: false } failed)
                        return EffectResult.Fail(failed.Message ?? "寫入失敗");
                return EffectResult.Ok;
            }
        }

        [Fact]
        public async Task TP59_5_TooManyWrites_ManualScheduledAndPlugin()
        {
            await OpenAsync();
            var item = await ItemAsync("螺絲包", 200, 500);
            var notes = await CreateModule(Admin);
            await Activate(Admin, notes);
            var title = await TitleKey(Admin, notes);
            async Task<string> EventAsync(string key, params object[] effects)
            {
                await R.OkAsync(await Admin.PostAsJsonAsync($"{Base}/events", new
                {
                    key, name = new Dictionary<string, string> { ["zh-TW"] = key }, sourceModuleKey = Pr, active = true,
                    definition = new { trigger = new { on = "create" }, effects },
                }));
                return key;
            }
            var set = new[] { new { to = FieldId(title), @const = "通知" } };
            var many = await EventAsync("pr-notes", new { code = "a", kind = "create", targetModuleKey = notes, set }, new { code = "b", kind = "create", targetModuleKey = notes, set });
            await PolicyAsync("event.maxWritesPerRequest", "1");

            async Task BlockedAsync(int day)
            {
                var text = await RejectedAsync(await PostRunAsync(App.AsUser(Buyer)), HttpStatusCode.Conflict, "PlanTooManyWrites");
                text.Should().Contain("這次要建立 1 張單據").And.Contain("一次 1 筆的上限").And.NotContain("螺絲包");
                (await ListAsync(Pr)).Should().BeEmpty();
                await ScheduleAsync(Buyer);
                At(day, "06:10");
                await TickAsync();
                var run = (await RunsAsync()).Last();
                StatusOf(run).Should().Be("失敗");
                text.Should().Contain(run.Header["失敗原因"].GetString());
                Notices("planRunFailed").Should().HaveCount(2 * (day - 3));
                (await ListAsync(Pr)).Should().BeEmpty();
                (await ListAsync(notes)).Should().BeEmpty();
            }
            await BlockedAsync(4);
            var pr = await Admin.PostAsJsonAsync($"{Base}/modules/{Pr}/records", new { values = new { }, details = new Dictionary<string, object[]> { [PrLine] = [new { values = await ByLabelAsync(PrLine, ("品項", item), ("數量", 1)) }] } });
            pr.StatusCode.Should().Be(HttpStatusCode.Conflict);
            R.Text(await pr.Content.ReadAsStringAsync()).Should().Contain("自動動作寫入的記錄超過 1 筆").And.NotContain("PlanTooManyWrites", "一般新增照舊");

            await OkAsync(await Admin.DeleteAsync($"{Base}/events/{many}"));
            await EventAsync("pr-plugin", new { code = "run", kind = "custom", handler = "note-writer", args = new { module = notes, title } });
            await BlockedAsync(5);

            await PolicyAsync("event.maxWritesPerRequest", "2");
            (await RunAsync(App.AsUser(Buyer))).Header["產生請購張數"].GetInt32().Should().Be(1);
            (await ListAsync(notes)).Should().HaveCount(2);
        }
    }
}
