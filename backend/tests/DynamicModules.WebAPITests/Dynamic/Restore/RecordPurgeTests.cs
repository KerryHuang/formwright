using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AttachmentService;
using DynamicModules.Application.Dynamic.OpsService.Scheduling;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.WebAPITests.Dynamic.PeriodLocks;
using DynamicModules.WebAPITests.Ops;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;

namespace DynamicModules.WebAPITests.Dynamic.Restore;

/// <summary>到期永久清除（階段 5 設計 §8.4，排程工作 record.purgedeleted）。</summary>
[Trait("Category", "Postgres")]
public class RecordPurgeTests : IDisposable
{
    private const string Job = "record.purgedeleted";
    private readonly TestApp _app = new();
    private readonly RestoreRig _rig;

    public RecordPurgeTests() => _rig = new RestoreRig(_app);

    public void Dispose() => _app.Dispose();

    private static async Task<ScheduledJob> PurgeAsync(TestApp app)
    {
        var runner = SchedulerTestKit.Runner(app, app.Time, app.Services.GetServices<IScheduledJob>().Where(j => j.Key == Job));
        await runner.EnsureJobsAsync(CancellationToken.None);
        await SchedulerTestKit.Update(app, Job, j => j.NextDueUtc = app.Time.GetUtcNow().UtcDateTime.AddMinutes(-1));
        await runner.TickAsync(CancellationToken.None);
        return await SchedulerTestKit.Row(app, Job);
    }

    /// <summary>失敗時印出後端錯誤：工作只記「部分失敗」，原因（例外）在 log。</summary>
    private async Task PurgeOkAsync() =>
        (await PurgeAsync(_app)).LastStatus.Should().Be(ScheduledJobStatus.Succeeded, "{0}", ServerErrors(_app));

    private Task RetentionAsync(string moduleKey, int days) =>
        _rig.PutOkAsync($"{Base}/modules/{moduleKey}/policies/record.deletedRetentionDays", new { value = days });

    private bool Exists(long id) => _rig.Query(db => db.Set<Record>().Any(r => r.Id == id));

    private bool BatchExists(long id) => _rig.Query(db => db.Set<RecordDeleteBatch>().Any(b => b.Id == id));

    /// <summary>T-V29a：到期的整批硬刪（連同所有附屬資料與附件檔）；沒到期、已還原、別的模組、migration 前軟刪的一筆都不少。</summary>
    [Fact]
    public async Task T_V29a_只清到期的批次_附屬資料一起清_稽核只記筆數()
    {
        var docs = new PeriodLockRig(_app);
        var d = await docs.SetupAsync();
        var other = await _rig.ModuleAsync();
        await _rig.OpenAsync(other);
        await RetentionAsync(d.Key, 1);
        var due = await docs.DocAsync(d, "2020-01-05", null, 1, 2);
        var kept = await docs.DocAsync(d, "2020-01-06", null, 3);
        var restored = await docs.DocAsync(d, "2020-01-07", null, 4);
        var elsewhere = await _rig.AddAsync(other, "別的模組");
        var legacy = await _rig.AddAsync(other, "以前刪的");
        _rig.Change(db => db.Set<Record>().Single(r => r.Id == legacy).DeleteFlag = true);
        var (file, taskId) = await AttachEverythingAsync(due);
        var (keptFile, keptTask) = await AttachEverythingAsync(kept);
        await _rig.DeleteAsync(due);
        await _rig.DeleteAsync(restored);
        await _rig.DeleteAsync(elsewhere);
        var (dueBatch, restoredBatch) = (_rig.Batch(due), _rig.Batch(restored));
        await _rig.RestoreOkAsync(restored);
        var dueIds = _rig.Members(dueBatch.Id).Select(m => m.Id).ToList();
        dueIds.Should().HaveCount(3);
        _app.Time.Advance(TimeSpan.FromDays(2));
        await _rig.DeleteAsync(kept);
        var keptRows = Rows(kept, keptTask);
        var others = _rig.Query(db => db.Set<Record>().Count(r => !dueIds.Contains(r.Id)));

        await PurgeOkAsync();

        Rows(due, taskId).Values.Should().OnlyContain(n => n == 0, string.Join("、", Rows(due, taskId)));
        _rig.Query(db => db.Set<Record>().Count(r => dueIds.Contains(r.Id))).Should().Be(0);
        _rig.Query(db => db.Set<RecordHistory>().Count(h => dueIds.Contains(h.RecordId)) + db.Set<RecordIndex>().Count(i => dueIds.Contains(i.RecordId))).Should().Be(0);
        BatchExists(dueBatch.Id).Should().BeFalse();
        Stored(file).Should().BeFalse("附件檔在提交後刪掉");

        Rows(kept, keptTask).Should().Equal(keptRows, "還沒到期");
        Stored(keptFile).Should().BeTrue();
        _rig.Query(db => db.Set<Record>().Count(r => !dueIds.Contains(r.Id))).Should().Be(others);
        BatchExists(_rig.Batch(kept).Id).Should().BeTrue();
        BatchExists(restoredBatch.Id).Should().BeFalse("已還原、過了保留期只刪批次列");
        (await docs.GetAsync(restored)).GetProperty("details").GetProperty(d.Line).GetArrayLength().Should().Be(1);
        BatchExists(_rig.Batch(elsewhere).Id).Should().BeTrue();
        Exists(legacy).Should().BeTrue("以前刪的沒有批次、沒有到期日");

        var audit = _rig.Query(db => db.Set<AuditLogEntry>().AsNoTracking().Where(a => a.Action == "ops.retention.purge" && a.TargetId == Job).ToList());
        var summary = JsonNode.Parse(audit.Should().ContainSingle(a => a.SummaryJson!.Contains("\"records\":3")).Subject.SummaryJson!)!;
        summary["deleted"]!["records"]!.GetValue<int>().Should().Be(3);
        audit.Should().OnlyContain(a => a.TargetLabel == null);

        // 重跑沒有東西可清，也不再寫稽核
        await PurgeOkAsync();
        _rig.Query(db => db.Set<AuditLogEntry>().Count(a => a.Action == "ops.retention.purge" && a.TargetId == Job)).Should().Be(audit.Count);
        // 已清除的批次回應和不存在的編號相同
        (await _rig.RestoreAsync(dueBatch)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>間隔政策的單位是小時：下次預定時間要照單位換算。</summary>
    [Fact]
    public async Task T_V29a_間隔照政策的單位換算()
    {
        var row = await PurgeAsync(_app);
        (row.NextDueUtc - _app.Time.GetUtcNow().UtcDateTime).Should().BeCloseTo(TimeSpan.FromHours(24), TimeSpan.FromMilliseconds(1), "PostgreSQL 只存到微秒");
    }

    /// <summary>一批失敗不擋其他批，工作記「部分失敗」；下一輪可以重跑。</summary>
    [Fact]
    public async Task T_V29a_一批失敗不擋其他_下次再清()
    {
        var failing = new FailOnce();
        using var app = new TestApp { ExtraServices = failing.Install };
        var rig = new RestoreRig(app);
        var m = await rig.ModuleAsync();
        await rig.OpenAsync(m);
        var ids = new[] { await rig.AddAsync(m, "一"), await rig.AddAsync(m, "二"), await rig.AddAsync(m, "三") };
        foreach (var id in ids) await rig.DeleteAsync(id);
        failing.RecordId = ids[1];
        app.Time.Advance(TimeSpan.FromDays(31));

        (await PurgeAsync(app)).LastStatus.Should().Be(ScheduledJobStatus.PartiallyFailed);

        rig.Query(db => db.Set<Record>().Where(r => ids.Contains(r.Id)).Select(r => r.Id).ToList()).Should().Equal(ids[1]);
        rig.Batch(ids[1]).Should().NotBeNull();
        failing.RecordId = 0;
        (await PurgeAsync(app)).LastStatus.Should().Be(ScheduledJobStatus.Succeeded);
        rig.Query(db => db.Set<Record>().Count(r => ids.Contains(r.Id)) + db.Set<RecordDeleteBatch>().Count(b => ids.Contains(b.RootRecordId))).Should().Be(0);
    }

    /// <summary>T-V29d：沖銷時系統刪的一樣到期清除。T-V29j：事實的另一端還在就保留事實，來源仍已記帳、不會重建；來源到期時一起清。</summary>
    [Fact]
    public async Task T_V29j_外部來源的事實保留到來源也清除()
    {
        var p = await _rig.PostingAsync();
        var doc = await _rig.AddAsync(p.Doc, "單");
        await _rig.SetAsync(doc, (p.Status, $"opt_{p.Done}"));
        var invoice = _rig.Single(p.Invoice);
        await _rig.DeleteAsync(invoice);
        var audits = AuditSnapshot();
        _app.Time.Advance(TimeSpan.FromDays(31));
        await PurgeOkAsync();

        Exists(invoice).Should().BeFalse();
        int Facts() => _rig.Query(db => db.Set<EventFact>().Count(f => f.SourceRecordId == doc || f.TargetRecordId == invoice));
        Facts().Should().Be(1);
        (await _rig.TrySetAsync(doc, (p.Doc.Title, "改名"))).StatusCode.Should().Be(HttpStatusCode.Conflict, "來源仍是已記帳");
        await _rig.SetAsync(doc, (p.Status, $"opt_{p.Draft}"));
        await _rig.SetAsync(doc, (p.Status, $"opt_{p.Done}"));
        (await _rig.CountAsync(p.Invoice)).Should().Be(0, "同一事件不會重建");
        await _rig.SetAsync(doc, (p.Status, $"opt_{p.Void}"));
        (await _rig.CountAsync(p.Invoice)).Should().Be(0);
        await _rig.GetAsync(doc);
        AuditSnapshot().Take(audits.Count).Should().Equal(audits, "既有稽核列一字不改");

        // 來源有事實，畫面上刪不掉；直接放進一個到期的批次
        _rig.Change(db =>
        {
            var record = db.Set<Record>().Single(r => r.Id == doc);
            var batch = new RecordDeleteBatch { RootRecordId = doc, ModuleId = record.ModuleId, DeletedUserId = "admin", DeletedUtc = _app.Time.GetUtcNow().UtcDateTime.AddDays(-31), MemberCount = 1 };
            batch.TouchRowVersion();
            db.Add(batch);
            db.SaveChanges();
            (record.DeleteFlag, record.DeleteBatchId) = (true, batch.Id);
        });
        await PurgeOkAsync();
        Exists(doc).Should().BeFalse();
        Facts().Should().Be(0);
    }

    [Fact]
    public async Task T_V29d_沖銷刪掉的單據到期照清()
    {
        var p = await _rig.PostingAsync();
        var doc = await _rig.AddAsync(p.Doc, "單");
        await _rig.SetAsync(doc, (p.Status, $"opt_{p.Done}"));
        var invoice = _rig.Single(p.Invoice);
        await _rig.SetAsync(doc, (p.Status, $"opt_{p.Void}"));
        _app.Time.Advance(TimeSpan.FromDays(31));

        await PurgeOkAsync();

        Exists(invoice).Should().BeFalse();
        Exists(doc).Should().BeTrue();
        _rig.Query(db => db.Set<RecordDeleteBatch>().Any(b => b.RootRecordId == invoice)).Should().BeFalse();
    }

    /// <summary>T-V29m：A 到期時記錄已屬於 B，不動 B；B 仍可還原。</summary>
    [Fact]
    public async Task T_V29m_前一批到期不動後一批()
    {
        var m = await _rig.ModuleAsync();
        await _rig.OpenAsync(m);
        var id = await _rig.AddAsync(m, "甲");
        await _rig.DeleteAsync(id);
        var a = _rig.Batch(id);
        await _rig.RestoreOkAsync(id);
        _app.Time.Advance(TimeSpan.FromDays(20));
        await _rig.DeleteAsync(id);
        _app.Time.Advance(TimeSpan.FromDays(15));

        await PurgeOkAsync();

        BatchExists(a.Id).Should().BeFalse();
        await _rig.RestoreOkAsync(id);
    }

    /// <summary>T-V29m：還原與清除同時進行，只有一個成功，不會出現還原了一半的資料。</summary>
    [Fact]
    public async Task T_V29m_還原與清除同時進行只有一個成功()
    {
        using var app = new FileDatabaseApp();
        var rig = new RestoreRig(app);
        var docs = new PeriodLockRig(app);
        var d = await docs.SetupAsync();
        for (var round = 0; round < 4; round++)
        {
            var id = await docs.DocAsync(d, "2020-01-05", null, 1, 2);
            await rig.DeleteAsync(id);
            var batch = rig.Batch(id);
            // 只有清除端看得到到期：還原端照保留 30 天放行，兩邊才真的搶同一批
            rig.Change(db => db.Set<RecordDeleteBatch>().Single(b => b.Id == batch.Id).DeletedUtc = app.Time.GetUtcNow().UtcDateTime.AddDays(-30).AddMilliseconds(1));
            var restore = rig.RestoreAsync(batch);
            app.Time.Advance(TimeSpan.FromMilliseconds(2));
            var purge = PurgeAsync(app);
            await Task.WhenAll(restore, purge);

            var left = rig.Query(db => db.Set<Record>().AsNoTracking().Where(r => r.Id >= id && r.Id <= id + 2).ToList());
            if ((await restore).IsSuccessStatusCode) left.Should().HaveCount(3).And.OnlyContain(r => !r.DeleteFlag && r.DeleteBatchId == null);
            else left.Should().Match<List<Record>>(rows => rows.Count == 0 || rows.Count == 3 && rows.All(r => r.DeleteFlag && r.DeleteBatchId == batch.Id));
        }
    }

    /// <summary>T-V29n：清除成員以批次為準（刪除規則後來改了照清）；以前移除的明細與它的子表一起清，別批的明細不動；批次外的參照不擋。</summary>
    [Fact]
    public async Task T_V29n_成員以批次為準_移除過的明細與子表一起清()
    {
        var (header, line, sub, child, outside) = (await _rig.ModuleAsync(), await _rig.ModuleAsync(), await _rig.ModuleAsync(), await _rig.ModuleAsync(), await _rig.ModuleAsync());
        var ofHeader = await _rig.RefAsync(line, header, detail: true);
        // 子表（明細的明細）只有套件建得出來，設計器不能設，這裡直接改設定
        var ofLine = await _rig.RefAsync(sub, outside);
        _rig.Change(db =>
        {
            var f = db.Set<Field>().Single(x => x.Id == ofLine.Id);
            f.Config = f.Config with { RefTarget = f.Config.RefTarget! with { Key = line.Key }, Relation = ReferenceRelation.Detail, OnDelete = null };
        });
        var cascade = await _rig.RefAsync(child, header, "cascade");
        await _rig.OpenAsync(sub, line, header, child, outside);
        var id = await _rig.AddAsync(header, "單");
        var c = await _rig.AddAsync(child, "連帶", (cascade.Key, id));
        await _rig.DeleteAsync(id);
        _rig.Change(db =>
        {
            var f = db.Set<Field>().Single(x => x.Id == cascade.Id);
            f.Config = f.Config with { OnDelete = ReferenceOnDelete.Restrict };
        });
        // 編輯時移除過的明細與子表列沒有批次；重建索引只算沒刪的，所以它們也沒有索引列
        var removed = Insert(line, ofHeader.Key, id, null);
        var removedSub = Insert(sub, ofLine.Key, removed, null);
        var foreign = Insert(line, ofHeader.Key, id, 987654);
        var unrelated = Insert(line, ofHeader.Key, id + 1000000, null);
        var pointer = await _rig.AddAsync(outside, "外面");
        _rig.Change(db => db.Set<Record>().Single(r => r.Id == pointer).ValuesJson = $$"""{"x":{{id}}}""");
        _app.Time.Advance(TimeSpan.FromDays(31));

        await PurgeOkAsync();

        foreach (var gone in new[] { id, c, removed, removedSub }) Exists(gone).Should().BeFalse();
        foreach (var stays in new[] { foreign, unrelated, pointer }) Exists(stays).Should().BeTrue();
        _rig.Query(db => db.Set<Record>().Single(r => r.Id == pointer).ValuesJson).Should().Contain(id.ToString());
    }

    /// <summary>T-V29o：根記錄的模組被刪除後，別的模組的連帶成員照原本的到期日清掉（模組覆寫比全系統短、長各一）。</summary>
    [Theory]
    [InlineData(5)]
    [InlineData(60)]
    public async Task T_V29o_根模組被刪除後照原本的到期日清(int days)
    {
        var (parent, child) = (await _rig.ModuleAsync(), await _rig.ModuleAsync());
        var by = await _rig.RefAsync(child, parent, "cascade");
        await _rig.OpenAsync(parent, child);
        await RetentionAsync(parent.Key, days);
        var p = await _rig.AddAsync(parent, "主");
        var c = await _rig.AddAsync(child, "子", (by.Key, p));
        await _rig.DeleteAsync(p);
        var batch = _rig.Batch(p);
        // 還有參照欄位指著它的模組刪不掉：先拿掉欄位（連帶成員的記錄還在）
        await _rig.PutOkAsync($"{Base}/fields/{by.Id}/status", new { status = "inactive" });
        await DeleteDefinitionAsync($"fields/{by.Id}");
        await _rig.PostOkAsync($"{Base}/modules/{parent.Key}/deactivate", new { });
        await DeleteDefinitionAsync($"modules/{parent.Key}");
        _rig.Query(db => db.Set<RecordDeleteBatch>().Single(b => b.Id == batch.Id).PurgeDueUtc).Should().BeCloseTo(batch.DeletedUtc.AddDays(days), TimeSpan.FromSeconds(1));

        _app.Time.Advance(TimeSpan.FromDays(days - 1));
        await PurgeOkAsync();
        Exists(c).Should().BeTrue();
        _app.Time.Advance(TimeSpan.FromDays(2));
        await PurgeOkAsync();
        Exists(c).Should().BeFalse();
        BatchExists(batch.Id).Should().BeFalse();
    }

    private async Task DeleteDefinitionAsync(string path)
    {
        var check = await GetOkAsync(_app, _rig.Admin, $"{Base}/{path}/delete-check");
        var res = await _rig.Admin.DeleteAsync($"{Base}/{path}?purged={check.GetProperty("purge").GetProperty("records").GetInt32()}");
        res.IsSuccessStatusCode.Should().BeTrue(await res.Content.ReadAsStringAsync() + check);
    }

    /// <summary>直接放一筆已軟刪的記錄（沒有索引）。</summary>
    private long Insert(RestoreRig.Mod m, string parentKey, long parent, long? batchId)
    {
        long id = 0;
        _rig.Change(db =>
        {
            var row = new Record
            {
                ModuleId = db.Set<Module>().Single(x => x.Key == m.Key).Id, ValuesJson = $$"""{"{{parentKey}}":{{parent}}}""", DeleteFlag = true,
                DeleteBatchId = batchId, RowVersion = Guid.NewGuid().ToString()
            };
            db.Add(row);
            db.SaveChanges();
            id = row.Id;
        });
        return id;
    }

    private List<string> AuditSnapshot() => _rig.Query(db => db.Set<AuditLogEntry>().AsNoTracking().OrderBy(a => a.Id).ToList())
        .Select(a => System.Text.Json.JsonSerializer.Serialize(a)).ToList();

    private bool Stored(string key) => _app.Services.GetRequiredService<IAttachmentStore>().Stat(key) is not null;

    /// <summary>替記錄放上每一種附屬資料；回傳任務留言附件的儲存鍵與任務編號。</summary>
    private async Task<(string File, long TaskId)> AttachEverythingAsync(long id)
    {
        var task = await _rig.Admin.PostAsJsonAsync($"{Base}/records/{id}/tasks", new { title = "待辦" });
        task.IsSuccessStatusCode.Should().BeTrue(await task.Content.ReadAsStringAsync());
        var taskId = (await JsonOf(task)).GetProperty("id").GetInt64();
        var file = Guid.NewGuid().ToString("N");
        await _app.Services.GetRequiredService<IAttachmentStore>().SaveAsync(file, new MemoryStream([1, 2, 3]), 100, CancellationToken.None);
        var now = new DateTime(2026, 11, 1, 9, 0, 0);
        _rig.Change(db =>
        {
            var record = db.Set<Record>().Single(r => r.Id == id);
            var comment = new TaskComment { TaskId = taskId, AuthorUserId = "admin", Body = "留言", CreatedTime = now };
            comment.Attachments.Add(new TaskCommentAttachment { FileName = "a.txt", ContentType = "text/plain", Size = 3, StorageKey = file, CreatedTime = now });
            var approval = new ApprovalInstance { RecordId = id, ModuleId = record.ModuleId, InitiatorUserId = "admin", Status = "approved", SubmittedTime = now, RowVersion = "x" };
            var amendment = new RecordAmendment { RecordId = id, ModuleId = record.ModuleId, Seq = 1, OpenedUserId = "admin", OpenedTime = now, SnapshotJson = "{}" };
            db.AddRange(comment, approval, amendment);
            db.SaveChanges();
            var stage = new ApprovalStageRun { InstanceId = approval.Id, Seq = 1, Status = "done" };
            db.Add(stage);
            db.SaveChanges();
            db.AddRange(
                new ApprovalTask { InstanceId = approval.Id, StageRunId = stage.Id, RecordId = id, AssigneeUserId = "admin", OriginalUserId = "admin", SeatKey = "s", Status = "approved", CreatedTime = now },
                new ApprovalAction { InstanceId = approval.Id, Action = "approve", ActorUserId = "admin", CreatedTime = now },
                new ApprovalInstanceFlow { InstanceId = approval.Id, FlowId = 1, FlowVersionId = 1 },
                new Notification { UserId = "admin", Kind = "t", SourceType = "task", SourceId = taskId, CreatedTime = now },
                new Notification { UserId = "admin", Kind = "a", SourceType = "approval", SourceId = approval.Id, CreatedTime = now },
                new Notification { UserId = "admin", Kind = "m", SourceType = "amendment", SourceId = amendment.Id, CreatedTime = now },
                new TraceTotalBaseline { RecordId = id, FieldId = 1, Qty = 1, UpdatedBy = "admin", UpdatedTimeUtc = DateTime.UtcNow },
                new LedgerReversal { OriginalRecordId = id, ReversalRecordId = id + 1000000, CreatedTime = now },
                new PlanOutput { PlanKey = "p", RunRecordId = id + 1000000, OutputModuleId = record.ModuleId, OutputRecordId = id, Title = "T" });
        });
        return (file, taskId);
    }

    /// <summary>記錄的每一種附屬資料各剩幾列。</summary>
    private Dictionary<string, int> Rows(long id, long taskId) => _rig.Query(db =>
    {
        var approvals = db.Set<ApprovalInstance>().Where(i => i.RecordId == id).Select(i => i.Id).ToList();
        return new Dictionary<string, int>
        {
            ["記錄"] = db.Set<Record>().Count(r => r.Id == id),
            ["歷程"] = db.Set<RecordHistory>().Count(h => h.RecordId == id),
            ["變更紀錄"] = db.Set<RecordAmendment>().Count(a => a.RecordId == id),
            ["基準量"] = db.Set<TraceTotalBaseline>().Count(b => b.RecordId == id),
            ["任務"] = db.Set<TaskItem>().Count(t => t.RecordId == id),
            ["留言"] = db.Set<TaskComment>().Count(c => c.TaskId == taskId),
            ["參與者"] = db.Set<TaskParticipant>().Count(c => c.TaskId == taskId),
            ["附件"] = db.Set<TaskCommentAttachment>().Count(a => db.Set<TaskComment>().Any(c => c.Id == a.CommentId && c.TaskId == taskId)),
            ["簽核"] = approvals.Count,
            ["簽核待辦"] = db.Set<ApprovalTask>().Count(t => t.RecordId == id),
            ["通知"] = db.Set<Notification>().Count(n => n.SourceType == "task" && n.SourceId == taskId),
            ["沖銷"] = db.Set<LedgerReversal>().Count(l => l.OriginalRecordId == id),
            ["計畫產出"] = db.Set<PlanOutput>().Count(o => o.OutputRecordId == id),
        };
    });

    /// <summary>讓含某筆記錄的批次在清除時丟例外（模擬資料庫錯誤）。</summary>
    private sealed class FailOnce
    {
        public long RecordId { get; set; }

        public void Install(IServiceCollection services)
        {
            var inner = services.Last(s => s.ServiceType == typeof(IRecordPurgeRepository)).ImplementationType!;
            services.AddScoped(inner);
            services.AddScoped<IRecordPurgeRepository>(sp => new Wrapper((IRecordPurgeRepository)sp.GetRequiredService(inner), this));
        }

        private sealed class Wrapper(IRecordPurgeRepository inner, FailOnce owner) : IRecordPurgeRepository
        {
            public Task<IReadOnlyList<long>> ListBatchModulesAsync(CancellationToken ct) => inner.ListBatchModulesAsync(ct);
            public Task<IReadOnlyList<PurgeCandidate>> ListDueAsync(IReadOnlyDictionary<long, DateTime> deletedBefore, DateTime nowUtc, int take, CancellationToken ct) =>
                inner.ListDueAsync(deletedBefore, nowUtc, take, ct);
            public Task<RecordDeleteBatch?> ClaimAsync(PurgeCandidate candidate, CancellationToken ct) => inner.ClaimAsync(candidate, ct);
            public Task<PurgeMembers?> MembersAsync(long batchId, CancellationToken ct) => inner.MembersAsync(batchId, ct);
            public Task<IReadOnlyList<long>> ListRemovedRowsAsync(long moduleId, string parentKey, IReadOnlyCollection<long> parentIds, CancellationToken ct) =>
                inner.ListRemovedRowsAsync(moduleId, parentKey, parentIds, ct);
            public Task<IReadOnlyList<string>> DeleteRecordsAsync(IReadOnlyCollection<long> recordIds, CancellationToken ct) =>
                recordIds.Contains(owner.RecordId) ? throw new InvalidOperationException("模擬失敗") : inner.DeleteRecordsAsync(recordIds, ct);
            public Task DeleteBatchAsync(long batchId, CancellationToken ct) => inner.DeleteBatchAsync(batchId, ct);
            public Task SetPurgeDueAsync(long moduleId, int retentionDays, CancellationToken ct) => inner.SetPurgeDueAsync(moduleId, retentionDays, ct);
        }
    }
}
