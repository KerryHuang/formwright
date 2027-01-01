using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Application.Dynamic.FieldService.Commands.AddOption;
using DynamicModules.Application.Dynamic.ImportService;
using DynamicModules.Application.Dynamic.ModuleService.Commands.ActivateModule;
using DynamicModules.Application.Dynamic.ModuleService.Commands.SetModuleSubject;
using DynamicModules.Application.Dynamic.ModuleService.Data;
using DynamicModules.Application.Dynamic.PermissionService.Data;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RuleService.Commands.SaveRules;
using DynamicModules.Application.Dynamic.RuleService.Data;
using DynamicModules.Application.Dynamic.WorkflowService.Commands.SaveWorkflow;
using DynamicModules.Application.Dynamic.WorkflowService.Data;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>匯入時狀態欄直接填下一個狀態（im1 設計 §5.4，T-IM03、T-IM03b、T-IM06b）。</summary>
[Trait("Category", "Postgres")]
public class ImportTransitionTests : ImportWriteTestBase
{
    private const string User = "importer01";
    private static readonly PrivilegesDto AddOnly = new(true, true, false, false, false, false, false);
    private static readonly PrivilegesDto AddEdit = new(true, true, true, false, false, false, false);

    private sealed record Flow(string Key, long Title, long Status, long Draft, long Posted, long Approved, long Closed, long Far, long Done,
        long PostDate, long Place, long Note, long Approver, long ToClosed, long ToDone);

    /// <summary>
    /// 草稿 → 已過帳（直接）、已核准（要送簽）、已結案（自動）；已過帳 → 完成也是自動；草稿到不了「遠」。
    /// <paramref name="lockDraft"/>：草稿唯讀；自動轉移用到的狀態不能唯讀，這時沒有自動轉移。
    /// </summary>
    private async Task<Flow> BuildFlow(string key, List<long>? postGroups = null, bool lockDraft = false)
    {
        await NewModule(key);
        var status = await MustAdd(key, FieldType.Enum, label: "狀態");
        async Task<long> Option(string label) => ((OptionResponse)(await Send(new AddOptionRequest(status.Id, Text(label), null))).Data!).Id;
        var (draft, posted, approved) = (await Option("草稿"), await Option("已過帳"), await Option("已核准"));
        var (closed, far, done) = (await Option("已結案"), await Option("遠"), await Option("完成"));
        var date = await MustAdd(key, FieldType.Date, new FieldConfig { DefaultToday = true }, "過帳日");
        var place = await MustAdd(key, FieldType.Text, label: "倉庫");
        var note = await MustAdd(key, FieldType.Text, label: "備註");
        var approver = await MustAdd(key, FieldType.Text, label: "核准人");
        var toClosed = await MustAdd(key, FieldType.Integer, label: "結案量");
        var toDone = await MustAdd(key, FieldType.Integer, label: "完成量");
        (await Send(new ActivateModuleRequest(key))).IsSuccess.Should().BeTrue();
        var saved = await Send(new SaveWorkflowRequest(key, new WorkflowInput(status.Id, draft,
            [new(draft, lockDraft), new(posted), new(approved), new(closed), new(far), new(done)],
            [new(draft, posted, postGroups ?? []), new(draft, approved, []), new(approved, far, []),
                .. lockDraft ? new List<WorkflowTransition>() : [new(draft, closed, []), new(posted, done, [])]])));
        saved.IsSuccess.Should().BeTrue(Dump(saved));
        await DeclareAsync(key, (draft, approved), (draft, closed, toClosed.Id), (posted, done, toDone.Id));
        return new Flow(key, await Title(key), status.Id, draft, posted, approved, closed, far, done,
            date.Id, place.Id, note.Id, approver.Id, toClosed.Id, toDone.Id);
    }

    /// <summary>設計器存不了的設定直接寫進資料列：自動轉移只能由套件定義（欄位填 1 以上就轉），送簽的轉移要先有簽核流程。</summary>
    private async Task DeclareAsync(string module, (long From, long To) approval, params (long From, long To, long Field)[] autos)
    {
        var id = (await Detail(module)).Id;
        Db.Context.ChangeTracker.Clear();
        var wf = await Db.Context.Set<Workflow>().SingleAsync(w => w.ModuleId == id);
        wf.Transitions = [.. wf.Transitions.Select(t => autos.FirstOrDefault(a => a.From == t.From && a.To == t.To) is { Field: > 0 } a
            ? t with { Auto = new AutoTransitionRule(null, AutoTransitionRule.All, a.Field, AutoTransitionRule.Gte, null, 1) }
            : (t.From, t.To) == approval ? t with { Approval = new TransitionApproval(true) } : t)];
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();
    }

    private static RuleInput Rule(RuleKind kind, string condition, long field, string? message = null) =>
        new(kind, J(condition), [$"field:{field}"], null, message is null ? null : Text(message), true);

    private static string When(Flow f, long state) => $"{{\"all\":[{{\"field\":{f.Status},\"op\":\"eq\",\"value\":\"{Opt(state)}\"}}]}}";

    private async Task Rules(Flow f, params RuleInput[] rules)
    {
        var r = await Send(new SaveRulesRequest(f.Key, [.. rules]));
        r.IsSuccess.Should().BeTrue(Dump(r));
    }

    /// <summary>備註在草稿時只能空白或 ok：填別的值，建立那一步存不進去。</summary>
    private static RuleInput NoteOnlyAfterDraft(Flow f) => Rule(RuleKind.Validation,
        $"{{\"any\":[{{\"field\":{f.Status},\"op\":\"ne\",\"value\":\"{Opt(f.Draft)}\"}},{{\"field\":{f.Note},\"op\":\"isEmpty\"}},{{\"field\":{f.Note},\"op\":\"eq\",\"value\":\"ok\"}}]}}",
        f.Note, "草稿時備註要空白");

    private async Task<Dictionary<string, string[]>> RowError(Flow f, params string[] lines)
    {
        var errors = (await Preview(f.Key, lines)).Errors;
        errors.Should().ContainSingle();
        var committed = await Import(f.Key, lines);
        committed.IsInvalid.Should().BeTrue(Dump(committed));
        committed.Errors.Keys.Should().BeEquivalentTo(errors[0].Errors.Keys.Select(k => $"rows[{errors[0].Line}].{k}"), "預覽和確認報同樣的錯");
        Records(f.Key).Should().BeEmpty();
        return errors[0].Errors;
    }

    [Fact]
    public async Task TIM03_1_status_in_the_file_creates_then_transitions_in_two_history_steps()
    {
        var f = await BuildFlow("it1");
        await Rules(f, Rule(RuleKind.Required, When(f, f.Posted), f.PostDate));

        await MustImport(f.Key, $"{K(f.Title)},狀態,過帳日", "a,已過帳,2026-11-02");

        var r = Records(f.Key).Single();
        Value(r, f.Status).Should().Be(Opt(f.Posted));
        Value(r, f.PostDate).Should().Be("2026-11-02");
        var history = Db.Context.Set<RecordHistory>().AsNoTracking().Where(h => h.RecordId == r.Id).ToList();
        history.Should().ContainSingle(h => h.Operation == RecordHistoryOperation.Create);
        history.Should().ContainSingle(h => h.Operation == RecordHistoryOperation.Update).Which.FieldId.Should().Be(f.Status, "過帳日在建立那一步就存了");
        history.Should().OnlyContain(h => h.Cause == HistoryCauses.Import);
    }

    [Theory]
    [InlineData("已核准", "轉到「已核准」要送簽，請先匯入再到單據送簽")]
    [InlineData("遠", "匯入只能從「草稿」直接轉到下一個狀態")]
    [InlineData("已結案", "匯入只能從「草稿」直接轉到下一個狀態")]
    [InlineData("不存在", "找不到選項「不存在」")]
    public async Task TIM03_2_unreachable_status_is_reported_in_the_preview(string state, string message)
    {
        var f = await BuildFlow("it2");
        (await RowError(f, $"{K(f.Title)},狀態", $"a,{state}"))[K(f.Status)].Should().Equal(message);
    }

    [Fact]
    public async Task TIM03_3_field_required_by_the_target_status_is_reported_in_the_preview()
    {
        var f = await BuildFlow("it3");
        await Rules(f, Rule(RuleKind.Required, When(f, f.Posted), f.Place), Rule(RuleKind.Required, When(f, f.Posted), f.Note));
        var errors = await RowError(f, $"{K(f.Title)},狀態,倉庫", "a,已過帳,");
        errors.Keys.Should().BeEquivalentTo(K(f.Place), K(f.Note));
        await MustImport(f.Key, $"{K(f.Title)},狀態,倉庫", "a,草稿,", "b,,");
    }

    /// <summary>權限不變式：沒有修改權、不在轉移群組、狀態欄唯讀的人，填了下一個狀態一律報沒有權限；留空或填初始狀態照常新增。</summary>
    [Theory]
    [InlineData("noEdit")]
    [InlineData("otherGroup")]
    [InlineData("readOnlyStatus")]
    public async Task TIM03_4_5_without_the_right_to_transition_the_row_is_refused_but_drafts_still_import(string who)
    {
        var f = await BuildFlow("it4", who == "otherGroup" ? [AnyGroupId()] : null);
        await GrantModuleAsync(f.Key, User, who == "noEdit" ? AddOnly : AddEdit, DataScope.All);
        if (who == "readOnlyStatus") await ReadOnlyForUserAsync(f.Key, f.Status);
        As(User);

        (await RowError(f, $"{K(f.Title)},狀態", "a,已過帳"))[K(f.Status)].Should().Equal("你沒有權限執行這個狀態轉移");
        (await RowError(f, $"{K(f.Title)},狀態", "a,不存在"))[K(f.Status)].Should().Equal("找不到選項「不存在」");
        (await MustImport(f.Key, $"{K(f.Title)},狀態", "a,", "b,草稿")).Created.Should().Be(2);
        Records(f.Key).Should().OnlyContain(r => Value(r, f.Status) == Opt(f.Draft));
    }

    [Fact]
    public async Task TIM03_5_hidden_status_column_stays_unknown()
    {
        var f = await BuildFlow("it5");
        await GrantModuleAsync(f.Key, User, AddEdit, DataScope.All, f.Status);
        As(User);
        var p = await Preview(f.Key, $"{K(f.Title)},狀態", "a,已過帳", "b,不存在");
        p.Errors.Should().BeEmpty();
        p.Columns[1].IgnoredReason.Should().Be(ImportPlanner.UnknownColumn);
    }

    [Fact]
    public async Task TIM03_6_date_in_the_file_beats_the_default_even_with_an_event_on_create()
    {
        var f = await BuildFlow("it6");
        await NewModule("it6-log");
        var logged = await MustAdd("it6-log", FieldType.Date, label: "日期");
        await Send(new ActivateModuleRequest("it6-log"));
        await AddEvent(Event("it6-new", f.Key, OnCreate, Create("log", "it6-log", null, Const(await Title("it6-log"), "\"x\""), FromHeader(logged.Id, f.PostDate))));

        await MustImport(f.Key, $"{K(f.Title)},狀態,過帳日", "a,已過帳,2026-11-30");

        Value(Records(f.Key).Single(), f.PostDate).Should().Be("2026-11-30");
        Value(Records("it6-log").Single(), logged.Id).Should().Be("2026-11-30");
    }

    [Fact]
    public async Task TIM03_7_status_made_read_only_by_a_rule_is_refused_instead_of_left_as_draft()
    {
        var f = await BuildFlow("it7");
        await Rules(f, Rule(RuleKind.ReadOnly, When(f, f.Draft), f.Status));
        (await RowError(f, $"{K(f.Title)},狀態", "a,已過帳"))[K(f.Status)].Should().Equal("你沒有權限執行這個狀態轉移");
    }

    [Fact]
    public async Task TIM03_8_new_record_outside_the_edit_scope_is_a_permission_error_on_the_row()
    {
        var f = await BuildFlow("it8");
        var person = await MustAdd(f.Key, FieldType.User, label: "負責人");
        await GrantModuleAsync(f.Key, User, AddEdit, DataScope.All);
        await OwnEditAsync(f.Key);
        var subject = await Send(new SetModuleSubjectRequest(f.Key, person.Id, null));
        subject.IsSuccess.Should().BeTrue(Dump(subject));
        As(User);

        (await Preview(f.Key, $"{K(f.Title)},狀態,負責人", "a,已過帳,admin")).Errors.Should().BeEmpty("要記錄存在才算得出來");
        var r = await Import(f.Key, $"{K(f.Title)},狀態,負責人", $"mine,已過帳,{User}", "a,已過帳,admin");

        r.IsInvalid.Should().BeTrue(Dump(r));
        r.Errors[$"rows[3].{K(f.Status)}"].Should().Equal("你沒有權限執行這個狀態轉移");
        Records(f.Key).Should().BeEmpty();
    }

    [Fact]
    public async Task TIM03_9_hidden_field_required_by_the_target_status_is_never_mentioned()
    {
        var f = await BuildFlow("it9");
        await Rules(f, Rule(RuleKind.Required, When(f, f.Posted), f.Approver, "核准人一定要填"));
        await GrantModuleAsync(f.Key, User, AddEdit, DataScope.All, f.Approver);
        As(User);
        (await Preview(f.Key, $"{K(f.Title)},狀態", "a,已過帳")).Errors.Should().BeEmpty();
        await MustImport(f.Key, $"{K(f.Title)},狀態", "a,已過帳");
        Value(Records(f.Key).Single(), f.Status).Should().Be(Opt(f.Posted));
    }

    [Fact]
    public async Task TIM03_10_TIM06b_date_in_a_locked_period_is_reported_in_the_preview_with_the_line()
    {
        var f = await BuildFlow("it10");
        var group = new PeriodLockGroup { Code = "it10", NameI18n = Text("測試月結"), LockedThrough = new DateOnly(2026, 10, 31), AllowOpenRecords = true };
        Db.Context.Add(group);
        await Db.Context.SaveForTestsAsync();
        Db.Context.Add(new PeriodLockMember { GroupId = group.Id, ModuleId = (await Detail(f.Key)).Id, DateFieldId = f.PostDate });
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();
        (await RowError(f, $"{K(f.Title)},狀態,過帳日", "a,已過帳,2026-10-20"))[K(f.PostDate)].Single().Should().Contain("測試月結");
    }

    [Fact]
    public async Task TIM03_11_field_locked_while_draft_keeps_the_value_from_the_file()
    {
        var f = await BuildFlow("it11");
        await Rules(f, Rule(RuleKind.Required, When(f, f.Posted), f.Place), Rule(RuleKind.ReadOnly, When(f, f.Draft), f.Place));
        await NewModule("it11-log", activate: true);
        await AddEvent(Event("it11-new", f.Key, OnCreate, Create("log", "it11-log", null, FromHeader(await Title("it11-log"), f.Place))));

        await MustImport(f.Key, $"{K(f.Title)},狀態,倉庫", "a,已過帳,主倉");

        Value(Records(f.Key).Single(), f.Place).Should().Be("主倉");
        Records("it11-log").Single().Title.Should().Be("主倉");
    }

    [Fact]
    public async Task TIM03_12_scope_field_required_only_by_the_target_status_is_sent_when_creating()
    {
        var f = await BuildFlow("it12");
        var person = await MustAdd(f.Key, FieldType.User, label: "負責人");
        await Rules(f, Rule(RuleKind.Required, When(f, f.Posted), person.Id));
        await GrantModuleAsync(f.Key, User, AddEdit, DataScope.Own);
        (await Send(new SetModuleSubjectRequest(f.Key, person.Id, null))).IsSuccess.Should().BeTrue();
        As(User);
        await MustImport(f.Key, $"{K(f.Title)},狀態,負責人", $"a,已過帳,{User}");

        // T-IM06b：超出寫入範圍的列報在那一列、整批不寫
        var outside = await Import(f.Key, $"{K(f.Title)},負責人", $"b,{User}", "c,admin");
        outside.IsInvalid.Should().BeTrue(Dump(outside));
        outside.Errors.Keys.Should().BeEquivalentTo($"rows[3].{K(person.Id)}", $"rows[3].{RecordValueProcessor.RecordErrorKey}");
        Records(f.Key).Should().ContainSingle();
    }

    [Fact]
    public async Task TIM03_13_cell_that_only_fits_the_target_status_is_sent_with_the_transition()
    {
        var f = await BuildFlow("it13");
        await Rules(f, NoteOnlyAfterDraft(f));
        await MustImport(f.Key, $"{K(f.Title)},狀態,備註", "a,已過帳,急件");
        Value(Records(f.Key).Single(), f.Note).Should().Be("急件");
    }

    [Fact]
    public async Task TIM03_13_cell_that_fits_neither_step_is_reported_not_dropped()
    {
        var f = await BuildFlow("it14");
        await Rules(f, NoteOnlyAfterDraft(f), Rule(RuleKind.ReadOnly, When(f, f.Draft), f.Note));
        (await RowError(f, $"{K(f.Title)},狀態,備註", "a,已過帳,急件"))[K(f.Note)].Should().Equal("草稿時備註要空白");
    }

    [Fact]
    public async Task TIM03_read_only_initial_state_still_transitions()
    {
        var f = await BuildFlow("it15", lockDraft: true);
        await Rules(f, Rule(RuleKind.Required, When(f, f.Posted), f.Place));
        await MustImport(f.Key, $"{K(f.Title)},狀態,倉庫", "a,已過帳,主倉");
        Value(Records(f.Key).Single(), f.Status).Should().Be(Opt(f.Posted));
    }

    [Fact]
    public async Task TIM03_automatic_transitions_after_create_or_after_the_step()
    {
        var f = await BuildFlow("it16");
        var header = $"{K(f.Title)},狀態,結案量,完成量";

        // 轉到已過帳後又被帶到完成
        await MustImport(f.Key, header, "a,已過帳,,1");
        Value(Records(f.Key).Single(), f.Status).Should().Be(Opt(f.Done));
        // 建立後自動變成別的狀態
        var moved = await Import(f.Key, header, "b,已過帳,,", "c,已過帳,1,");
        moved.IsConflict.Should().BeTrue(Dump(moved));
        moved.Code.Should().Be(MessageText.ImportTransitionAutoMoved);
        moved.Message.Should().Be("第 3 行：建立後狀態已自動變成「已結案」，不能再轉到「已過帳」，請把狀態欄留空（後面的列還沒檢查）");
        Records(f.Key).Should().ContainSingle();
    }

    /// <summary>自動轉移的目標不能另有手動入口，所以建立後就已經是目標狀態只會來自事件回寫：新增 → 記一筆 → 那一筆把原單改成已過帳。</summary>
    private async Task PostOnCreate(Flow f)
    {
        var log = $"{f.Key}-log";
        await NewModule(log);
        var origin = await MustAdd(log, FieldType.Reference, RefTo(f.Key), "原單");
        await Send(new ActivateModuleRequest(log));
        await AddEvent(Event($"{f.Key}-new", f.Key, OnCreate, Create("log", log, null, Const(await Title(log), "\"x\""),
            new EventSet(origin.Id, new EventFrom("header", 0, Row: true), null, null, false))));
        await AddEvent(Event($"{f.Key}-back", log, OnCreate, UpdateVia("post", f.Key, origin.Id, Const(f.Status, $"\"{Opt(f.Posted)}\""))));
    }

    /// <summary>
    /// 權限不變式：填了下一個狀態的列，建立後不管停在起始狀態、已被事件帶到目標、還是被自動轉移帶到別的狀態，
    /// 不在匯入者修改範圍內的一律是同一個錯，不成功、也不說出目前狀態。
    /// </summary>
    [Theory]
    [InlineData("initial")]
    [InlineData("target")]
    [InlineData("other")]
    public async Task TIM03_8_edit_scope_is_checked_wherever_the_new_record_ended_up(string state)
    {
        var f = await BuildFlow("it19");
        var person = await MustAdd(f.Key, FieldType.User, label: "負責人");
        if (state == "target") await PostOnCreate(f);
        await GrantModuleAsync(f.Key, User, AddEdit, DataScope.All);
        await OwnEditAsync(f.Key);
        (await Send(new SetModuleSubjectRequest(f.Key, person.Id, null))).IsSuccess.Should().BeTrue();
        As(User);

        var r = await Import(f.Key, $"{K(f.Title)},狀態,負責人,結案量", $"a,已過帳,admin,{(state == "other" ? "1" : "")}");

        r.IsInvalid.Should().BeTrue(Dump(r));
        r.Errors.Keys.Should().BeEquivalentTo($"rows[2].{K(f.Status)}", "rows[2]._record");
        r.Errors[$"rows[2].{K(f.Status)}"].Should().Equal("你沒有權限執行這個狀態轉移");
        Records(f.Key).Should().BeEmpty();
        if (state == "target") await MustImport(f.Key, $"{K(f.Title)},狀態,負責人", $"mine,已過帳,{User}");
    }

    /// <summary>能改、但讀不到這筆的人，錯誤訊息不說出它目前的狀態。</summary>
    [Fact]
    public async Task TIM03_8_current_state_is_not_told_to_someone_who_cannot_read_the_record()
    {
        var f = await BuildFlow("it20");
        var person = await MustAdd(f.Key, FieldType.User, label: "負責人");
        await GrantModuleAsync(f.Key, User, AddEdit, DataScope.All);
        await OwnEditAsync(f.Key, read: DataScope.Own, edit: DataScope.All);
        (await Send(new SetModuleSubjectRequest(f.Key, person.Id, null))).IsSuccess.Should().BeTrue();
        As(User);
        var header = $"{K(f.Title)},狀態,負責人,結案量";

        var hidden = await Import(f.Key, header, "a,已過帳,admin,1");
        hidden.IsInvalid.Should().BeTrue(Dump(hidden));
        Dump(hidden).Should().NotContain("已結案");
        (await Import(f.Key, header, $"a,已過帳,{User},1")).Code.Should().Be(MessageText.ImportTransitionAutoMoved, "自己的看得到");
    }

    /// <summary>
    /// 不變式：檔案有填的格子，匯入後就是那個值；空白的格子照存檔一樣帶入。帶入的來源要到轉移那一步才存得進去時也一樣
    /// （<paramref name="by"/>：參照帶值、帶值鏈、查表）。
    /// </summary>
    [Theory]
    [InlineData("fill")]
    [InlineData("chain")]
    [InlineData("lookup")]
    public async Task TIM03_14_source_deferred_to_the_transition_never_overwrites_a_filled_cell(string by)
    {
        var (f, level) = await DeferredSource("it21", by);
        var header = $"{K(f.Title)},狀態,{(by == "lookup" ? "備註" : "客戶")},等級";

        await MustImport(f.Key, header, "a,已過帳,甲,B", "b,已過帳,甲,");

        Records(f.Key).Select(r => Value(r, level)).Should().Equal("B", "A");
    }

    /// <summary>鎖定帶值的目的欄位一定是唯讀：檔案有這一欄時預覽就說明整欄略過，不是收下再換掉。</summary>
    [Fact]
    public async Task TIM03_14_column_filled_by_a_locked_fill_is_skipped_with_a_reason()
    {
        var (f, level) = await DeferredSource("it22", "lock");
        var header = $"{K(f.Title)},狀態,客戶,等級";

        (await Preview(f.Key, header, "a,已過帳,甲,B")).Columns.Single(c => c.Header == "等級").IgnoredReason.Should().Be(ImportPlanner.ReadOnlyColumn);
        await MustImport(f.Key, header, "a,已過帳,甲,B");

        Value(Records(f.Key).Single(), level).Should().Be("A");
    }

    /// <summary>等級由客戶（或備註）帶入，過帳時必填；草稿時客戶與備註只能空白，所以那一格要留到轉移才送。</summary>
    private async Task<(Flow Flow, long Level)> DeferredSource(string p, string by)
    {
        await NewModule($"{p}-src");
        var source = await MustAdd($"{p}-src", FieldType.Text, label: "等級");
        await Send(new ActivateModuleRequest($"{p}-src"));
        var sourceTitle = await Title($"{p}-src");
        await MustImport($"{p}-src", $"{K(sourceTitle)},等級", "甲,A");
        var f = await BuildFlow(p);
        var level = await MustAdd(f.Key, FieldType.Text, by == "lock" ? new FieldConfig { ReadOnly = true } : null, "等級");
        var config = RefTo($"{p}-src");
        if (by is "fill" or "lock") config = config with { Fill = new FillConfig(by == "lock" ? FillConfig.Lock : FillConfig.Default, [new FillMapping(source.Id, level.Id)]) };
        var customer = await MustAdd(f.Key, FieldType.Reference, config, "客戶");
        if (by is "chain" or "lookup")
        {
            // 帶值鏈與查表只能由套件定義，設計器存不了
            var srcModule = (await Detail($"{p}-src")).Id;
            Db.Context.ChangeTracker.Clear();
            var field = await Db.Context.Set<Field>().SingleAsync(x => x.Id == level.Id);
            field.Config = by == "chain"
                ? field.Config with { DefaultChain = [new DefaultChainLink(customer.Id, false, source.Id)] }
                : field.Config with { Lookup = new LookupConfig(srcModule, [new LookupMatchItem(sourceTitle, f.Note, null, false, null)], null, source.Id, null, null, null, false, false) };
            await Db.Context.SaveForTestsAsync();
            Db.Context.ChangeTracker.Clear();
        }
        string EmptyWhileDraft(long field) => $"{{\"any\":[{{\"field\":{f.Status},\"op\":\"ne\",\"value\":\"{Opt(f.Draft)}\"}},{{\"field\":{field},\"op\":\"isEmpty\"}}]}}";
        await Rules(f, Rule(RuleKind.Validation, EmptyWhileDraft(customer.Id), customer.Id, "草稿時客戶要空白"),
            Rule(RuleKind.Validation, EmptyWhileDraft(f.Note), f.Note, "草稿時備註要空白"), Rule(RuleKind.Required, When(f, f.Posted), level.Id));
        return (f, level.Id);
    }

    /// <summary>變更原因是存檔時另外問的，檔案沒有地方填：預覽就說明，不留到確認才失敗。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TIM03_2_transition_that_asks_for_a_reason_is_refused_up_front(bool reasonRequired)
    {
        var status = new Field { Id = 9, Type = FieldType.Enum, Options = [new FieldOption { Id = 1, LabelI18n = Text("草稿") }, new FieldOption { Id = 2, LabelI18n = Text("變更中") }] };
        var step = new WorkflowTransition(1, 2, []);
        var module = new Module
        {
            Key = "m", Blocks = [new Block { Fields = [status] }],
            Workflow = new Workflow { StatusFieldId = 9, InitialOptionId = 1, States = [new WorkflowState(1), new WorkflowState(2, Amending: new AmendingFlag(reasonRequired))], Transitions = [step] },
        };
        var access = new ImportStatusAccess(new EffectivePermissions(new HashSet<PermissionAction>(), DataScope.All, RecordScope.All, new HashSet<long>(), new HashSet<long>(), new HashSet<long>(), User), [step]);

        ImportStatusPlanner.Reject(module, access, 2)?.Key.Should().Be(reasonRequired ? "ImportTransitionNeedsReason" : null);
        (ImportStatusPlanner.Reject(module, access, 2) is null).Should().Be(!reasonRequired);
    }

    [Fact]
    public async Task TIM03_record_already_moved_to_the_target_by_an_event_is_a_success()
    {
        var f = await BuildFlow("it18");
        await PostOnCreate(f);

        await MustImport(f.Key, $"{K(f.Title)},狀態", "a,已過帳", "b,");

        Records(f.Key).Should().HaveCount(2).And.OnlyContain(r => Value(r, f.Status) == Opt(f.Posted));
    }

    [Fact]
    public async Task TIM03b_blank_cells_take_defaults_and_reference_fill_like_the_form()
    {
        await NewModule("it17-src");
        var level = await MustAdd("it17-src", FieldType.Text, label: "等級");
        await Send(new ActivateModuleRequest("it17-src"));
        await MustImport("it17-src", $"{K(await Title("it17-src"))},等級", "甲,A");
        await NewModule("it17");
        var auto = await MustAdd("it17", FieldType.Text, label: "帶入等級");
        var source = await MustAdd("it17", FieldType.Reference,
            RefTo("it17-src") with { Fill = new FillConfig(FillConfig.Default, [new FillMapping(level.Id, auto.Id)]) }, "來源");
        var date = await MustAdd("it17", FieldType.Date, new FieldConfig { DefaultToday = true }, "日期");
        await Send(new ActivateModuleRequest("it17"));

        await MustImport("it17", $"{K(await Title("it17"))},來源,帶入等級,日期", "a,甲,,", "b,甲,B,2026-11-01");

        var rows = Records("it17");
        (Value(rows[0], auto.Id), Value(rows[0], date.Id)).Should().Be(("A", "2026-11-04"));
        (Value(rows[1], auto.Id), Value(rows[1], date.Id)).Should().Be(("B", "2026-11-01"));
        Value(rows[0], source.Id).Should().NotBeNull();
    }

    private async Task ReadOnlyForUserAsync(string module, long field)
    {
        var groupId = Db.Context.Set<PermissionGroup>().AsNoTracking().Single(g => g.Key == $"{module}-{User}").Id;
        var existing = (ModulePermissionsResponse)(await Send(new Application.Dynamic.PermissionService.Queries.GetModulePermissions.GetModulePermissionsRequest(module))).Data!;
        var saved = await Send(new Application.Dynamic.PermissionService.Commands.SaveModulePermissions.SaveModulePermissionsRequest(module,
            new ModulePermissionsDto([.. existing.Groups], existing.Users, [.. existing.Fields, new FieldPermissionDto(field, groupId, FieldAccess.ReadOnly)], existing.Options)));
        saved.IsSuccess.Should().BeTrue(Dump(saved));
    }

    /// <summary>逐動作範圍（共用主檔才有，設計器存不了）：新增是全部；預設讀取全部、修改只有本人。</summary>
    private async Task OwnEditAsync(string module, DataScope read = DataScope.All, DataScope edit = DataScope.Own)
    {
        var id = (await Detail(module)).Id;
        var group = Db.Context.Set<PermissionGroup>().AsNoTracking().Single(g => g.Key == $"{module}-{User}").Id;
        foreach (var (action, scope) in new[] { (PermissionAction.Read, read), (PermissionAction.Add, DataScope.All), (PermissionAction.Edit, edit) })
            Db.Context.Add(new ModuleActionScope { ModuleId = id, GroupId = group, Action = action, Scope = scope });
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();
    }

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        Db.Context.Add(new AppUser { UserId = User, DisplayName = "匯入測試員" });
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();
    }
}
