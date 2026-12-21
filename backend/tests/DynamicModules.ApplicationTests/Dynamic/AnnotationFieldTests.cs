using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Behaviors;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Application.Dynamic.FieldService.Commands.AddOption;
using DynamicModules.Application.Dynamic.FieldService.Queries.GetAnnotationEligibility;
using DynamicModules.Application.Dynamic.ModuleService.Commands.ActivateModule;
using DynamicModules.Application.Dynamic.ModuleService.Data;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.DeleteRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecordHistory;
using DynamicModules.Application.Dynamic.WorkflowService.Commands.SaveWorkflow;
using DynamicModules.Application.Dynamic.WorkflowService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// 入帳後仍可補的註記欄位（fl1 F-01，T-AN1～T-AN8、T-AN18）：測試套件「單據」（金額、備註、可補的「已歸檔」、公式金額兩倍、
/// 狀態 草稿 → 已過帳 → 作廢（唯讀）），過帳事件建一筆「分錄」；第二個不相干的「出貨」模組有自己的事件與可補欄位「簽回」。
/// 被測程式碼不知道這些業務名詞；全程不開任何應用程式（空系統，鐵則 4）。
/// </summary>
public class AnnotationFieldTests : EffectsTestBase
{
    protected override bool ScopePerRequest => true;

    private sealed record Rig(
        string Doc, string Log, long Title, long Amount, long Note, long Filed, long X2, long Status, long Draft, long Posted, long Void,
        long LogTitle, long LogAmount);

    private static Dictionary<string, JsonElement?> Vals(params (long Field, string Json)[] v) =>
        v.ToDictionary(x => K(x.Field), x => (JsonElement?)J(x.Json));

    private async Task<ServiceResult> Run(IRequest<ServiceResult> request)
    {
        var result = await Send(request);
        if (!result.IsSuccess) Db.Context.ChangeTracker.Clear();
        return result;
    }

    private async Task<long> OptionAsync(long fieldId, string label) =>
        ((OptionResponse)(await Send(new AddOptionRequest(fieldId, Text(label), null))).Data!).Id;

    private async Task<Rig> BuildAsync(string p)
    {
        await NewModule($"{p}-doc");
        var amount = await MustAdd($"{p}-doc", FieldType.Decimal, label: "金額");
        var note = await MustAdd($"{p}-doc", FieldType.Text, label: "備註");
        var filed = await MustAdd($"{p}-doc", FieldType.Boolean, new FieldConfig { EditableAfterBooking = true }, "已歸檔");
        var x2 = await MustAdd($"{p}-doc", FieldType.Formula, new FieldConfig { Formula = $"{{{amount.Id}}} * 2", ResultType = "number" }, "金額兩倍");
        var status = await MustAdd($"{p}-doc", FieldType.Enum, label: "狀態");
        var draft = await OptionAsync(status.Id, "草稿");
        var posted = await OptionAsync(status.Id, "已過帳");
        var @void = await OptionAsync(status.Id, "作廢");
        (await Send(new ActivateModuleRequest($"{p}-doc"))).IsSuccess.Should().BeTrue();
        (await Send(new SaveWorkflowRequest($"{p}-doc", new WorkflowInput(status.Id, draft,
            [new WorkflowState(draft), new WorkflowState(posted), new WorkflowState(@void, true)],
            [new WorkflowTransition(draft, posted, []), new WorkflowTransition(posted, @void, [])])))).IsSuccess.Should().BeTrue();

        await NewModule($"{p}-log");
        var logAmount = await MustAdd($"{p}-log", FieldType.Decimal, label: "金額");
        (await Send(new ActivateModuleRequest($"{p}-log"))).IsSuccess.Should().BeTrue();
        var logTitle = (await Detail($"{p}-log")).TitleFieldId!.Value;
        var made = await Send(new CreateEventRequest(Event($"{p}-post", $"{p}-doc", OnTransition(posted),
            Create("post", $"{p}-log", null, Const(logTitle, "\"x\""), FromHeader(logAmount.Id, amount.Id)))));
        made.IsCreated.Should().BeTrue(made.Message + string.Join(";", made.Errors.Select(e => e.Key + e.Value[0])));
        return new Rig($"{p}-doc", $"{p}-log", (await Detail($"{p}-doc")).TitleFieldId!.Value, amount.Id, note.Id, filed.Id, x2.Id,
            status.Id, draft, posted, @void, logTitle, logAmount.Id);
    }

    private async Task<DynamicRecordResponse> Reload(long id) => (DynamicRecordResponse)(await Send(new GetRecordRequest(id))).Data!;

    private IReadOnlyDictionary<string, JsonElement?> Stored(long id) =>
        RecordValueProcessor.Parse(Db.Context.Set<DynamicModules.Domain.Entities.Dynamic.Record>().AsNoTracking().Single(r => r.Id == id).ValuesJson);

    private int CountOf(string module) =>
        Db.Context.Set<DynamicModules.Domain.Entities.Dynamic.Record>().AsNoTracking().Count(r => !r.DeleteFlag && r.ModuleId == Db.Context.Set<Module>().Single(m => m.Key == module).Id);

    /// <summary>建一張單據並過帳（產生一筆分錄，已記帳）。</summary>
    private async Task<DynamicRecordResponse> PostedAsync(Rig r)
    {
        var created = await Send(new CreateRecordRequest(r.Doc, Vals((r.Title, "\"D1\""), (r.Amount, "10"), (r.Note, "\"原備註\""))));
        created.IsCreated.Should().BeTrue(created.Message + string.Join(";", created.Errors.Select(e => e.Key + e.Value[0])));
        var doc = (DynamicRecordResponse)created.Data!;
        var post = await Send(new UpdateRecordRequest(doc.Id, Vals((r.Status, $"\"{Opt(r.Posted)}\"")), doc.RowVersion));
        post.IsSuccess.Should().BeTrue(post.Message);
        var reloaded = await Reload(doc.Id);
        reloaded.FrozenByEffects.Should().BeTrue();
        return reloaded;
    }

    private static string Errors(ServiceResult r) => r.Message + string.Join(";", r.Errors.Select(e => e.Key + ":" + e.Value[0]));

    [Fact]
    public async Task TAn1_annotation_field_can_change_after_booking_and_is_written_to_history()
    {
        var r = await BuildAsync("an1");
        var doc = await PostedAsync(r);

        var res = await Run(new UpdateRecordRequest(doc.Id, Vals((r.Filed, "true")), doc.RowVersion));

        res.IsSuccess.Should().BeTrue(Errors(res));
        Stored(doc.Id)[K(r.Filed)]!.Value.GetBoolean().Should().BeTrue();
        CountOf(r.Log).Should().Be(1, "補註記不重跑事件");
        var history = (PagedResponse<RecordHistoryResponse>)(await Send(new GetRecordHistoryRequest(doc.Id, 1, 50, "zh-TW"))).Data!;
        history.Items.Should().Contain(h => h.FieldKey == K(r.Filed) && h.Operation == "update");
    }

    [Fact]
    public async Task TAn2_other_fields_stay_locked_with_the_new_message()
    {
        var r = await BuildAsync("an2");
        var doc = await PostedAsync(r);

        var res = await Run(new UpdateRecordRequest(doc.Id, Vals((r.Note, "\"改備註\"")), doc.RowVersion));

        res.IsConflict.Should().BeTrue(Errors(res));
        res.Message.Should().Be("這筆記錄已經產生連動記錄（已記帳），只能變更狀態或補註記欄位；要更正請走轉移狀態與沖銷");
        Stored(doc.Id)[K(r.Note)]!.Value.GetString().Should().Be("原備註");
    }

    [Fact]
    public async Task TAn3_mixing_an_annotation_with_another_field_rejects_the_whole_request()
    {
        var r = await BuildAsync("an3");
        var doc = await PostedAsync(r);

        var res = await Run(new UpdateRecordRequest(doc.Id, Vals((r.Filed, "true"), (r.Amount, "99")), doc.RowVersion));

        res.IsConflict.Should().BeTrue(Errors(res));
        (Stored(doc.Id).GetValueOrDefault(K(r.Filed)) is { ValueKind: JsonValueKind.True }).Should().BeFalse("整筆不寫");
    }

    [Fact]
    public async Task TAn3_status_transition_and_annotation_together_are_both_allowed()
    {
        var r = await BuildAsync("an3b");
        var doc = await PostedAsync(r);

        var res = await Run(new UpdateRecordRequest(doc.Id, Vals((r.Status, $"\"{Opt(r.Void)}\""), (r.Filed, "true")), doc.RowVersion));

        res.IsSuccess.Should().BeTrue(Errors(res));
        Stored(doc.Id)[K(r.Filed)]!.Value.GetBoolean().Should().BeTrue();
    }

    /// <summary>後盾（FactBackstopStage）：別的模組的事件經參照改已記帳單據；只改註記欄位放行，改一般欄位整筆 409 回滾（連觸發的那筆都不留）。</summary>
    [Fact]
    public async Task TAn4_backstop_lets_an_event_write_the_annotation_but_rolls_back_other_fields()
    {
        var r = await BuildAsync("an4");
        var doc = await PostedAsync(r);
        await NewModule("an4-ack");
        var ackRef = await MustAdd("an4-ack", FieldType.Reference, RefTo(r.Doc), "單據");
        var ackKind = await MustAdd("an4-ack", FieldType.Text, label: "種類");
        (await Send(new ActivateModuleRequest("an4-ack"))).IsSuccess.Should().BeTrue();
        var ackTitle = (await Detail("an4-ack")).TitleFieldId!.Value;
        (await Send(new CreateEventRequest(Event("an4-file", "an4-ack", new EventTrigger("create", null, null, null),
            UpdateVia("file", r.Doc, ackRef.Id, Const(r.Filed, "true")))))).IsCreated.Should().BeTrue();

        var ok = await Run(new CreateRecordRequest("an4-ack", Vals((ackTitle, "\"a\""), (ackRef.Id, doc.Id.ToString()), (ackKind.Id, "\"file\""))));
        ok.IsCreated.Should().BeTrue(Errors(ok));
        Stored(doc.Id)[K(r.Filed)]!.Value.GetBoolean().Should().BeTrue();

        (await Send(new CreateEventRequest(Event("an4-note", "an4-ack", new EventTrigger("create", null, null, null),
            UpdateVia("note", r.Doc, ackRef.Id, Const(r.Note, "\"事件改的\"")))))).IsCreated.Should().BeTrue();
        var before = CountOf("an4-ack");
        var blocked = await Run(new CreateRecordRequest("an4-ack", Vals((ackTitle, "\"b\""), (ackRef.Id, doc.Id.ToString()), (ackKind.Id, "\"note\""))));
        blocked.IsConflict.Should().BeTrue(Errors(blocked));
        Stored(doc.Id)[K(r.Note)]!.Value.GetString().Should().Be("原備註");
        CountOf("an4-ack").Should().Be(before, "整筆回滾");
    }

    [Fact]
    public async Task TAn5_booked_record_still_cannot_be_deleted()
    {
        var r = await BuildAsync("an5");
        var doc = await PostedAsync(r);

        var res = await Run(new DeleteRecordRequest(doc.Id, doc.RowVersion));

        res.IsConflict.Should().BeTrue(Errors(res));
        res.Message.Should().Be(EventFactLock.DeleteMessage);

        var file = await MustAdd(r.Doc, FieldType.Attachment, label: "附件");
        using var content = new MemoryStream([1, 2, 3]);
        var upload = await Run(new Application.Dynamic.AttachmentService.UploadAttachmentRequest(doc.Id, file.Id, content, "a.txt", 3));
        upload.IsConflict.Should().BeTrue(Errors(upload));
        upload.MessageKey.Should().Be(MessageText.AttachmentPosted);
    }

    [Fact]
    public async Task TAn6_read_only_state_wins_over_annotation()
    {
        var r = await BuildAsync("an6");
        var doc = await PostedAsync(r);
        (await Run(new UpdateRecordRequest(doc.Id, Vals((r.Status, $"\"{Opt(r.Void)}\"")), doc.RowVersion))).IsSuccess.Should().BeTrue();
        var voided = await Reload(doc.Id);

        var res = await Run(new UpdateRecordRequest(doc.Id, Vals((r.Filed, "true")), voided.RowVersion));

        res.IsInvalid.Should().BeTrue(Errors(res));
        Err(res, RecordValueProcessor.RecordErrorKey).Should().Be("此狀態的單據唯讀，不能補註記欄位");
        (Stored(doc.Id).GetValueOrDefault(K(r.Filed)) is { ValueKind: JsonValueKind.True }).Should().BeFalse();
    }

    private async Task<FieldResponse> FieldOf(string module, long id) =>
        (await Detail(module)).Blocks.SelectMany(b => b.Fields).Single(f => f.Id == id);

    private async Task<ServiceResult> Flag(string module, long id)
    {
        var f = await FieldOf(module, id);
        return await Run(new Application.Dynamic.FieldService.Commands.UpdateField.UpdateFieldRequest(
            f.Id, f.Type, f.Label, f.Config with { EditableAfterBooking = true }, f.BlockId));
    }

    [Fact]
    public async Task TAn7_eligibility_guard_rejects_ineligible_fields_with_the_reason()
    {
        var r = await BuildAsync("an7");
        // 彙總：另一個表頭模組參照單據，單據彙總它的數量
        await NewModule("an7-src");
        var srcRef = await MustAdd("an7-src", FieldType.Reference, RefTo(r.Doc), "單據");
        var srcQty = await MustAdd("an7-src", FieldType.Decimal, label: "數量");
        (await Send(new ActivateModuleRequest("an7-src"))).IsSuccess.Should().BeTrue();
        await MustAdd(r.Doc, FieldType.Rollup, new FieldConfig { Rollup = new RollupConfig(srcRef.Id, RollupFunction.Sum, srcQty.Id, null) }, "合計");
        // 被另一個公式引用（不是 amountX2）的文字欄位
        var memo = await MustAdd(r.Doc, FieldType.Integer, label: "張數");
        await MustAdd(r.Doc, FieldType.Formula, new FieldConfig { Formula = $"{{{memo.Id}}} + 1", ResultType = "number" }, "張數加一");

        var formula = await Flag(r.Doc, r.X2);
        formula.IsInvalid.Should().BeTrue(Errors(formula));
        Err(formula, AnnotationGuardBehavior<object, object>.ConfigKey).Should().Contain("計算或系統欄位");

        var status = await Flag(r.Doc, r.Status);
        Err(status, AnnotationGuardBehavior<object, object>.ConfigKey).Should().Contain("計算或系統欄位");

        var effect = await Flag(r.Doc, r.Amount);
        Err(effect, AnnotationGuardBehavior<object, object>.ConfigKey).Should().Contain("事件、檢查或分錄設定").And.Contain("an7-post");

        var usedByFormula = await Flag(r.Doc, memo.Id);
        Err(usedByFormula, AnnotationGuardBehavior<object, object>.ConfigKey).Should().Contain("被公式「張數加一」引用");

        var rollupSource = await Flag("an7-src", srcQty.Id);
        Err(rollupSource, AnnotationGuardBehavior<object, object>.ConfigKey).Should().Contain("被彙總、查表或帶值設定「合計」引用");

        (await FieldOf(r.Doc, r.Amount)).Config.EditableAfterBooking.Should().BeFalse("整筆回滾");
    }

    [Fact]
    public async Task TAn7_detail_module_fields_cannot_be_annotations()
    {
        var r = await BuildAsync("an7d");
        await NewModule("an7d-line");
        await MustAdd("an7d-line", FieldType.Reference, RefTo(r.Doc, ReferenceRelation.Detail), "表頭");
        var res = await AddField("an7d-line", FieldType.Boolean, new FieldConfig { EditableAfterBooking = true }, "勾");
        if (res.IsSuccess is false) Db.Context.ChangeTracker.Clear();

        res.IsInvalid.Should().BeTrue(Errors(res));
        Err(res, AnnotationGuardBehavior<object, object>.ConfigKey).Should().Be("只有表頭模組的欄位能設為入帳後仍可補");
    }

    [Fact]
    public async Task TAn8_reverse_guard_blocks_new_formulas_and_event_mappings_that_read_an_annotation()
    {
        var r = await BuildAsync("an8");

        var formula = await AddField(r.Doc, FieldType.Formula, new FieldConfig { Formula = $"IF({{{r.Filed}}}, 1, 0)", ResultType = "number" }, "已歸檔數");
        if (!formula.IsSuccess) Db.Context.ChangeTracker.Clear();
        formula.IsInvalid.Should().BeTrue(Errors(formula));
        Err(formula, AnnotationGuardBehavior<object, object>.ReverseKey).Should()
            .Be("欄位「已歸檔」是入帳後仍可補的註記，不能當計算或連動的輸入；要引用請先取消「入帳後仍可補」");

        var flagField = await MustAdd(r.Log, FieldType.Boolean, label: "歸檔");
        var mapped = await Run(new CreateEventRequest(Event("an8-copy", r.Doc, OnTransition(r.Posted),
            Create("copy", r.Log, null, Const(r.LogTitle, "\"y\""), FromHeader(flagField.Id, r.Filed)))));
        mapped.IsInvalid.Should().BeTrue(Errors(mapped));
        Err(mapped, AnnotationGuardBehavior<object, object>.ReverseKey).Should().Contain("要引用請先取消「入帳後仍可補」");

        // 取消勾選隨時可以；之後就能引用
        (await Run(new Application.Dynamic.FieldService.Commands.UpdateField.UpdateFieldRequest(
            r.Filed, FieldType.Boolean, Text("已歸檔"), new FieldConfig(), (await FieldOf(r.Doc, r.Filed)).BlockId))).IsSuccess.Should().BeTrue();
        (await AddField(r.Doc, FieldType.Formula, new FieldConfig { Formula = $"IF({{{r.Filed}}}, 1, 0)", ResultType = "number" }, "已歸檔數"))
            .IsCreated.Should().BeTrue();
    }

    [Fact]
    public async Task Designer_eligibility_query_returns_the_same_reasons()
    {
        var r = await BuildAsync("anq");

        async Task<AnnotationEligibilityResponse> Ask(long? id, FieldType type) =>
            (AnnotationEligibilityResponse)(await Send(new GetAnnotationEligibilityRequest(r.Doc, id, type))).Data!;

        (await Ask(r.Filed, FieldType.Boolean)).Should().Be(new AnnotationEligibilityResponse(true, null));
        (await Ask(r.X2, FieldType.Formula)).Reason.Should().Contain("計算或系統欄位");
        (await Ask(r.Amount, FieldType.Decimal)).Reason.Should().Contain("anq-post");
        (await Ask(null, FieldType.Rollup)).Eligible.Should().BeFalse();
        (await Ask(null, FieldType.Text)).Eligible.Should().BeTrue();
    }

    /// <summary>T-AN18 與鐵則 3：不開任何應用程式，兩個不相干的自建模組（單據、出貨）各自用可補欄位，行為相同。</summary>
    [Fact]
    public async Task TAn18_empty_system_two_unrelated_modules_use_the_same_capability()
    {
        Db.Context.Set<App>().AsNoTracking().Any(a => a.Kind != AppKind.Master).Should().BeFalse("空系統：沒有開任何應用程式");
        var r = await BuildAsync("an18");
        var doc = await PostedAsync(r);
        (await Run(new UpdateRecordRequest(doc.Id, Vals((r.Filed, "true")), doc.RowVersion))).IsSuccess.Should().BeTrue();

        await NewModule("an18-ship");
        var qty = await MustAdd("an18-ship", FieldType.Decimal, label: "數量");
        var pod = await MustAdd("an18-ship", FieldType.Boolean, new FieldConfig { EditableAfterBooking = true }, "簽回");
        (await Send(new ActivateModuleRequest("an18-ship"))).IsSuccess.Should().BeTrue();
        (await Send(new CreateEventRequest(Event("an18-move", "an18-ship", new EventTrigger("create", null, null, null),
            Create("move", r.Log, null, Const(r.LogTitle, "\"m\""), FromHeader(r.LogAmount, qty.Id)))))).IsCreated.Should().BeTrue();
        var shipTitle = (await Detail("an18-ship")).TitleFieldId!.Value;
        var ship = (DynamicRecordResponse)(await Send(new CreateRecordRequest("an18-ship", Vals((shipTitle, "\"S\""), (qty.Id, "3"))))).Data!;
        (await Reload(ship.Id)).FrozenByEffects.Should().BeTrue();

        (await Run(new UpdateRecordRequest(ship.Id, Vals((pod.Id, "true")), ship.RowVersion))).IsSuccess.Should().BeTrue();
        var fresh = await Reload(ship.Id);
        (await Run(new UpdateRecordRequest(ship.Id, Vals((qty.Id, "5")), fresh.RowVersion))).IsConflict.Should().BeTrue();
    }
}
