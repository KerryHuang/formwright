using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Application.Dynamic.FieldService.Commands.AddOption;
using DynamicModules.Application.Dynamic.ModuleService.Commands.ActivateModule;
using DynamicModules.Application.Dynamic.ModuleService.Data;
using DynamicModules.Application.Dynamic.PermissionService.Data;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RuleService.Commands.SaveRules;
using DynamicModules.Application.Dynamic.RuleService.Data;
using DynamicModules.Application.Dynamic.WorkflowService.Commands.SaveWorkflow;
using DynamicModules.Application.Dynamic.WorkflowService.Data;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// 匯入的每一列和使用者一筆一筆存相同：前一列留在請求裡的狀態不影響下一列；寫入額度以一列（新增加轉移）合計（im1 設計 §4 C-01、§5.8）。
/// 哪些服務要歸零由 <c>PerRequestStateTests</c> 守著，這裡驗整條管線的結果。
/// </summary>
[Trait("Category", "Postgres")]
public class ImportRowIsolationTests : ImportWriteTestBase
{
    private const string Notified = "amendee01";

    private sealed record Rig(string Doc, string Line, string Log, long Status, long Draft, long Posted, long Changing, long Pending, long Reason,
        long LineHead, long LineQty, long Op, long Origin, long LogTitle, string DocNo);

    /// <summary>單據（草稿 → 已過帳 ⇄ 變更中、已過帳 → 待處理 → 已過帳、草稿 → 待處理）有一列明細；「指令」模組每新增一筆，就照內容去改那張單據。</summary>
    private async Task<Rig> Build(string p)
    {
        await NewModule($"{p}-doc");
        var status = await MustAdd($"{p}-doc", FieldType.Enum, label: "狀態");
        var (draft, posted, changing, pending) = (await Option(status.Id, "草稿"), await Option(status.Id, "已過帳"), await Option(status.Id, "變更中"), await Option(status.Id, "待處理"));
        var reason = await MustAdd($"{p}-doc", FieldType.Text, label: "待處理原因");
        await NewModule($"{p}-line");
        var head = await MustAdd($"{p}-line", FieldType.Reference, RefTo($"{p}-doc", ReferenceRelation.Detail), "表頭");
        var qty = await MustAdd($"{p}-line", FieldType.Decimal, label: "數量");
        await Send(new ActivateModuleRequest($"{p}-line"));
        (await Send(new ActivateModuleRequest($"{p}-doc"))).IsSuccess.Should().BeTrue();
        var saved = await Send(new SaveWorkflowRequest($"{p}-doc", new WorkflowInput(status.Id, draft,
            [new(draft), new(posted), new(changing, Editable: true, Amending: new AmendingFlag()), new(pending)],
            [new(draft, posted, []), new(posted, changing, []), new(changing, posted, []), new(posted, pending, []), new(pending, posted, []), new(pending, draft, [])])));
        saved.IsSuccess.Should().BeTrue(Dump(saved));
        var rule = await Send(new SaveRulesRequest($"{p}-doc", [new RuleInput(RuleKind.Required,
            J($"{{\"all\":[{{\"field\":{status.Id},\"op\":\"eq\",\"value\":\"{Opt(pending)}\"}}]}}"), [$"field:{reason.Id}"], null, null, true)]));
        rule.IsSuccess.Should().BeTrue(Dump(rule));

        await NewModule($"{p}-log");
        var op = await MustAdd($"{p}-log", FieldType.Text, label: "指令");
        var origin = await MustAdd($"{p}-log", FieldType.Reference, RefTo($"{p}-doc"), "單據");
        await Send(new ActivateModuleRequest($"{p}-log"));
        return new Rig($"{p}-doc", $"{p}-line", $"{p}-log", status.Id, draft, posted, changing, pending, reason.Id, head.Id, qty.Id, op.Id, origin.Id, await Title($"{p}-log"), $"{p}-1");
    }

    private async Task<long> Option(long field, string label) => ((OptionResponse)(await Send(new AddOptionRequest(field, Text(label), null))).Data!).Id;

    /// <summary>匯入「指令」<paramref name="op"/> 時依序對單據做的修改。</summary>
    private async Task OnOp(Rig r, string op, params EventSet[][] updates)
    {
        var ev = Event($"{r.Log}-{op}", r.Log, OnCreate, [.. updates.Select((set, i) => UpdateVia($"u{i}", r.Doc, r.Origin, set))]);
        await AddEvent(ev with { Definition = ev.Definition with { When = J($"{{\"all\":[{{\"field\":{r.Op},\"op\":\"eq\",\"value\":\"{op}\"}}]}}") } });
    }

    private EventSet To(Rig r, long state) => Const(r.Status, $"\"{Opt(state)}\"");

    private string[] Ops(Rig r, params string[] ops) => [$"{K(r.LogTitle)},指令,單據", .. ops.Select(o => $"x,{o},{r.DocNo}")];

    private static Dictionary<string, JsonElement?> Vals(params (long Field, string Json)[] values) => values.ToDictionary(v => K(v.Field), v => (JsonElement?)J(v.Json));

    private async Task<long> NewDoc(Rig r, int qty)
    {
        var created = await Run(new CreateRecordRequest(r.Doc, Vals((await Title(r.Doc), $"\"{r.DocNo}\"")),
            Details: new() { [r.Line] = [new DetailRowInput(null, Vals((await Title(r.Line), "\"l\""), (r.LineQty, $"{qty}")), null)] }));
        created.IsSuccess.Should().BeTrue(Dump(created));
        return ((DynamicRecordResponse)created.Data!).Id;
    }

    private async Task Edit(Rig r, long id, Dictionary<string, JsonElement?> values, Dictionary<string, List<DetailRowInput>>? details = null)
    {
        var saved = await Run(new UpdateRecordRequest(id, values, Records(r.Doc).Single(x => x.Id == id).RowVersion, details));
        saved.IsSuccess.Should().BeTrue(Dump(saved));
    }

    /// <summary>
    /// 第一個指令讓單據過帳並記帳；第二個在同一個請求裡先轉待處理（順便填只有待處理才必填的原因）再轉回草稿：
    /// 整個請求看來是改了已記帳單據的內容，要擋。前一列才記的帳也算已記帳，結果和兩次分開存一樣。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Record_booked_by_the_previous_row_is_locked_for_the_next_one(bool oneByOne)
    {
        var r = await Build("ib1");
        await NewModule("ib1-booked", activate: true);
        await AddEvent(Event("ib1-book", r.Doc, OnTransition(r.Posted), Create("book", "ib1-booked", null, Const(await Title("ib1-booked"), "\"x\""))));
        await OnOp(r, "post", [To(r, r.Posted)]);
        await OnOp(r, "jump", [To(r, r.Pending), Const(r.Reason, "\"缺料\"")], [To(r, r.Draft)]);
        await NewDoc(r, 1);

        if (oneByOne) await MustImport(r.Log, Ops(r, "post"));
        var failed = await Import(r.Log, oneByOne ? Ops(r, "jump") : Ops(r, "post", "jump"));

        failed.IsConflict.Should().BeTrue(Dump(failed));
        failed.Message.Should().StartWith(oneByOne ? "第 2 行：" : "第 3 行：").And.Contain("已經記帳");
        Value(Records(r.Doc).Single(), r.Status).Should().Be(Opt(oneByOne ? r.Posted : r.Draft), "整批回滾");
    }

    /// <summary>第一列結束變更並通知；第二、三列把同一張單轉走再轉回來，沒有新的變更，不能拿第一列的差異再通知一次。</summary>
    [Fact]
    public async Task Amendment_closed_by_one_row_is_not_reconciled_again_by_a_later_row()
    {
        var r = await Build("ib2");
        await NewModule("ib2-made");
        var made = await MustAdd("ib2-made", FieldType.Decimal, label: "數量");
        var madeStatus = await MustAdd("ib2-made", FieldType.Enum, label: "狀態");   // 調和只能宣告在有流程的目標上
        var (open, shut) = (await Option(madeStatus.Id, "開立"), await Option(madeStatus.Id, "結束"));
        await Send(new ActivateModuleRequest("ib2-made"));
        (await Send(new SaveWorkflowRequest("ib2-made", new WorkflowInput(madeStatus.Id, open, [new(open), new(shut)], [new(open, shut, [])])))).IsSuccess.Should().BeTrue();
        await GrantModuleAsync("ib2-made", Notified, new PrivilegesDto(true, false, false, false, false, false, false), DataScope.All);
        var group = Db.Context.Set<PermissionGroup>().AsNoTracking().Single(g => g.Key == $"ib2-made-{Notified}").Id;
        var make = Event("ib2-make", r.Doc, OnTransition(r.Posted),
            Create("make", "ib2-made", r.Line, Const(await Title("ib2-made"), "\"m\""), FromLine(made.Id, r.LineQty)));
        await AddEvent(make with { Definition = make.Definition with { Amend = new EventAmend([], [made.Id], null, [group]) } });
        await OnOp(r, "post", [To(r, r.Posted)]);
        await OnOp(r, "hold", [To(r, r.Pending), Const(r.Reason, "\"等料\"")]);

        var doc = await NewDoc(r, 5);
        await Edit(r, doc, Vals((r.Status, $"\"{Opt(r.Posted)}\"")));
        await Edit(r, doc, Vals((r.Status, $"\"{Opt(r.Changing)}\"")));
        var line = Records(r.Line).Single();
        await Edit(r, doc, [], new() { [r.Line] = [new DetailRowInput(line.Id, Vals((r.LineQty, "7")), line.RowVersion)] });

        await MustImport(r.Log, Ops(r, "post", "hold", "post"));

        Value(Records(r.Doc).Single(), r.Status).Should().Be(Opt(r.Posted));
        Records("ib2-made").Should().ContainSingle();
        Db.Context.Set<Notification>().AsNoTracking().Count(n => n.UserId == Notified && n.Kind == NotificationKinds.IntegrationAmendNotice).Should().Be(1);
    }

    /// <summary>管理員設的上限以一列計：新增與轉移各用一次就是兩次；下一列從零算起。</summary>
    [Theory]
    [InlineData("writes", 1, false)]
    [InlineData("writes", 2, true)]
    [InlineData("groups", 1, false)]
    [InlineData("groups", 2, true)]
    public async Task Limits_add_up_over_the_create_and_the_transition_of_one_row_only(string limit, int max, bool fits)
    {
        var s = await BuildStock("ib3");
        var title = await Title(s.Doc);
        EventSet[] Move(string item) => [Const(s.MoveTitle, "\"m\""), Const(s.MoveItem, $"\"{item}\""), Const(s.MoveQty, "1")];
        await AddEvent(Event("ib3-new", s.Doc, OnCreate, Create("new", s.Move, null, Move("A"))));
        await AddEvent(Event("ib3-post", s.Doc, OnTransition(s.DocDone), Create("post", s.Move, null, Move("B"))));
        await AddCheck("ib3-min", s.Move, [s.MoveItem], s.MoveQty, "gte", 0, "庫存不足");
        await SetSystemPolicy(limit == "writes" ? PolicyCatalog.EventMaxWritesPerRequest : PolicyCatalog.CheckMaxGroupsPerWrite, max);

        await MustImport(s.Doc, $"{K(title)},狀態", "a,", "b,", "c,");
        var r = await Import(s.Doc, $"{K(title)},狀態", "d,", "e,已完成", "f,已完成");

        r.IsSuccess.Should().Be(fits, Dump(r));
        if (!fits) Dump(r).Should().Match(m => m.Contains("第 3 行") || m.Contains("rows[3]"));
        Records(s.Doc).Should().HaveCount(fits ? 6 : 3);
    }

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        Db.Context.Add(new AppUser { UserId = Notified, DisplayName = "變更通知對象", IsActive = true });
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();
    }
}
