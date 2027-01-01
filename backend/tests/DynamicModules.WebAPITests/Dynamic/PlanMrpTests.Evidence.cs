using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using DynamicModules.Application.Dynamic.OpsService.Scheduling;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.TestSupport;
using DynamicModules.WebAPITests.Ops;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

public abstract partial class PlanMrpTests
{
    /// <summary>
    /// 回收判準的盤點（設計 §8.2 第 4 點、D-115）：只有產出後沒有任何人碰過、刪了也不會動到別的記錄才回收，證據不足就保留。
    /// 每一列是一條會留下（或抹掉）人為痕跡、或會連帶動到別的記錄的路徑；直接改明細、任務、參照、狀態的在 <see cref="RecycleCases"/>。
    /// </summary>
    [Trait("Category", "Postgres")]
    public abstract class EvidenceCases : PlanMrpTests
    {
        private protected const string PurgeJob = "record.purgedeleted";
        private protected long _product, _leg, _order, _wo, _pr;

        /// <summary>訂單要 5 個自製品，元件外購每個 2 支 → 一張工令草稿、一張請購草稿。</summary>
        private protected async Task SuggestedAsync(Func<Task>? before = null)
        {
            await OpenMrpAsync();
            (_product, _leg) = (await MakeAsync("邊桌"), await BuyAsync("桌腳"));
            await BomAsync(_product, 1, (_leg, 2, 0));
            _order = await OrderAsync((_product, 5, "2027-01-15"));
            if (before is not null) await before();
            (await MrpAsync()).Int("產生單據張數").Should().Be(2);
            _wo = (await WoOfAsync(_product))!["id"].GetInt64();
            _pr = R.Id((await ListAsync(Pr)).Single());
        }

        private protected async Task PutAsync(long id, string key, object? value) => await OkAsync(await Admin.PutAsJsonAsync($"{Base}/records/{id}",
            new { values = new Dictionary<string, object?> { [key] = value }, rowVersion = (await Rig.GetAsync(id)).GetProperty("rowVersion").GetString() }));

        /// <summary>刪除定義（欄位、區塊、模組）：確認筆數照刪除檢查給的。</summary>
        private protected async Task DeleteDefinitionAsync(string path)
        {
            var check = await GetOkAsync(App, Admin, $"{Base}/{path}/delete-check");
            var res = await Admin.DeleteAsync($"{Base}/{path}?purged={check.GetProperty("purge").GetProperty("records").GetInt32()}");
            res.IsSuccessStatusCode.Should().BeTrue(R.Text(await res.Content.ReadAsStringAsync()) + check);
        }

        private protected async Task DeactivateFieldAsync(long id) => await OkAsync(await Admin.PutAsJsonAsync($"{Base}/fields/{id}/status", new { status = "Inactive" }));

        /// <summary>在工令的自訂欄位填了又清空，再把欄位停用、刪除：欄位的歷程跟著沒了。</summary>
        private protected async Task FillClearPurgeAsync(bool wholeBlock = false)
        {
            long block = 0;
            if (wholeBlock)
                block = (await JsonOf(await Admin.PostAsJsonAsync($"{Base}/modules/{Wo}/blocks", new { label = new Dictionary<string, string> { ["zh-TW"] = "臨時" } }))).GetProperty("id").GetInt64();
            long id;
            string key;
            if (wholeBlock)
            {
                var f = await JsonOf(await Admin.PostAsJsonAsync($"{Base}/modules/{Wo}/fields", new { blockId = block, type = "text", label = new Dictionary<string, string> { ["zh-TW"] = "臨時" }, config = new { } }));
                (id, key) = (f.GetProperty("id").GetInt64(), f.GetProperty("key").GetString()!);
            }
            else (id, key, _) = await AddField(Admin, Wo, "text");
            await PutAsync(_wo, key, "先排這張");
            await PutAsync(_wo, key, null);
            await DeactivateFieldAsync(id);
            await DeleteDefinitionAsync(wholeBlock ? $"blocks/{block}" : $"fields/{id}");
            Db(db => db.Set<RecordHistory>().Any(h => h.FieldId == id)).Should().BeFalse("測試前提：歷程已經清掉");
        }

        /// <summary>自訂模組以參照指到 <paramref name="target"/>；回那筆記錄。</summary>
        private protected async Task<(long Record, string Module, long Field)> ReferencedAsync(string targetModule, long target, bool detail = false, bool ownBlock = false)
        {
            var module = await CreateModule(Admin);
            var config = new { refTarget = new { kind = "module", key = targetModule }, relation = detail ? "detail" : null };
            long id;
            string field;
            if (!ownBlock) (id, field, _) = await AddField(Admin, module, "reference", config);
            else
            {
                var label = new Dictionary<string, string> { ["zh-TW"] = "引用區" };
                var block = (await JsonOf(await Admin.PostAsJsonAsync($"{Base}/modules/{module}/blocks", new { label }))).GetProperty("id").GetInt64();
                var f = await JsonOf(await Admin.PostAsJsonAsync($"{Base}/modules/{module}/fields", new { blockId = block, type = "reference", label, config }));
                (id, field) = (f.GetProperty("id").GetInt64(), f.GetProperty("key").GetString()!);
            }
            await Activate(Admin, module);
            var title = await TitleKey(Admin, module);
            if (!detail) return (await CreateAsync(module, new() { [title] = "引用", [field] = target }), module, id);
            await OkAsync(await PutRowsAsync(target, module, new { values = new Dictionary<string, object> { [title] = "人加的" } }));
            return ((await Rig.GetAsync(target)).GetProperty("details").GetProperty(module).EnumerateArray().Select(R.Id).Single(), module, id);
        }

        /// <summary>工令上的任務規則：onCreate 是自動建，manual 是人按「套用」才建。</summary>
        private protected async Task TaskRuleAsync(string on)
        {
            var (assignee, _, _) = await AddField(Admin, Wo, "user");
            await R.OkAsync(await Admin.PostAsJsonAsync($"{Base}/modules/{Wo}/task-rules", new
            {
                key = "t-check", name = new Dictionary<string, string> { ["zh-TW"] = "開單檢查" }, active = true, repeat = "once", trigger = new { on },
                tasks = new[] { new { code = "check", title = new Dictionary<string, string> { ["zh-TW"] = "確認圖面" }, assigneeFieldId = assignee, dueOffsetDays = 1 } }
            }));
        }

        private protected TaskItem RuleTask() => Db(db => db.Set<TaskItem>().AsNoTracking().Single(t => t.RecordId == _wo && t.RuleId != null));

        /// <summary>改掉存下的回收基準。</summary>
        private protected void Baseline(long record, Func<string, string> change) => Db(db =>
        {
            var o = db.Set<PlanOutput>().Single(x => x.OutputRecordId == record);
            (o.DetailIdsJson, o.MaxHistoryId) = (change(o.DetailIdsJson), Math.Max(o.MaxHistoryId, db.Set<RecordHistory>().Max(h => h.Id)));
            return db.SaveForTests();
        });

        /// <summary>上一版存的基準：只有明細 Id 的陣列，歷程基準在另一欄。</summary>
        private protected string OldBaseline(long record)
        {
            var (module, line) = record == _wo ? (Wo, WoMaterial) : (Pr, PrLine);
            return Db(db =>
            {
                var parent = db.Set<Field>().AsNoTracking().Where(f => db.Set<Module>().Any(m => m.Key == line && m.Id == f.ModuleId)).ToList().Single(f => f.Config.Relation == ReferenceRelation.Detail);
                var ids = db.Set<RecordIndex>().Where(i => i.FieldId == parent.Id && i.RefKey == record.ToString()).Select(i => i.RecordId).OrderBy(i => i).ToList();
                ids.Should().NotBeEmpty($"測試前提：{module} 有明細");
                return System.Text.Json.JsonSerializer.Serialize(ids);
            });
        }

        /// <summary>品項上加一個彙總：計算參照到這個品項的 <paramref name="module"/> 筆數。</summary>
        private protected async Task RollupOnItemAsync(string module, string label) =>
            await AddField(Admin, ItemModule, "rollup", new { rollup = new { sourceFieldId = FieldId((await KeysAsync(module))[label]), function = "count" } });

        /// <summary>把已刪除的記錄永久清除（保存期已過）。</summary>
        private protected async Task PurgeDeletedAsync(string module)
        {
            await OkAsync(await Admin.PutAsJsonAsync($"{Base}/modules/{module}/policies/record.deletedRetentionDays", new { value = 1 }));
            Db(db =>
            {
                foreach (var b in db.Set<RecordDeleteBatch>()) (b.DeletedUtc, b.PurgeDueUtc) = (b.DeletedUtc.AddYears(-2), null);
                return db.SaveForTests();
            });
            var runner = SchedulerTestKit.Runner(App, App.Time, App.Services.GetServices<IScheduledJob>().Where(j => j.Key == PurgeJob));
            await runner.EnsureJobsAsync(CancellationToken.None);
            await SchedulerTestKit.Update(App, PurgeJob, j => j.NextDueUtc = App.Time.GetUtcNow().UtcDateTime.AddMinutes(-1));
            await runner.TickAsync(CancellationToken.None);
            (await SchedulerTestKit.Row(App, PurgeJob)).LastStatus.Should().Be(ScheduledJobStatus.Succeeded);
        }

        private protected int Instance(string status) => Db(db =>
        {
            db.Add(new ApprovalInstance
            {
                RecordId = _pr, ModuleId = db.Set<Module>().Single(m => m.Key == Pr).Id, InitiatorUserId = Buyer, Status = status, SubmittedTime = App.Clock.Fixed!.Value,
                CompletedTime = App.Clock.Fixed, RowVersion = Guid.NewGuid().ToString(), OperationId = Guid.NewGuid().ToString(),
            });
            return db.SaveForTests();
        });

        private protected async Task TP34_TracedOrEntangled_IsKeptAsync(string path)
        {
            await SuggestedAsync(path switch
            {
                "wo-rollup" => () => RollupOnItemAsync(Wo, "品項"),
                "pr-line-rollup" => () => RollupOnItemAsync(PrLine, "品項"),
                _ when path.StartsWith("wo-rule-task", StringComparison.Ordinal) => () => TaskRuleAsync("onCreate"),
                _ => null,
            });
            long referrer = 0;
            switch (path)
            {
                case "wo-system-cleared": await DeleteRecordAsync(_order); break;
                case "wo-saved-then-system-cleared":
                    await SetAsync(Wo, _wo, ("工令數量", 5));
                    await DeleteRecordAsync(_order);
                    break;
                case "wo-manual-task":
                    await TaskRuleAsync("manual");
                    (await Admin.PostAsync($"{Base}/records/{_wo}/task-rules/t-check/apply", null)).IsSuccessStatusCode.Should().BeTrue();
                    Db(db => db.Set<TaskItem>().Count(t => t.RecordId == _wo && t.CreatedBy == null)).Should().Be(1, "測試前提：和自動建的一樣沒有建立者");
                    break;
                case "wo-rule-task-edited-then-reconciled" or "wo-rule-task-reconciled":
                    if (path != "wo-rule-task-reconciled") await OkAsync(await Admin.PatchAsJsonAsync($"{Base}/tasks/{RuleTask().Id}", new { title = "圖面換版了" }));
                    // 規則調和：系統蓋掉最後修改者，取消再恢復
                    Db(db => { var t = db.Set<TaskItem>().Single(x => x.RecordId == _wo); (t.ModifiedBy, t.ModifiedTime, t.Status) = (null, App.Clock.Fixed!.Value.AddMinutes(1), TaskItemStatus.Todo); return db.SaveForTests(); });
                    break;
                case "wo-rule-task-subtask":
                    Db(db => { db.Add(new TaskItem { Title = "子任務", ParentTaskId = db.Set<TaskItem>().Single(x => x.RecordId == _wo).Id, CreatedTime = App.Clock.Fixed!.Value }); return db.SaveForTests(); });
                    break;
                case "wo-old-baseline": Baseline(_wo, _ => OldBaseline(_wo)); break;
                case "wo-unreadable-baseline": Baseline(_wo, _ => "{\"v\":99}"); break;
                case "pr-old-baseline-referrer-purged":
                    var old = await ReferencedAsync(Pr, _pr);
                    await DeleteRecordAsync(old.Record);
                    await PurgeDeletedAsync(old.Module);
                    Baseline(_pr, _ => OldBaseline(_pr));   // 舊版清掉下游時什麼都沒記
                    break;
                case "pr-referrer-field-inactive" or "pr-referrer-field-inactive-saved" or "pr-referrer-field-inactive-purged" or "pr-referrer-deleted-field-inactive":
                    var inactive = await ReferencedAsync(Pr, _pr);
                    referrer = inactive.Record;
                    if (path == "pr-referrer-deleted-field-inactive") await DeleteRecordAsync(referrer);
                    await DeactivateFieldAsync(inactive.Field);
                    if (path is "pr-referrer-field-inactive" or "pr-referrer-deleted-field-inactive") break;
                    await PutAsync(referrer, await TitleKey(Admin, inactive.Module), "改了標題");
                    Db(db => db.Set<RecordIndex>().Any(i => i.RecordId == inactive.Record && i.FieldId == inactive.Field)).Should().BeFalse("測試前提：停用後存檔就沒有索引");
                    if (path != "pr-referrer-field-inactive-purged") break;
                    await DeleteRecordAsync(referrer);
                    await PurgeDeletedAsync(inactive.Module);
                    referrer = 0;
                    break;
                case "pr-referrer-deleted-field-purged" or "pr-referrer-deleted-block-purged" or "pr-referrer-deleted-module-purged":
                    var dropped = await ReferencedAsync(Pr, _pr, ownBlock: true);
                    await DeleteRecordAsync(dropped.Record);
                    if (path == "pr-referrer-deleted-module-purged") await OkAsync(await Admin.PostAsync($"{Base}/modules/{dropped.Module}/deactivate", null));
                    else await DeactivateFieldAsync(dropped.Field);
                    var block = Db(db => db.Set<Field>().Single(f => f.Id == dropped.Field).BlockId);
                    await DeleteDefinitionAsync(path switch
                    {
                        "pr-referrer-deleted-field-purged" => $"fields/{dropped.Field}", "pr-referrer-deleted-block-purged" => $"blocks/{block}", _ => $"modules/{dropped.Module}",
                    });
                    Db(db => db.Set<Field>().Any(f => f.Id == dropped.Field)).Should().BeFalse("測試前提：參照欄位已經刪掉");
                    break;
                case "wo-action":
                    // 記錄頁的手動動作（依物料表重算用料）：讓草稿也能按，並把用料改成固定 1
                    var qtyField = FieldId((await KeysAsync(WoMaterial))["應領量"]);
                    Db(db =>
                    {
                        var e = db.Set<ModuleEvent>().Single(x => x.Key == "prod-wo-materials-recalc");
                        var effect = e.Definition.Effects.Single();
                        e.Definition = e.Definition with
                        {
                            Trigger = e.Definition.Trigger with { FromStates = null },
                            Effects = [effect with { Set = [.. effect.Set!.Select(s => s.To != qtyField ? s : new EventSet(qtyField, null, null, System.Text.Json.JsonSerializer.SerializeToElement(1), false))] }],
                        };
                        return db.SaveForTests();
                    });
                    await OkAsync(await Admin.PostAsync($"{Base}/records/{_wo}/actions/prod-wo-materials-recalc", null));
                    (await LinesOfAsync(_wo, WoMaterial)).Single()["應領量"].GetDecimal().Should().Be(1, "測試前提：動作改到了用料");
                    break;
                case "wo-saved-unchanged": await SetAsync(Wo, _wo, ("工令數量", 5)); break;
                case "wo-field-purged": await FillClearPurgeAsync(); break;
                case "wo-block-purged": await FillClearPurgeAsync(wholeBlock: true); break;
                case "wo-detail-module-purged":
                    var (row, module, _) = await ReferencedAsync(Wo, _wo, detail: true);
                    await OkAsync(await PutRowsAsync(_wo, module, new { id = row, rowVersion = await RowVersionAsync(_wo, module, row), values = new { }, _delete = true }));
                    await OkAsync(await Admin.PostAsync($"{Base}/modules/{module}/deactivate", null));
                    await DeleteDefinitionAsync($"modules/{module}");
                    break;
                case "wo-attachment":
                    var (file, _, _) = await AddField(Admin, Wo, "attachment");
                    var content = new ByteArrayContent("x"u8.ToArray());
                    content.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
                    await OkAsync(await Admin.PostAsync($"{Base}/records/{_wo}/attachments/{file}", new MultipartFormDataContent { { content, "file", "a.txt" } }), HttpStatusCode.Created);
                    break;
                case "wo-fact":
                    Db(db => { db.Add(new EventFact { EventKey = "t", EffectCode = "t", SourceRecordId = _wo, TargetRecordId = _order, OperationId = "t", LocksSource = false }); return db.SaveForTests(); });
                    break;
                case "wo-amendment":
                    Db(db =>
                    {
                        db.Add(new RecordAmendment { RecordId = _wo, ModuleId = db.Set<Module>().Single(m => m.Key == Wo).Id, Seq = 1, OpenedUserId = Planner, ClosedUserId = Planner, ClosedTime = App.Clock.Fixed, SnapshotJson = "{}" });
                        return db.SaveForTests();
                    });
                    break;
                case "wo-trace-total":
                    var (by, qty) = ((await KeysAsync(Wo))["為訂單（參考）"], (await KeysAsync(Wo))["工令數量"]);
                    Db(db =>
                    {
                        var wo = db.Set<Module>().Single(m => m.Key == Wo).Id;
                        var target = db.Set<Module>().Single(m => m.Key == R.Order).Id;
                        db.Add(new TraceTotalSource
                        {
                            TargetFieldId = db.Set<Field>().First(f => f.ModuleId == target).Id, TargetModuleId = target, AppId = db.Set<App>().Single(a => a.Key == "production").Id, IntegrationCode = "t",
                            SourceModuleId = wo, StateModuleId = wo, TraceFieldId = FieldId(by), SumFieldId = FieldId(qty), CreatedUserId = Planner,
                        });
                        return db.SaveForTests();
                    });
                    break;
                case "pr-referrer-deleted": await DeleteRecordAsync((await ReferencedAsync(Pr, _pr)).Record); break;
                case "pr-line-referrer-deleted":
                    // 指到明細列的只有套件的追溯欄位（設計器不能建）：做一筆已刪除、從這一列轉出的採購明細
                    var line = (await LinesOfAsync(_pr, PrLine))[0]["id"].GetInt64();
                    var source = FieldId((await KeysAsync(PoLine))["來源請購明細"]);
                    var deleted = await BuyAsync("已刪除的下游");
                    await DeleteRecordAsync(deleted);
                    Db(db =>
                    {
                        db.Add(new RecordIndex { RecordId = deleted, FieldId = source, RefKey = line.ToString() });
                        return db.SaveForTests();
                    });
                    break;
                case "pr-referrer-purged":
                    var gone = await ReferencedAsync(Pr, _pr);
                    await DeleteRecordAsync(gone.Record);
                    await PurgeDeletedAsync(gone.Module);
                    Db(db => db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Any(r => r.Id == gone.Record)).Should().BeFalse("測試前提：已經永久清除");
                    break;
                case "pr-approval-approved": Instance("approved"); break;
                case "pr-approval-rejected": Instance("rejected"); break;
                case "pr-approval-withdrawn": Instance("withdrawn"); break;
                case "pr-approval-cancelled": Instance("cancelled"); break;
            }

            var (kept, other) = path.StartsWith("wo-", StringComparison.Ordinal) ? (_wo, _pr) : (_pr, _wo);
            var title = (await AllAsync(kept == _wo ? Wo : Pr)).Single(r => r["id"].GetInt64() == kept)[kept == _wo ? "工令號" : "請購單號"].GetString();
            string? Values(long id) => Db(db => db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Where(r => r.Id == id).Select(r => r.ValuesJson + r.RowVersion).SingleOrDefault());
            var before = Values(referrer);
            (await ConfirmKeyAsync()).Message.Should().Contain("1 張").And.NotContain(title, "確認清單就不列它");
            var run = await MrpAsync(acknowledge: "plan:prod-mrp:1-999999");
            Values(referrer).Should().Be(before, "指著它的記錄沒有被改到");

            (await AliveAsync(kept)).Should().BeTrue($"{path} 要保留");
            (await AliveAsync(other)).Should().BeFalse("沒人碰過的照樣回收重建");
            run.Int("回收張數").Should().Be(1);
            if (path.EndsWith("system-cleared", StringComparison.Ordinal)) run.Rows[_leg].Demand.Should().Be(10m, "訂單沒了，保留的工令照樣要用料");
            else if (kept == _wo) run.Rows[_product].OpenWo.Should().Be(5m, "保留的算進供給");
            else run.Rows[_leg].OpenPr.Should().Be(10m, "保留的算進供給");
        }
    }

    /// <summary>保留：改過、存過、定義被清掉、有事實或變更，或被別的記錄彙總。</summary>
    [Trait("Category", "Postgres")]
    public sealed class EvidenceTouched : EvidenceCases
    {
        /// <summary>保留：有人碰過，或刪了會動到別的記錄，或證據被清掉。另一張沒人碰過的照樣回收。確認前（不列進清單）與實際刪除用同一個判斷。</summary>
        [Theory]
        [InlineData("wo-action")]
        [InlineData("wo-saved-unchanged")]
        [InlineData("wo-field-purged")]
        [InlineData("wo-block-purged")]
        [InlineData("wo-detail-module-purged")]
        [InlineData("wo-attachment")]
        [InlineData("wo-fact")]
        [InlineData("wo-amendment")]
        [InlineData("wo-rollup")]
        [InlineData("wo-trace-total")]
        [InlineData("pr-line-rollup")]
        public Task TP34_TracedOrEntangled_IsKept(string path) => TP34_TracedOrEntangled_IsKeptAsync(path);   // T-P34、D-115
    }

    /// <summary>保留：有（過）別的記錄指著它，含停用的參照欄位與已經清掉的下游；還原過的也算。</summary>
    [Trait("Category", "Postgres")]
    public sealed class EvidenceReferrer : EvidenceCases
    {
        /// <summary>保留：有人碰過，或刪了會動到別的記錄，或證據被清掉。另一張沒人碰過的照樣回收。確認前（不列進清單）與實際刪除用同一個判斷。</summary>
        [Theory]
        [InlineData("pr-referrer-deleted")]
        [InlineData("pr-line-referrer-deleted")]
        [InlineData("pr-referrer-purged")]
        // 指著它的參照欄位停用、停用後存過檔（索引沒了）、連同記錄、欄位、區塊、模組刪掉
        [InlineData("pr-referrer-field-inactive")]
        [InlineData("pr-referrer-field-inactive-saved")]
        [InlineData("pr-referrer-deleted-field-inactive")]
        [InlineData("pr-referrer-deleted-field-purged")]
        [InlineData("pr-referrer-deleted-block-purged")]
        [InlineData("pr-referrer-deleted-module-purged")]
        [InlineData("pr-referrer-field-inactive-purged")]
        public Task TP34_TracedOrEntangled_IsKept(string path) => TP34_TracedOrEntangled_IsKeptAsync(path);   // T-P34、D-115

        /// <summary>回收後從「已刪除的記錄」還原：還原就是有人碰過。</summary>
        [Fact]
        public async Task TP34_Restored_IsKept()   // T-P34、D-112
        {
            await SuggestedAsync();
            await ConfirmedMrpAsync();
            await DeleteRecordAsync((await AllAsync(Wo)).Single()["id"].GetInt64());
            var batch = Db(db => db.Set<RecordDeleteBatch>().Single(b => b.RootRecordId == _wo));
            await OkAsync(await Admin.PostAsJsonAsync($"{Base}/deleted-batches/{batch.Id}/restore", new { rowVersion = batch.RowVersion }));

            await ConfirmedMrpAsync();
            (await AliveAsync(_wo)).Should().BeTrue();
        }
    }

    /// <summary>保留：送過簽核、系統改到它、舊版或讀不懂的基準。</summary>
    [Trait("Category", "Postgres")]
    public sealed class EvidenceSystem : EvidenceCases
    {
        /// <summary>保留：有人碰過，或刪了會動到別的記錄，或證據被清掉。另一張沒人碰過的照樣回收。確認前（不列進清單）與實際刪除用同一個判斷。</summary>
        [Theory]
        [InlineData("pr-approval-approved")]
        [InlineData("pr-approval-rejected")]
        [InlineData("pr-approval-withdrawn")]
        [InlineData("pr-approval-cancelled")]
        // 系統自己改到它也保留；人先動過、系統再改，一樣保留（不看是誰改的）
        [InlineData("wo-system-cleared")]
        [InlineData("wo-saved-then-system-cleared")]
        // 舊版存的基準證明不了之後發生過什麼，證據已經被舊版清掉的也一樣
        [InlineData("wo-old-baseline")]
        [InlineData("pr-old-baseline-referrer-purged")]
        [InlineData("wo-unreadable-baseline")]
        public Task TP34_TracedOrEntangled_IsKept(string path) => TP34_TracedOrEntangled_IsKeptAsync(path);   // T-P34、D-115

        /// <summary>改過的證據被清掉之後，系統又清空了同一張的參照：清空的歷程不能替前面的修改背書。</summary>
        [Fact]
        public async Task TP34_PurgedThenCleared_IsKept()   // T-P34、D-115
        {
            await SuggestedAsync();
            await FillClearPurgeAsync();
            await DeleteRecordAsync(_order);
            (await WoOfAsync(_product))!.Should().NotContainKey("為訂單（參考）");

            (await ConfirmedMrpAsync()).Int("回收張數").Should().Be(1, "只有請購單");
            (await AliveAsync(_wo)).Should().BeTrue();
        }

        /// <summary>真的走一次送簽、撤回：沒有留下任何欄位歷程，簽核實例就是有人碰過的證據。</summary>
        [Fact]
        public async Task TP34_SubmittedThenWithdrawn_IsKept()   // T-P34
        {
            await SuggestedAsync();
            var workflow = System.Text.Json.Nodes.JsonNode.Parse((await JsonOf(await Admin.GetAsync($"{Base}/modules/{Pr}/workflow"))).GetRawText())!.AsObject();
            var sent = long.Parse((await Rig.OptionAsync(Pr, "狀態", "已送出"))[4..]);
            await R.OkAsync(await Admin.PostAsJsonAsync($"{Base}/approval-flows?module={Pr}", new
            {
                key = "t-pr", name = new Dictionary<string, string> { ["zh-TW"] = "請購簽核" }, toOptionId = sent, priority = 1, active = true,
                definition = new
                {
                    shape = "sequence",
                    stages = new[] { new { code = "lead", name = new Dictionary<string, string> { ["zh-TW"] = "主管" }, approvers = new { source = "users", userIds = new[] { Manager } }, mode = "any", editableFields = Array.Empty<long>(), onEmpty = "fallback" } },
                },
            }));
            // 不可編輯的狀態都算簽核鎖定；取消不必簽核，所以「已取消」要可編輯
            var cancelled = long.Parse((await Rig.OptionAsync(Pr, "狀態", "已取消"))[4..]);
            workflow["states"]!.AsArray().Single(s => s!["optionId"]!.GetValue<long>() == cancelled)!["editable"] = true;
            foreach (var t in workflow["transitions"]!.AsArray().Where(t => t!["to"]!.GetValue<long>() == sent)) t!["approval"] = System.Text.Json.Nodes.JsonNode.Parse("""{ "required": true, "noMatch": "block" }""");
            await OkAsync(await Admin.PutAsJsonAsync($"{Base}/modules/{Pr}/workflow", workflow));
            var submitted = await R.OkAsync(await Admin.PostAsJsonAsync($"{Base}/records/{_pr}/approval/submit",
                new { to = sent, recordRowVersion = (await Rig.GetAsync(_pr)).GetProperty("rowVersion").GetString(), comment = "急件" }));
            var instance = submitted.GetProperty("instanceId").GetInt64();
            var version = Db(db => db.Set<ApprovalInstance>().Single(i => i.Id == instance).RowVersion);
            await OkAsync(await Admin.PostAsJsonAsync($"{Base}/approval-instances/{instance}/withdraw", new { rowVersion = version, instanceRowVersion = version, comment = "先等等" }));
            Db(db => db.Set<ApprovalInstance>().Single(i => i.Id == instance).Status).Should().Be("withdrawn");

            (await ConfirmedMrpAsync()).Int("回收張數").Should().Be(1, "只有工令");
            (await AliveAsync(_pr)).Should().BeTrue();
        }

        /// <summary>產出之後多了任何一筆歷程都保留，不看來由：系統重算、清空參照也一樣（D-115）。拿掉那一筆又和產出時完全一樣，就可以回收。</summary>
        [Fact]
        public async Task TP34_AnyNewHistory_IsKept()   // T-P34、D-115
        {
            var all = typeof(HistoryCauses).GetFields().Where(f => f.IsLiteral).Select(f => (string?)f.GetRawConstantValue()).Append(null).ToList();
            all.Should().HaveCountGreaterThan(3);
            await SuggestedAsync();
            foreach (var cause in all)
            {
                var row = Db(db =>
                {
                    var h = new RecordHistory { RecordId = _wo, Operation = RecordHistoryOperation.Update, NewValue = "1", ChangedTime = App.Clock.Fixed!.Value, Cause = cause };
                    db.Add(h);
                    db.SaveForTests();
                    return h.Id;
                });
                (await ConfirmKeyAsync()).Message.Should().Contain("1 張", $"來由 {cause ?? "（無）"}");
                Db(db => { db.Remove(db.Set<RecordHistory>().Single(h => h.Id == row)); return db.SaveForTests(); });
                (await ConfirmKeyAsync()).Message.Should().Contain("2 張", "對照組：和產出時一樣");
            }
        }
    }

    /// <summary>任務有變化的保留；沒有任何變化的照樣回收，失敗時整次回滾。</summary>
    [Trait("Category", "Postgres")]
    public sealed class EvidenceTask : EvidenceCases
    {
        /// <summary>保留：有人碰過，或刪了會動到別的記錄，或證據被清掉。另一張沒人碰過的照樣回收。確認前（不列進清單）與實際刪除用同一個判斷。</summary>
        [Theory]
        // 任務：手動套用範本（和自動建的長得一樣）；人改過規則的任務、系統之後又調和過
        [InlineData("wo-manual-task")]
        [InlineData("wo-rule-task-edited-then-reconciled")]
        [InlineData("wo-rule-task-reconciled")]
        [InlineData("wo-rule-task-subtask")]
        public Task TP34_TracedOrEntangled_IsKept(string path) => TP34_TracedOrEntangled_IsKeptAsync(path);   // T-P34、D-115

        /// <summary>刪了兩張舊草稿、也開好新工令之後請購單開不出來：整次回滾，舊草稿原封不動；排除原因後照樣回收得掉。</summary>
        [Fact]
        public async Task TP34_ProduceFails_RollsBackRecycling()   // T-P34
        {
            await SuggestedAsync();
            List<string> Drafts() => Db(db => db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().AsNoTracking().Where(r => r.Id == _wo || r.Id == _pr).OrderBy(r => r.Id)
                .Select(r => r.RowVersion + r.DeleteFlag + r.ValuesJson).ToList());
            (int, int, int) Counts() => Db(db => (db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Count(), db.Set<PlanOutput>().Count(), db.Set<RecordDeleteBatch>().Count()));
            var (drafts, counts) = (Drafts(), Counts());
            var (required, _, _) = await AddField(Admin, Pr, "text", new { required = true });
            var key = (await ConfirmKeyAsync()).Key;

            var failed = await PostMrpAsync(acknowledge: key);
            failed.IsSuccessStatusCode.Should().BeFalse("測試前提：請購單多了必填欄位，系統開不出來");
            ((int)failed.StatusCode).Should().BeLessThan(500);
            Drafts().Should().Equal(drafts);
            Counts().Should().Be(counts, "沒有留下新工令、執行紀錄或刪除批次");

            await DeactivateFieldAsync(required);
            (await ConfirmedMrpAsync()).Int("回收張數").Should().Be(2);
            (await AliveAsync(_wo) || await AliveAsync(_pr)).Should().BeFalse();
        }

        /// <summary>沒人碰過的草稿隔天重跑照樣收得掉：到期提醒在任務上蓋的戳記不是對任務的處理。連跑三天都只留最新的一批。</summary>
        [Fact]
        public async Task TP34_NextDays_AreRecycled()   // T-P34
        {
            await SuggestedAsync(() => TaskRuleAsync("onCreate"));
            RuleTask().Id.Should().BePositive();
            foreach (var day in new[] { 6, 7, 8 })
            {
                App.Clock.Fixed = new DateTime(2027, 1, day, 9, 0, 0);
                Db(db =>
                {
                    foreach (var t in db.Set<TaskItem>().Where(t => t.RuleId != null)) (t.LastDueSoonNotified, t.LastOverdueNotified) = (new DateOnly(2027, 1, day), new DateOnly(2027, 1, day));
                    return db.SaveForTests();
                });
                (await ConfirmedMrpAsync()).Int("回收張數").Should().Be(2);
                ((await ListAsync(Wo)).Count, (await ListAsync(Pr)).Count).Should().Be((1, 1));
            }
            (await AliveAsync(_wo) || await AliveAsync(_pr)).Should().BeFalse();
        }

        /// <summary>可回收：只讀的動作、刪乾淨又沒動到單據的任務、管理員對定義的改動、只影響自己的彙總，都不算有人碰過。</summary>
        [Theory]
        [InlineData("read-export")]
        [InlineData("copied")]
        [InlineData("task-deleted")]
        [InlineData("field-added")]
        [InlineData("empty-field-purged")]
        [InlineData("own-rollup")]
        public async Task TP34_NoHumanTrace_IsRecycled(string path)   // T-P34、D-115
        {
            await SuggestedAsync(path != "own-rollup" ? null : async () =>
                await AddField(Admin, Pr, "rollup", new { rollup = new { sourceFieldId = FieldId((await KeysAsync(PrLine))["請購單"]), function = "count" } }));
            switch (path)
            {
                case "read-export":
                    foreach (var url in new[] { $"records/{_wo}", $"records/{_wo}/history", $"modules/{Wo}/export?format=csv", $"records/{_wo}/print/mes-wo-sheet", $"records/{_pr}" }) await OkAsync(await Admin.GetAsync($"{Base}/{url}"));
                    break;
                case "copied":
                    Db(db => { db.Set<Module>().Single(m => m.Key == Wo).Copy = new DynamicModules.Domain.ValueObjects.ModuleCopy(true, []); return db.SaveForTests(); });
                    var copy = await Admin.PostAsync($"{Base}/records/{_wo}/copy", null);
                    copy.IsSuccessStatusCode.Should().BeTrue(await copy.Content.ReadAsStringAsync());
                    break;
                case "task-deleted":
                    var task = await Admin.PostAsJsonAsync($"{Base}/records/{_wo}/tasks", new { title = "先問供應商" });
                    await OkAsync(await Admin.DeleteAsync($"{Base}/tasks/{R.Id(await JsonOf(task))}"));
                    break;
                case "field-added": await AddField(Admin, Wo, "text"); break;
                case "empty-field-purged":
                    var (id, _, _) = await AddField(Admin, Wo, "text");
                    await DeactivateFieldAsync(id);
                    await DeleteDefinitionAsync($"fields/{id}");
                    break;
            }

            (await ConfirmedMrpAsync()).Int("回收張數").Should().Be(2);
            (await AliveAsync(_wo) || await AliveAsync(_pr)).Should().BeFalse();
        }
    }
}
