using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Dynamic.AppService.Queries;
using DynamicModules.Application.Dynamic.ApprovalService;
using DynamicModules.Application.Dynamic.DemoService.Scenarios;
using DynamicModules.Application.Dynamic.NotificationService;
using DynamicModules.Application.Dynamic.PrintService;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord;
using DynamicModules.Domain.Approvals;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.ApplicationTests.Dynamic.Demo;

/// <summary>
/// Demo 的採購單（簽核 a5c）：草稿 → 已確認 由套件宣告成需簽核，採購劇本的 9 張採購單一律經送簽確認（出貨情境另建 3 張走查用，見 ShipmentScenario）；
/// 未稅小計 10,000 以上一關（ops01）、100,000 以上兩關（ops01、manager01）、不到門檻送出即確認，另有一張大額停在第二關。
/// 昨天啟用「流程圖格式」範例流程後另送 5 張（#43、#54、#56）：3 張停在並行流程的不同位置、1 張退回、1 張撤回。
/// </summary>
[Collection(DemoGeneratedCollection.Name)]
public class InventoryPoApprovalScenarioTests(DemoGeneratedFixture fx)
{
    private const string Po = "pur-po";
    private const decimal MediumFrom = 10000, LargeFrom = 100000;

    private sealed record PoRow(DynamicRecordResponse Record, string Status, decimal Total);   // Total 是未稅小計（門檻比對的欄位）

    private async Task<List<PoRow>> Pos()
    {
        fx.Generated();
        var status = await fx.Key(Po, "狀態");
        var total = await fx.Key(Po, "未稅小計");
        var remark = await fx.Key(Po, "備註");
        var labels = (await fx.Module(Po)).Blocks.SelectMany(b => b.Fields).Single(f => f.Key == status).Options
            .ToDictionary(o => o.Value, o => o.Label.Resolve("zh-TW"));
        // 日圓採購單（txh）依本位幣金額簽核，不在這幾支測試的原幣門檻假設內，另有稅別幣別的測試
        return [.. (await fx.Records(Po)).Where(r => DemoGeneratedFixture.Text(r, remark) != DynamicModules.Application.Dynamic.DemoService.Scenarios.TaxCurrencyScenario.JpyRemark).Select(r => new PoRow(r, labels[DemoGeneratedFixture.Text(r, status)!],
            r.Values[total]!.Value.GetDecimal()))];
    }

    private async Task<List<(ApprovalInstance Instance, string FlowKey)>> Instances()
    {
        var db = fx.Host.Db.Context;
        var flows = await db.Set<ApprovalFlow>().AsNoTracking().ToDictionaryAsync(f => f.Id, f => f.Key);
        return [.. (await db.Set<ApprovalInstance>().AsNoTracking().ToListAsync()).Select(i => (i, i.FlowId is { } id ? flows[id] : ""))];
    }

    private async Task<List<(string Stage, string User, string Status)>> TasksOf(long instanceId)
    {
        var db = fx.Host.Db.Context;
        var runs = await db.Set<ApprovalStageRun>().AsNoTracking().Where(r => r.InstanceId == instanceId).ToDictionaryAsync(r => r.Id);
        return [.. (await db.Set<ApprovalTask>().AsNoTracking().Where(t => t.InstanceId == instanceId).ToListAsync())
            .OrderBy(t => runs[t.StageRunId].Seq).Select(t => (runs[t.StageRunId].StageCode ?? "", t.AssigneeUserId, t.Status))];
    }

    [Fact]
    public async Task GraphExampleFlow_IsActivePublishedGraph_UsedOnlyByLaterSubmissions()
    {
        fx.Generated();
        var db = fx.Host.Db.Context;
        var flow = await db.Set<ApprovalFlow>().AsNoTracking().SingleAsync(f => f.Key == PurchaseScenario.GraphExampleKey);
        flow.Active.Should().BeTrue("#43：啟用並實際送簽");
        flow.CurrentVersionId.Should().NotBeNull("已發布第 1 版");
        flow.NameI18n.Resolve("zh-TW").Should().Be("採購單（流程圖範例）");
        flow.NameI18n.Values.Keys.Should().BeEquivalentTo("zh-TW", "en-US", "th", "vi");
        flow.Priority.Should().Be(0, "排在套件兩條流程前面，設計頁試算才會先命中自己");
        ApprovalFlowDraft.TokenOf(flow.DraftJson).Should().NotBeNull();
        ApprovalFlowDraft.TryParse(flow.DraftJson).Should().BeNull("發布後草稿內容已清空");

        var version = await db.Set<ApprovalFlowVersion>().AsNoTracking().SingleAsync(v => v.Id == flow.CurrentVersionId);
        version.Version.Should().Be(1);
        version.Definition.Shape.Should().Be("graph");
        version.Definition.When.Should().NotBeNull("流程層啟動條件 subtotal ≥ 10,000，與 inv-po-medium 同門檻，誤啟用也不影響小額單");
        version.Definition.Nodes!.Select(n => n.Kind).Should().BeEquivalentTo(["start", "condition", "fork", "approval", "approval", "join", "approval", "approval", "end"]);
        version.Definition.Nodes!.Single(n => n.Kind == "join").Mode.Should().Be("all");
        version.Definition.Edges!.Count(e => e.From == "amount").Should().Be(2, "條件節點一條有條件、一條預設");

        var others = await db.Set<ApprovalFlow>().AsNoTracking().Where(f => f.ToOptionId == flow.ToOptionId && f.Key != flow.Key).ToListAsync();
        others.Should().OnlyContain(f => f.Active, "套件的兩條金額門檻流程維持啟用");
        var instances = await Instances();
        var viaGraph = instances.Where(i => i.FlowKey == PurchaseScenario.GraphExampleKey).ToList();
        viaGraph.Should().HaveCount(5);
        var later = viaGraph.Min(i => i.Instance.Id);
        instances.Where(i => i.FlowKey is "inv-po-large" or "inv-po-medium").Should().OnlyContain(i => i.Instance.Id < later, "啟用前送簽的單照原流程");
    }

    [Fact]
    public async Task ExportPurchaseApp_IncludesActiveGraphFlow_AsGraph()
    {
        // 流程圖設計 §13 第 5 點、U24 移除：套件格式 9 收流程圖，啟用中的範例流程照常匯出，不再略過並警告
        fx.Generated();
        var result = await fx.As("admin", new ExportAppRequest("purchase"));

        result.IsSuccess.Should().BeTrue(result.Message);
        var export = (AppExportResult)result.Data!;
        export.Notes.Warnings.Should().NotContain(w => w.Contains("採購單（流程圖範例）"));
        using var package = System.Text.Json.JsonDocument.Parse(export.File.Content);
        package.RootElement.GetProperty("formatVersion").GetInt32().Should().Be(AppPackageData.CurrentFormatVersion);
        var example = package.RootElement.GetProperty("approvalFlows").EnumerateArray()
            .Single(f => f.GetProperty("code").GetString() == PurchaseScenario.GraphExampleKey);
        example.GetProperty("active").GetBoolean().Should().BeTrue();
        example.GetProperty("shape").GetString().Should().Be("graph");
        example.GetProperty("nodes").EnumerateArray().Select(n => n.GetProperty("kind").GetString())
            .Should().BeEquivalentTo(["start", "condition", "fork", "approval", "approval", "join", "approval", "approval", "end"]);
    }

    [Fact]
    public async Task InventoryPos_NineteenRecords_WithEveryOutcome()
    {
        var pos = await Pos();
        pos.Should().HaveCount(19, "採購劇本 9 張＋流程圖示範 5 張＋棧板採購 1 張（單位換算，已確認），加出貨劇本給走查用的已確認、草稿、超收示範與供應商超收示範（後兩張已確認）各一張");
        pos.GroupBy(p => p.Status).ToDictionary(g => g.Key, g => g.Count())
            .Should().Equal(new Dictionary<string, int> { ["草稿"] = 8, ["已確認"] = 8, ["已結案"] = 3 }, "草稿含簽核中、退回與撤回的單");
        pos.Should().Contain(p => p.Total < MediumFrom, "小額一張");
        pos.Count(p => p.Total >= LargeFrom).Should().Be(2, "大額兩張");
    }

    [Fact]
    public async Task InventoryPos_ConfirmedOnlyThroughSubmit()
    {
        var pos = await Pos();
        var instances = await Instances();
        var amendments = await fx.Host.Db.Context.Set<RecordAmendment>().AsNoTracking().Where(a => a.ClosedTime != null && !a.ClosedByCancel).ToListAsync();
        foreach (var p in pos.Where(p => p.Status is "已確認" or "已結案"))
        {
            var mine = instances.Where(i => i.Instance.RecordId == p.Record.Id).ToList();
            if (p.Total >= MediumFrom)
            {
                // 變更後再確認照樣走原簽核（s2f §6.4）：每次再確認多一個實例
                mine.Should().HaveCount(1 + amendments.Count(a => a.RecordId == p.Record.Id), $"總額 {p.Total} 達門檻，每次確認各一個簽核實例");
                mine.Should().OnlyContain(i => i.Instance.Status == ApprovalInstanceStatus.Approved && i.Instance.InitiatorUserId == "buyer01"
                    && i.FlowKey == (p.Total >= LargeFrom ? "inv-po-large" : "inv-po-medium"));
            }
            else mine.Should().BeEmpty($"總額 {p.Total} 不到門檻，送出即確認，沒有簽核實例");
        }
    }

    [Fact]
    public async Task LargePo_ApprovedByLevel1ThenLevel2()
    {
        var pos = await Pos();
        var large = pos.Single(p => p.Total >= LargeFrom && p.Status == "已確認");
        var instance = (await Instances()).Single(i => i.Instance.RecordId == large.Record.Id).Instance;
        (await TasksOf(instance.Id)).Should().Equal(
            [("buyer-lead", "ops01", ApprovalTaskStatus.Approved), ("", "sales01", ApprovalTaskStatus.Approved), ("gm", "manager01", ApprovalTaskStatus.Approved)],
            "第 1 關營運部主管同意並加簽業務一（加簽關卡沒有關卡代碼）、第 2 關總經理室主管，依序同意");
    }

    [Fact]
    public async Task LargePo_PendingAtSecondStage_InManager01Todo()
    {
        var pos = await Pos();
        var pending = pos.Single(p => p.Total >= LargeFrom && p.Status == "草稿");
        var instance = (await Instances()).Single(i => i.Instance.RecordId == pending.Record.Id).Instance;
        instance.Status.Should().Be(ApprovalInstanceStatus.Pending);
        (await TasksOf(instance.Id)).Should().Equal(
            [("buyer-lead", "ops01", ApprovalTaskStatus.Approved), ("gm", "manager01", ApprovalTaskStatus.Open)]);

        var inbox = await fx.As("manager01", new GetApprovalTasksRequest("todo", null, null, null, 1, 50));
        inbox.IsSuccess.Should().BeTrue(inbox.Message);
        ((PagedResponse<ApprovalInboxItem>)inbox.Data!).Items.Should().Contain(i => i.RecordId == pending.Record.Id, "manager01 的簽核中心有這一張待簽");

        // manager01 不在任何採購群組：靠待簽任務的臨時讀取打開單據，看得到含稅總計（金額軸一併開放）
        var read = await fx.As("manager01", new GetRecordRequest(pending.Record.Id));
        read.IsSuccess.Should().BeTrue(read.Message);
        var detail = (DynamicRecordResponse)read.Data!;
        detail.Values.GetValueOrDefault(await fx.Key(Po, "含稅總計")).Should().NotBeNull("臨時讀取連金額軸一起開放");
    }

    [Fact]
    public async Task PoSheet_PendingApprover_CanPrint_ThenRejectedOnceApproved()
    {
        var pos = await Pos();
        var instances = await Instances();
        var pending = pos.Single(p => p.Total >= LargeFrom && p.Status == "草稿" && instances.Any(i => i.Instance.RecordId == p.Record.Id && i.Instance.Status == ApprovalInstanceStatus.Pending));
        var done = pos.First(p => p.Total >= LargeFrom && p.Status == "已確認");

        // manager01 沒有任何採購模組權限：待簽期間靠臨時讀取列印採購單範本
        var printed = await fx.As("manager01", new PrintRecordRequest(pending.Record.Id, "inv-po-sheet", "zh-TW"));
        printed.IsSuccess.Should().BeTrue(printed.Message);
        ((PrintedDocument)printed.Data!).Html.Should().Contain("採購單").And.Contain("含稅總計");

        // 同一個人對已簽完的單據：任務已結束，臨時讀取收回；看不到這筆就和不存在相同（#15）
        (await fx.As("manager01", new PrintRecordRequest(done.Record.Id, "inv-po-sheet", "zh-TW"))).IsNotFound.Should().BeTrue();
    }

    private async Task<(PoRow Po, ApprovalInstance Instance)> GraphPo(string remark)
    {
        var key = await fx.Key(Po, "備註");
        var po = (await Pos()).Single(p => DemoGeneratedFixture.Text(p.Record, key) == remark);
        return (po, (await Instances()).Single(i => i.Instance.RecordId == po.Record.Id).Instance);
    }

    [Theory]
    [InlineData("並行示範：兩條分支都待簽", "ops01:open,keeper01:open", "lead:active,keeper:active,merge:notReached,gm:notReached")]
    [InlineData("並行示範：採購主管已同意，等倉管確認", "ops01:approved,keeper01:open", "lead:passed,keeper:active,merge:active,gm:notReached")]
    [InlineData("並行示範：兩條已匯合，等總經理", "ops01:approved,keeper01:approved,manager01:open", "lead:passed,keeper:passed,merge:passed,gm:active")]
    public async Task GraphPos_ParallelInstancesRunning(string remark, string expected, string branches)
    {
        var (po, instance) = await GraphPo(remark);

        po.Status.Should().Be("草稿");
        po.Total.Should().BeInRange(50000, LargeFrom - 1);
        instance.Status.Should().Be(ApprovalInstanceStatus.Pending);
        (await TasksOf(instance.Id)).Select(t => $"{t.User}:{t.Status}").Should().BeEquivalentTo(expected.Split(','));
        var response = await fx.As("buyer01", new GetRecordApprovalRequest(po.Record.Id));
        // merge 是匯合節點：active 表示一支已到、還在等另一支；passed 表示兩支到齊
        ((RecordApprovalResponse)response.Data!).Current!.Graph!.Nodes.Select(n => $"{n.Id}:{n.State}").Should().BeEquivalentTo(
            $"start:passed,amount:passed,split:passed,{branches},lead-only:notReached,end:notReached".Split(','));
    }

    [Theory]
    [InlineData("退回示範：採購主管退回", ApprovalInstanceStatus.Rejected, ApprovalActions.Reject, "ops01")]
    [InlineData("撤回示範：申請人撤回", ApprovalInstanceStatus.Withdrawn, ApprovalActions.Withdraw, "buyer01")]
    public async Task GraphPos_RejectedAndWithdrawn(string remark, string status, string action, string actor)
    {
        var (po, instance) = await GraphPo(remark);

        po.Status.Should().Be("草稿", "退回、撤回後單據回到可修改");
        instance.Status.Should().Be(status);
        var done = (await ActionsOf(instance.Id)).Single(a => a.Action == action);
        done.ActorUserId.Should().Be(actor);
        done.Comment.Should().NotBeNullOrWhiteSpace();

        // 結束後沒有殘留：任務全關、簽核人待辦沒有這張、之後再補通知也不會出現新的待簽或逾期提醒
        var tasks = await TasksOf(instance.Id);
        tasks.Should().NotBeEmpty().And.NotContain(t => t.Status == ApprovalTaskStatus.Open);
        await using var host = await DemoSnapshot.CreateHostAsync();
        foreach (var user in tasks.Select(t => t.User).Distinct())
        {
            using var _ = ActingScope.Begin(user);
            (await host.Send(new EnsureNotificationUpkeepRequest())).IsSuccess.Should().BeTrue();
            var inbox = await host.Send(new GetApprovalTasksRequest("todo", null, null, null, 1, 50));
            inbox.IsSuccess.Should().BeTrue(inbox.Message);
            ((PagedResponse<ApprovalInboxItem>)inbox.Data!).Items.Should().NotContain(i => i.InstanceId == instance.Id);
        }
        var notices = await host.Db.Context.Set<Notification>().AsNoTracking()
            .Where(n => n.SourceType == ApprovalNotifier.SourceType && n.SourceId == instance.Id).ToListAsync();
        notices.Should().NotContain(n => n.Kind == NotificationKinds.ApprovalOverdue);
        notices.Where(n => n.Kind == NotificationKinds.ApprovalPending).Should().OnlyContain(n => n.CreatedTime <= instance.CompletedTime);
    }

    private async Task<List<ApprovalAction>> ActionsOf(long instanceId) =>
        await fx.Host.Db.Context.Set<ApprovalAction>().AsNoTracking().Where(a => a.InstanceId == instanceId).OrderBy(a => a.Id).ToListAsync();

    private async Task<long> InstanceWithAction(string action)
    {
        fx.Generated();
        var ids = await fx.Host.Db.Context.Set<ApprovalAction>().AsNoTracking().Where(a => a.Action == action).Select(a => a.InstanceId).Distinct().ToListAsync();
        return ids.Should().ContainSingle($"Demo 只有一張採購單有 {action}").Subject;
    }

    [Fact]
    public async Task Demo_TransferredPo_HistoryHasTransferToManager01()
    {
        var id = await InstanceWithAction(ApprovalActions.Transfer);
        var actions = await ActionsOf(id);
        var transfer = actions.Single(a => a.Action == ApprovalActions.Transfer);
        transfer.ActorUserId.Should().Be("ops01");
        transfer.TargetUserIds.Should().Equal("manager01");
        actions.Single(a => a.Action == ApprovalActions.Approve).ActorUserId.Should().Be("manager01");
        (await Instances()).Single(i => i.Instance.Id == id).Instance.Status.Should().Be(ApprovalInstanceStatus.Approved);
    }

    [Fact]
    public async Task Demo_AddSignPo_AddSignStageBySales01()
    {
        var id = await InstanceWithAction(ApprovalActions.AddSign);
        var db = fx.Host.Db.Context;
        var run = await db.Set<ApprovalStageRun>().AsNoTracking().SingleAsync(r => r.InstanceId == id && r.AddedByUserId == "ops01");
        run.Status.Should().Be(ApprovalStageStatus.Approved);
        (await db.Set<ApprovalTask>().AsNoTracking().Where(t => t.StageRunId == run.Id).ToListAsync())
            .Should().ContainSingle(t => t.AssigneeUserId == "sales01" && t.Status == ApprovalTaskStatus.Approved);
        var gm = (await TasksOf(id)).Single(t => t.Stage == "gm");
        (gm.User, gm.Status).Should().Be(("manager01", ApprovalTaskStatus.Approved));
        (await Instances()).Single(i => i.Instance.Id == id).Instance.Status.Should().Be(ApprovalInstanceStatus.Approved);
    }

    [Fact]
    public async Task Demo_CancelledDraftPo_InstanceCancelled_RecordDraft()
    {
        var id = await InstanceWithAction(ApprovalActions.Cancel);
        var instance = (await Instances()).Single(i => i.Instance.Id == id).Instance;
        instance.Status.Should().Be(ApprovalInstanceStatus.Cancelled);
        instance.InitiatorUserId.Should().Be("buyer01");
        var cancel = (await ActionsOf(id)).Single(a => a.Action == ApprovalActions.Cancel);
        cancel.ActorUserId.Should().Be("admin");
        cancel.Comment.Should().NotBeNullOrWhiteSpace();
        (await Pos()).Single(p => p.Record.Id == instance.RecordId).Status.Should().Be("草稿");
    }

    [Fact]
    public async Task Demo_PastDelegation_TaskDelegatedToSales01_OnBehalfOfOps01()
    {
        fx.Generated();
        var db = fx.Host.Db.Context;
        var task = await db.Set<ApprovalTask>().AsNoTracking().SingleAsync(t => t.Reason == ApprovalTaskReason.Delegated);
        (task.AssigneeUserId, task.OriginalUserId, task.Status).Should().Be(("sales01", "ops01", ApprovalTaskStatus.Approved));
        (await ActionsOf(task.InstanceId)).Single(a => a.Action == ApprovalActions.Approve).OnBehalfOfUserId.Should().Be("ops01");
    }

    [Fact]
    public async Task Demo_NoActiveDelegationToday()
    {
        fx.Generated();
        var delegates = await fx.Host.Db.Context.Set<ApprovalDelegate>().AsNoTracking().ToListAsync();
        delegates.Should().NotBeEmpty();
        var today = DemoTestHost.Today;   // fixture 的營運日，不用機器時鐘
        delegates.Should().OnlyContain(d => d.EndDate < today);
        delegates.Select(d => (Active: d.StartDate <= today && today <= d.EndDate, Upcoming: today < d.StartDate))
            .Should().OnlyContain(s => !s.Active && !s.Upcoming);
    }
}
