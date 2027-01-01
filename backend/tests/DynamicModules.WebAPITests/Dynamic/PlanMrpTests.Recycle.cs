using System.Net;
using System.Net.Http.Json;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.TestSupport;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

public abstract partial class PlanMrpTests
{
    /// <summary>
    /// 回收舊建議（§8.2 第 4 點）：刪單據是破壞性動作，先證明不該刪的都不刪。
    /// 每案的起點都一樣：訂單要 5 個自製品，元件外購每個 2 支 → 一張工令草稿、一張請購草稿（元件兩種，兩列）。
    /// </summary>
    [Trait("Category", "Postgres")]
    public abstract class RecycleCases : PlanMrpTests
    {
        private protected long _product, _leg, _screw, _order, _wo, _pr;

        private protected async Task FirstRunAsync(bool sales = true)
        {
            await OpenMrpAsync(sales);
            (_product, _leg, _screw) = (await MakeAsync("邊桌"), await BuyAsync("桌腳"), await BuyAsync("螺絲包"));
            await BomAsync(_product, 1, (_leg, 2, 0), (_screw, 1, 0));
        }

        private protected async Task SuggestedAsync()
        {
            await FirstRunAsync();
            _order = await OrderAsync((_product, 5, "2027-01-15"));
            var run = await MrpAsync();
            (run.Int("建議工令數"), run.Int("建議請購列數"), run.Int("產生單據張數"), run.Int("回收張數")).Should().Be((1, 2, 2, 0));
            _wo = (await WoOfAsync(_product))!["id"].GetInt64();
            _pr = R.Id((await ListAsync(Pr)).Single());
        }

        private protected async Task<long> PrLineOfAsync(long item) => (await LinesOfAsync(_pr, PrLine)).Single(l => l["品項"].GetInt64() == item)["id"].GetInt64();

        private protected async Task<long> TaskAsync(long record)
        {
            var res = await Admin.PostAsJsonAsync($"{Base}/records/{record}/tasks", new { title = "先問供應商" });
            res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
            return R.Id(await JsonOf(res));
        }

        /// <summary>規則在工令建立時自動建一個任務。</summary>
        private protected async Task RuleAsync()
        {
            var (assignee, _, _) = await AddField(Admin, Wo, "user");
            await R.OkAsync(await Admin.PostAsJsonAsync($"{Base}/modules/{Wo}/task-rules", new
            {
                key = "wo-check", name = new Dictionary<string, string> { ["zh-TW"] = "開單檢查" }, active = true, repeat = "once", trigger = new { on = "onCreate" },
                tasks = new[] { new { code = "check", title = new Dictionary<string, string> { ["zh-TW"] = "確認圖面" }, assigneeFieldId = assignee, dueOffsetDays = 1 } }
            }));
        }

        private protected long RuleTask() => Db(db => db.Set<TaskItem>().Single(t => t.RecordId == _wo && t.RuleId != null).Id);

        /// <summary>自訂模組以參照指到請購單；回那筆記錄。</summary>
        private protected async Task<(long Record, string Module, string Field)> ReferencedAsync(string onDelete)
        {
            var module = await CreateModule(Admin);
            var (_, field, _) = await AddField(Admin, module, "reference", new { refTarget = new { kind = "module", key = Pr }, onDelete });
            await Activate(Admin, module);
            return (await CreateAsync(module, new() { [await TitleKey(Admin, module)] = "引用請購", [field] = _pr }), module, field);
        }

        /// <summary>任務掛在用料列上也算。明細沒有任務入口，直接寫。</summary>
        private protected async Task TaskOnLineAsync()
        {
            var row = (await LinesOfAsync(_wo, WoMaterial))[0]["id"].GetInt64();
            var id = await TaskAsync(_wo);
            Rig.Db(db => { db.Set<TaskItem>().Single(t => t.Id == id).RecordId = row; return db.SaveForTests(); });
        }

        private protected async Task TP34_Touched_IsKeptAsync(string touch)
        {
            if (touch.StartsWith("wo-rule-task", StringComparison.Ordinal))
            {
                await FirstRunAsync();
                await RuleAsync();
                _order = await OrderAsync((_product, 5, "2027-01-15"));
                await MrpAsync();
                _wo = (await WoOfAsync(_product))!["id"].GetInt64();
                _pr = R.Id((await ListAsync(Pr)).Single());
            }
            else await SuggestedAsync();
            (long Record, string Module, string Field)? reference = null;
            switch (touch)
            {
                case "wo-header": await SetAsync(Wo, _wo, ("備註", "先排這張")); break;
                case "wo-reverted":
                    await SetAsync(Wo, _wo, ("工令數量", 6));
                    await SetAsync(Wo, _wo, ("工令數量", 5));
                    break;
                case "wo-released": await MoveWoAsync(_wo, "已發放"); break;
                case "wo-material":
                    var row = (await LinesOfAsync(_wo, WoMaterial))[0]["id"].GetInt64();
                    await SetLineAsync(_wo, WoMaterial, row, ("說明", "改用新料"));
                    break;
                case "wo-human-task": await TaskAsync(_wo); break;
                case "wo-line-task": await TaskOnLineAsync(); break;
                case "wo-rule-task-comment":
                    await OkAsync(await Admin.PostAsync($"{Base}/tasks/{RuleTask()}/comments", new MultipartFormDataContent { { new StringContent("圖面要換版"), "body" } }), HttpStatusCode.Created);
                    break;
                case "wo-rule-task-edited": Rig.Db(db => { db.Set<TaskItem>().Single(t => t.RecordId == _wo).ModifiedBy = Planner; return db.SaveForTests(); }); break;
                case "wo-rule-task-participant":
                    Rig.Db(db => { db.Set<TaskParticipant>().Add(new TaskParticipant { TaskId = RuleTask(), UserId = Buyer, Reason = TaskParticipantReason.Mentioned }); return db.SaveForTests(); });
                    break;
                case "pr-line": await SetLineAsync(_pr, PrLine, await PrLineOfAsync(_leg), ("數量", 12)); break;
                case "pr-line-deleted":
                    var gone = await PrLineOfAsync(_screw);
                    await OkAsync(await PutRowsAsync(_pr, PrLine, new { id = gone, rowVersion = await RowVersionAsync(_pr, PrLine, gone), values = new { }, _delete = true }));
                    break;
                case "pr-line-added" or "pr-line-added-then-deleted":
                    var before = (await LinesOfAsync(_pr, PrLine)).Select(l => l["id"].GetInt64()).ToHashSet();
                    await OkAsync(await PutRowsAsync(_pr, PrLine, new { values = await ByLabelAsync(PrLine, ("品項", _product), ("數量", 1)) }));
                    if (touch == "pr-line-added") break;
                    var added = (await LinesOfAsync(_pr, PrLine)).Select(l => l["id"].GetInt64()).Single(id => !before.Contains(id));
                    await OkAsync(await PutRowsAsync(_pr, PrLine, new { id = added, rowVersion = await RowVersionAsync(_pr, PrLine, added), values = new { }, _delete = true }));
                    break;
                case "pr-submitted": await MovePrAsync(_pr, "已送出"); break;
                case "pr-converted":
                    await MovePrAsync(_pr, "已送出");
                    var supplier = await Inv.SupplierAsync("大同五金");
                    foreach (var l in await LinesOfAsync(_pr, PrLine)) await SetLineAsync(_pr, PrLine, l["id"].GetInt64(), ("供應商", supplier));
                    await ToPoAsync(_pr, (await PrLineOfAsync(_leg), 4));
                    break;
                default: reference = await ReferencedAsync(touch["pr-ref-".Length..]); break;
            }

            var (kept, other) = touch.StartsWith("wo-", StringComparison.Ordinal) ? (_wo, _pr) : (_pr, _wo);
            var run = await MrpAsync(acknowledge: "plan:prod-mrp:1-999999");

            (await AliveAsync(kept)).Should().BeTrue($"{touch}：有人動過的要保留");
            (await AliveAsync(other)).Should().BeFalse("沒人動過的照樣回收重建");
            run.Int("回收張數").Should().Be(1);
            if (touch.StartsWith("wo-", StringComparison.Ordinal)) run.Rows[_product].Should().BeEquivalentTo(new { OpenWo = 5m, Outcome = NotNeeded }, "保留的工令算進供給");
            else run.Rows[_screw].OpenPr.Should().Be(touch == "pr-line-deleted" ? 0m : 5m, "保留的請購算進供給");
            if (reference is { } r)
            {
                (await AliveAsync(r.Record)).Should().BeTrue("引用它的記錄沒有被刪");
                (await Rig.GetAsync(r.Record)).GetProperty("values").GetProperty(r.Field).GetInt64().Should().Be(_pr, "也沒有被清空");
            }
        }
    }

    /// <summary>動過工令草稿的保留；沒人碰過的規則任務照樣回收。</summary>
    [Trait("Category", "Postgres")]
    public sealed class RecycleWorkorder : RecycleCases
    {
        /// <summary>
        /// T-P34 第 3 步：有人動過、送出、掛了任務或刪了會動到別的記錄的單據都不刪，算進供給，整次不失敗；另一張沒人動過的照樣回收重建。
        /// 確認鍵故意把全部產出都寫進去：自己多填的 Id 不會讓不該刪的變成可刪。
        /// </summary>
        [Theory]
        [InlineData("wo-header")]
        [InlineData("wo-reverted")]
        [InlineData("wo-released")]
        [InlineData("wo-material")]
        [InlineData("wo-human-task")]
        [InlineData("wo-line-task")]
        [InlineData("wo-rule-task-comment")]
        [InlineData("wo-rule-task-edited")]
        [InlineData("wo-rule-task-participant")]
        public Task TP34_Touched_IsKept(string touch) => TP34_Touched_IsKeptAsync(touch);   // T-P34 第 3 步

        /// <summary>T-P34 第 2、3 步：規則自動建、沒人碰過任務的照樣回收。</summary>
        [Fact]
        public async Task TP34_UntouchedRuleTask_IsRecycled()   // T-P34
        {
            await FirstRunAsync();
            await RuleAsync();
            await OrderAsync((_product, 5, "2027-01-15"));
            await MrpAsync();
            _wo = (await WoOfAsync(_product))!["id"].GetInt64();
            RuleTask().Should().BePositive();

            (await ConfirmedMrpAsync()).Int("回收張數").Should().Be(2);
            (await AliveAsync(_wo)).Should().BeFalse();
            (await AllAsync(Wo)).Should().ContainSingle();
        }

        /// <summary>T-P34 第 5 步：拿到 409 之後才有人改的保留。</summary>
        [Fact]
        public async Task TP34_ChangedAfterPrompt_IsKept()   // T-P34 第 5 步
        {
            await SuggestedAsync();
            var (key, _) = await ConfirmKeyAsync();
            await SetAsync(Pr, _pr, ("備註", "我來處理"));

            (await MrpAsync(acknowledge: key)).Int("回收張數").Should().Be(1);
            (await AliveAsync(_pr)).Should().BeTrue();
            (await AliveAsync(_wo)).Should().BeFalse();
        }

        /// <summary>T-P34 第 7 步：所屬期間鎖住的保留並算進供給，整次成功，確認訊息不列它。</summary>
        [Fact]
        public async Task TP34_LockedPeriod_IsKept()   // T-P34 第 7 步
        {
            await SuggestedAsync();
            Rig.Db(db =>
            {
                var module = db.Set<Module>().Single(m => m.Key == Pr);
                var date = db.Set<Field>().Where(f => f.ModuleId == module.Id).AsEnumerable().Single(f => f.LabelI18n.Resolve("zh-TW") == "請購日");
                var group = new PeriodLockGroup { Code = "t-lock", NameI18n = new I18nText([KeyValuePair.Create("zh-TW", "測試期間")]), LockedThrough = new DateOnly(2027, 1, 5) };
                db.Add(group);
                db.SaveForTests();
                db.Add(new PeriodLockMember { GroupId = group.Id, ModuleId = module.Id, DateFieldId = date.Id });
                return db.SaveForTests();
            });
            App.Clock.Fixed = new DateTime(2027, 1, 6, 10, 0, 0);
            var no = (await AllAsync(Pr)).Single()["請購單號"].GetString();

            var (key, message) = await ConfirmKeyAsync();
            message.Should().Contain("1 張").And.NotContain(no);
            var run = await MrpAsync(acknowledge: key);
            run.Int("回收張數").Should().Be(1);
            (await AliveAsync(_pr)).Should().BeTrue();
            run.Rows[_leg].Should().BeEquivalentTo(new { OpenPr = 10m, Outcome = NotNeeded });
        }
    }

    /// <summary>動過請購草稿的保留；確認清單與確認鍵。</summary>
    [Trait("Category", "Postgres")]
    public sealed class RecycleRequisition : RecycleCases
    {
        /// <summary>
        /// T-P34 第 3 步：有人動過、送出、掛了任務或刪了會動到別的記錄的單據都不刪，算進供給，整次不失敗；另一張沒人動過的照樣回收重建。
        /// 確認鍵故意把全部產出都寫進去：自己多填的 Id 不會讓不該刪的變成可刪。
        /// </summary>
        [Theory]
        [InlineData("pr-line")]
        [InlineData("pr-line-deleted")]
        [InlineData("pr-line-added-then-deleted")]
        [InlineData("pr-line-added")]
        [InlineData("pr-submitted")]
        [InlineData("pr-ref-restrict")]
        [InlineData("pr-ref-cascade")]
        [InlineData("pr-ref-setNull")]
        [InlineData("pr-converted")]
        public Task TP34_Touched_IsKept(string touch) => TP34_Touched_IsKeptAsync(touch);   // T-P34 第 3 步

        /// <summary>T-P34 第 1、2、6 步：沒確認時列出張數與單號、什麼都沒變；補貨與手開的不列；沒有可回收的直接執行。</summary>
        [Fact]
        public async Task TP34_Unconfirmed_ListsAndChangesNothing()   // T-P34 第 1、2、6 步
        {
            await SuggestedAsync();
            var manual = await PrAsync(_screw, 1);
            var runs = (await ListAsync(Mrp)).Count;
            var nos = new[] { (await AllAsync(Wo)).Single()["工令號"].GetString()!, (await AllAsync(Pr)).Single(p => p["id"].GetInt64() == _pr)["請購單號"].GetString()! };

            var (key, message) = await ConfirmKeyAsync();
            key.Should().MatchRegex(@"^plan:prod-mrp:\d+(-\d+)?(\.\d+(-\d+)?)*$");
            message.Should().Contain("2 張").And.ContainAll(nos);
            (await ListAsync(Mrp)).Should().HaveCount(runs);
            (await AliveAsync(_wo) && await AliveAsync(_pr)).Should().BeTrue();

            var run = await MrpAsync(acknowledge: key);
            run.Int("回收張數").Should().Be(2);
            (await AliveAsync(_wo) || await AliveAsync(_pr)).Should().BeFalse();
            (await AliveAsync(manual)).Should().BeTrue("手開的不屬於這個計畫");
            (await RequisitionedAsync()).Where(l => l.Pr != manual).Select(l => (l.Item, l.Qty)).Should().BeEquivalentTo([(_leg, 10m), (_screw, 4m)], "手開的 1 個算進供給");

            // 改過之後沒有可回收的：直接執行
            await SetAsync(Wo, (await WoOfAsync(_product))!["id"].GetInt64(), ("備註", "已排程"));
            await SetAsync(Pr, (await RequisitionedAsync()).First(l => l.Pr != manual).Pr, ("備註", "已詢價"));
            (await MrpAsync()).Int("回收張數").Should().Be(0);
        }

        /// <summary>
        /// T-P34 第 4 步：刪掉「為訂單」指的訂單，系統清空了工令的參照：和產出時不一樣就保留（D-115），歷程帶來由；請購單沒有被改到，照樣回收。
        /// 整批重算沒有改到值，不算不一樣。
        /// </summary>
        [Fact]
        public async Task TP34_SystemCleared_IsKept_UnchangedByRecompute_IsRecycled()   // T-P34 第 4 步
        {
            await SuggestedAsync();
            (await WoOfAsync(_product))!["為訂單（參考）"].GetInt64().Should().Be(_order);
            await DeleteRecordAsync(_order);
            (await WoOfAsync(_product))!.Should().NotContainKey("為訂單（參考）");
            Db(db => db.Set<RecordHistory>().Where(h => h.RecordId == _wo).OrderByDescending(h => h.Id).First().Cause).Should().Be("refCleared");
            foreach (var enabled in new[] { false, true })
                await OkAsync(await Admin.PutAsJsonAsync($"{Base}/apps/purchase/integrations/fromInventory", new { enabled }));

            var run = await ConfirmedMrpAsync();
            run.Int("回收張數").Should().Be(1);
            (await AliveAsync(_wo)).Should().BeTrue("系統改過的也保留，要自己刪");
            (await AliveAsync(_pr)).Should().BeFalse();
            run.Rows[_leg].Should().BeEquivalentTo(new { Demand = 10m, OpenPr = 0m, Outcome = Suggested }, "保留的工令照樣要用料");
        }

        /// <summary>T-P61：確認鍵寫明是哪幾張，之後換了、多了、少列或格式不對都要重新確認。</summary>
        [Fact]
        public async Task TP61_KeyNamesTheDrafts()   // T-P61
        {
            await SuggestedAsync();
            var task = await TaskAsync(_pr);   // P0：掛著人建的任務，先保留
            var old = _pr;
            await OrderAsync((_product, 3, "2027-01-20"));
            await MrpAsync(acknowledge: (await ConfirmKeyAsync()).Key);

            var first = (await ConfirmKeyAsync()).Key;
            await MrpAsync(acknowledge: first);
            var (second, _) = await ConfirmKeyAsync(acknowledge: first);
            second.Should().NotBe(first, "草稿已經換過一批");

            // 任務刪掉後 P0 變成可回收，不在原本的清單裡
            await OkAsync(await Admin.DeleteAsync($"{Base}/tasks/{task}"));
            var (third, message) = await ConfirmKeyAsync(acknowledge: second);
            message.Should().Contain((await AllAsync(Pr)).Single(p => p["id"].GetInt64() == old)["請購單號"].GetString());

            var ids = third["plan:prod-mrp:".Length..];
            foreach (var bad in new[] { "plan:prod-mrp", "plan:prod-mrp:", "plan:prod-mrp:abc", "plan:prod-mrp:9-1", "plan:prod-mrp:1-2-3", "plan:prod-mrp:5.1", $"plan:prod-mrp: {ids}", $"plan:pur-reorder:{ids}", "plan:prod-mrp:1-1" })
                await ConfirmKeyAsync(acknowledge: bad);
            (await AliveAsync(old)).Should().BeTrue("沒確認就什麼都不動");

            (await MrpAsync(acknowledge: $"other-check,{third}")).Int("回收張數").Should().BePositive();
            (await AliveAsync(old)).Should().BeFalse();
        }
    }
}
