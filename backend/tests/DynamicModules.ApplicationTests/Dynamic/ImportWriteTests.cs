using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Behaviors;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Application.Dynamic.ImportService.Commands.ImportRecords;
using DynamicModules.Application.Dynamic.OpsService.RulePause;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using DynamicModules.TestSupport;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>匯入逐列送出同一套寫入請求：事件、回滾、冪等與警告（im1 設計 §16 T-IM01、02、02b、02c、05）。</summary>
[Trait("Category", "Postgres")]
public class ImportWriteTests : ImportWriteTestBase
{
    // ---- T-IM01 有連動事件的模組可匯入 ----

    [Fact]
    public async Task TIM01_module_with_events_imports_and_every_written_record_carries_the_import_cause()
    {
        var s = await BuildStock("imw");
        await NewModule("imw-log", activate: true);
        var logTitle = await Title("imw-log");
        await AddEvent(Event("imw-new", s.Doc, OnCreate, Create("log", "imw-log", null, Const(logTitle, "\"建立\""))));
        await AddEvent(Event("imw-post", s.Doc, OnTransition(s.DocDone),
            Create("post", s.Move, null, Const(s.MoveTitle, "\"過帳\""), Const(s.MoveItem, "\"A\""), Const(s.MoveQty, "1"))));
        var title = await Title(s.Doc);
        var preview = await Preview(s.Doc, $"{K(title)},狀態", "a,已完成", "b,已完成");
        preview.Errors.Should().BeEmpty();
        preview.TriggersEvents.Should().BeTrue();

        ClientKey = "imw-key-0001";
        var result = await MustImport(s.Doc, $"{K(title)},狀態", "a,已完成", "b,已完成");
        ClientKey = null;

        result.Created.Should().Be(2);
        var docs = Records(s.Doc);
        docs.Should().HaveCount(2).And.OnlyContain(r => Value(r, s.DocStatus) == Opt(s.DocDone));
        var written = docs.Concat(Records("imw-log")).Concat(Records(s.Move)).ToList();
        Records("imw-log").Should().HaveCount(2, "新增事件每列一次");
        Records(s.Move).Should().HaveCount(2, "轉移事件每列一次");
        foreach (var id in written.Select(r => r.Id))
            Db.Context.Set<RecordHistory>().AsNoTracking().Where(h => h.RecordId == id).ToList()
                .Should().NotBeEmpty().And.OnlyContain(h => h.Cause == "import" && h.OperationId == "imw-key-0001");
    }

    [Fact]
    public async Task TIM01_preview_says_whether_importing_triggers_events()
    {
        var s = await BuildStock("imt");
        var title = K(await Title(s.Doc));
        (await Preview(s.Doc, title, "a")).TriggersEvents.Should().BeFalse("沒有事件");

        EventInput Button(string key) => Event(key, s.Doc, new EventTrigger("action", [s.DocDraft], null, null),
            Create("x", s.Move, null, Const(s.MoveTitle, "\"x\"")));
        await AddEvent(Button("imt-button"));
        (await Preview(s.Doc, title, "a")).TriggersEvents.Should().BeFalse("手動按鈕不會因為匯入觸發");

        await AddEvent(Event("imt-off", s.Doc, OnCreate, Create("x", s.Move, null, Const(s.MoveTitle, "\"x\""))) with { Active = false });
        (await Preview(s.Doc, title, "a")).TriggersEvents.Should().BeFalse("停用中的事件不算");

        await AddEvent(Event("imt-post", s.Doc, OnTransition(s.DocDone), Create("x", s.Move, null, Const(s.MoveTitle, "\"x\""))));
        (await Preview(s.Doc, title, "a")).TriggersEvents.Should().BeTrue();
    }

    // ---- T-IM02 某列失敗整批回滾、同一把鍵不重複 ----

    [Fact]
    public async Task TIM02_check_violation_on_the_second_row_rolls_back_everything_and_points_at_the_line()
    {
        var s = await BuildStock("imc");
        await NewModule("imc-log", activate: true);
        await AddEvent(Event("imc-new", s.Move, OnCreate, Create("log", "imc-log", null, Const(await Title("imc-log"), "\"x\""))));
        await AddCheck("imc-min", s.Move, [s.MoveItem], s.MoveQty, "gte", 0, "庫存不足");

        var r = await Import(s.Move, $"{K(s.MoveTitle)},品項,數量", "a,A,5", "b,B,-1", "c,A,1");

        r.IsInvalid.Should().BeTrue(Dump(r));
        r.Errors.Keys.Should().OnlyContain(k => k.StartsWith("rows[3]."));
        r.Errors[$"rows[3].{RecordValueProcessor.RecordErrorKey}"].Should().Equal("庫存不足", "後面的列還沒檢查");
        Records(s.Move).Should().BeEmpty();
        Records("imc-log").Should().BeEmpty();
        Db.Context.Set<EventFact>().AsNoTracking().Count().Should().Be(0);
    }

    [Fact]
    public async Task TIM02_conflict_from_an_event_on_the_second_row_keeps_its_code_and_names_the_line()
    {
        var s = await BuildStock("imx");
        await NewModule("imx-log", activate: true);
        await NewModule("imx-off", activate: true);
        await AddEvent(Event("imx-new", s.Move, OnCreate, Create("log", "imx-log", null, Const(await Title("imx-log"), "\"x\""))));
        // 只有品項是 B 的列會寫到停用中的模組
        var blocked = Event("imx-bad", s.Move, OnCreate, Create("bad", "imx-off", null, Const(await Title("imx-off"), "\"x\"")));
        await AddEvent(blocked with
        {
            Definition = blocked.Definition with { When = J($"{{\"all\":[{{\"field\":{s.MoveItem},\"op\":\"eq\",\"value\":\"B\"}}]}}") }
        });
        await Db.Context.Set<Module>().Where(m => m.Key == "imx-off").ExecuteUpdateAsync(x => x.SetProperty(m => m.Status, ModuleStatus.Inactive));
        Db.Context.ChangeTracker.Clear();

        var r = await Import(s.Move, $"{K(s.MoveTitle)},品項", "a,A", "b,B", "c,A");

        r.IsConflict.Should().BeTrue(Dump(r));
        r.Code.Should().Be(RuleErrorCodes.EffectTargetUnavailable);
        r.Message.Should().StartWith("第 3 行：").And.EndWith("（後面的列還沒檢查）");
        Records(s.Move).Should().BeEmpty();
        Records("imx-log").Should().BeEmpty();
        Db.Context.Set<EventFact>().AsNoTracking().Count().Should().Be(0);
    }

    [Fact]
    public async Task TIM02_same_idempotency_key_replays_instead_of_importing_twice()
    {
        var s = await BuildStock("imk");
        await NewModule("imk-log", activate: true);
        await AddEvent(Event("imk-new", s.Move, OnCreate, Create("log", "imk-log", null, Const(await Title("imk-log"), "\"x\""))));
        string[] file = [$"{K(s.MoveTitle)},品項", "a,A", "b,B"];

        ClientKey = "imk-key-0001";
        var first = await Import(s.Move, file);
        var second = await Import(s.Move, file);
        ClientKey = null;

        first.IsSuccess.Should().BeTrue(Dump(first));
        second.IsSuccess.Should().BeTrue(Dump(second));
        System.Text.Json.JsonSerializer.SerializeToElement(second.Data).GetProperty("created").GetInt32().Should().Be(2);
        Records(s.Move).Should().HaveCount(2);
        Records("imk-log").Should().HaveCount(2);
    }

    // ---- T-IM02b 逐列語意 ----

    [Fact]
    public async Task TIM02b_rows_are_checked_in_file_order()
    {
        var s = await BuildStock("imo");
        await AddCheck("imo-min", s.Move, [s.MoveItem], s.MoveQty, "gte", 0, "庫存不足");
        var header = $"{K(s.MoveTitle)},品項,數量";

        var reversed = await Import(s.Move, header, "out,A,-5", "in,A,5");
        reversed.IsInvalid.Should().BeTrue(Dump(reversed));
        reversed.Errors.Keys.Should().Equal($"rows[2].{RecordValueProcessor.RecordErrorKey}");
        Records(s.Move).Should().BeEmpty();

        (await MustImport(s.Move, header, "in,A,5", "out,A,-5")).Created.Should().Be(2);
    }

    // ---- T-IM02c 警告一次列齊（帶確認重送在 WebAPITests AllocationCoreTests.Import） ----

    [Fact]
    public async Task TIM02c_warnings_from_every_row_come_back_together_and_nothing_is_written()
    {
        var s = await BuildStock("imq");
        await AddCheck("imq-soft", s.Move, [s.MoveItem], s.MoveQty, "lte", 10, "超過建議量", "warn");

        var r = await Import(s.Move, $"{K(s.MoveTitle)},品項,數量", "a,A,1", "b,B,11", "c,C,2", "d,D,12");

        r.IsConflict.Should().BeTrue(Dump(r));
        r.Code.Should().Be(MessageText.CheckWarning);
        Param(r, "warnings").Should().Be("imq-soft", "鍵去重");
        Param(r, "warningRows").Should().BeEquivalentTo(new[] { new WarningRow(3, "超過建議量"), new WarningRow(5, "超過建議量") }, o => o.WithStrictOrdering());
        Records(s.Move).Should().BeEmpty();
    }

    [Fact]
    public async Task TIM02c_an_error_on_a_later_row_is_reported_before_asking_about_warnings()
    {
        var s = await BuildStock("imr");
        await AddCheck("imr-soft", s.Move, [s.MoveItem], s.MoveQty, "lte", 10, "超過建議量", "warn");
        await AddCheck("imr-hard", s.Move, [s.MoveItem], s.MoveQty, "gte", 0, "庫存不足");

        var r = await Import(s.Move, $"{K(s.MoveTitle)},品項,數量", "a,A,1", "b,B,11", "c,C,-2");

        r.IsInvalid.Should().BeTrue(Dump(r));
        r.Errors.Keys.Should().Equal($"rows[4].{RecordValueProcessor.RecordErrorKey}");
        Records(s.Move).Should().BeEmpty();
    }

    [Fact]
    public void Row_failure_keeps_status_code_and_params_and_translates_as_a_whole()
    {
        var conflict = ServiceResult.Conflict(MessageRef.Of(MessageText.WorkflowNotPermitted), "SomeCode", new { a = 1 }).ForRow(3);
        conflict.IsConflict.Should().BeTrue();
        conflict.Code.Should().Be("SomeCode");
        Param(conflict, "a").Should().Be(1);
        conflict.MessageIn("en-US").Should().Be($"Line 3: {MessageText.Get("en-US", MessageText.WorkflowNotPermitted)} (the rows after this one have not been checked)");

        // 內層回的是繁中字面值：表內的句子要跟著翻譯，表外的照原文
        var known = MessageText.Get("zh-TW", MessageText.WorkflowNotPermitted);
        ServiceResult.Conflict(MessageRef.Literal(known), "X").ForRow(2).MessageIn("en-US").Should().Contain(MessageText.Get("en-US", MessageText.WorkflowNotPermitted));
        ServiceResult.Conflict(MessageRef.Literal("自訂訊息"), "X").ForRow(2).MessageIn("en-US").Should().StartWith("Line 2: 自訂訊息");

        ServiceResult.Success().ForRow(2).IsSuccess.Should().BeTrue();
    }

    // ---- T-IM05 外層不重跑寫入後階段 ----

    [Fact]
    public async Task TIM05_event_fires_exactly_once_per_row()
    {
        var s = await BuildStock("im5");
        await NewModule("im5-log", activate: true);
        await AddEvent(Event("im5-new", s.Move, OnCreate, Create("log", "im5-log", null, Const(await Title("im5-log"), "\"x\""))));

        await MustImport(s.Move, K(s.MoveTitle), "a", "b", "c");

        Records("im5-log").Should().HaveCount(3);
    }

    /// <summary>事件事實自己會去重，只看產物抓不到重跑；直接數寫入後階段跑了幾次。</summary>
    [Fact]
    public async Task TIM05_write_stages_run_once_per_inner_request_and_never_for_the_import_itself()
    {
        var s = await BuildStock("im6");
        _stageRuns.Clear();
        await MustImport(s.Doc, $"{K(await Title(s.Doc))},狀態", "a,已完成", "b,");
        _stageRuns.Should().Equal([1, 1, 1], "兩次新增、一次轉移，每次只看得到自己寫的那一筆");
    }

    private readonly List<int> _stageRuns = [];

    private sealed class CountingStage(IWriteJournal journal, List<int> runs) : IWriteStage
    {
        public int Order => int.MaxValue;

        public Task<ServiceResult?> RunAsync(CancellationToken ct)
        {
            runs.Add(JournalView.Merge(journal.Entries).Count);
            return Task.FromResult<ServiceResult?>(null);
        }
    }

    protected override void ConfigureServices(IServiceCollection services) =>
        services.AddScoped<IWriteStage>(sp => new CountingStage(sp.GetRequiredService<IWriteJournal>(), _stageRuns));

    [Fact]
    public void TIM05_outer_request_is_idempotent_but_not_a_record_write()
    {
        typeof(ImportRecordsRequest).Should().Implement<IIdempotentRequest>();
        typeof(ImportRecordsRequest).Should().NotImplement<IRecordWriteRequest>();
    }
}
