using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Application.Dynamic.PermissionService.Commands.SaveModulePermissions;
using DynamicModules.Application.Dynamic.PermissionService.Data;
using DynamicModules.Application.Dynamic.ModuleService.Commands.ActivateModule;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecordHistory;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RuleService.Commands.SaveRules;
using DynamicModules.Application.Dynamic.RuleService.Data;
using DynamicModules.Application.Dynamic.WorkflowService.Commands.SaveWorkflow;
using DynamicModules.Application.Dynamic.WorkflowService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using DynamicModules.TestSupport;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>fl1 第三次複審 R1～R3：清空註記、純補註記不改明細、隨狀態必填的豁免只在狀態真的可寫且合法轉移時成立。</summary>
public partial class AnnotationFieldTests
{
    private async Task<IReadOnlyList<RecordHistoryResponse>> HistoryOf(long id) =>
        ((PagedResponse<RecordHistoryResponse>)(await Send(new GetRecordHistoryRequest(id, 1, 200, "zh-TW"))).Data!).Items;

    /// <summary>R1：已記帳的單把日期、文字、多選註記清空，回應、重讀、保存值都清掉（不留舊值），歷程記一筆、版本更新；沒送的註記保持原值。</summary>
    [Fact]
    public async Task R1_clearing_annotations_removes_the_saved_value()
    {
        var r = await BuildAsync("r1c");
        var date = await MustAdd(r.Doc, FieldType.Date, new FieldConfig { EditableAfterBooking = true }, "簽收日");
        var memo = await MustAdd(r.Doc, FieldType.Text, new FieldConfig { EditableAfterBooking = true }, "簽收人");
        var tags = await MustAdd(r.Doc, FieldType.MultiEnum, new FieldConfig { EditableAfterBooking = true }, "標記");
        var tag = await OptionAsync(tags.Id, "甲");
        var doc = await PostedAsync(r);
        var set = await Run(new UpdateRecordRequest(doc.Id, Vals((date.Id, "\"2026-12-20\""), (memo.Id, "\"王小明\""), (tags.Id, $"[\"{Opt(tag)}\"]"), (r.Filed, "true")), doc.RowVersion));
        set.IsSuccess.Should().BeTrue(Errors(set));

        foreach (var (field, empty) in new[] { (date.Id, "null"), (memo.Id, "\"\""), (tags.Id, "[]") })
        {
            var before = await Reload(doc.Id);
            var historyBefore = (await HistoryOf(doc.Id)).Count(h => h.FieldKey == K(field));

            var res = await Run(new UpdateRecordRequest(doc.Id, Vals((field, empty)), before.RowVersion));

            res.IsSuccess.Should().BeTrue(Errors(res));
            var shown = (DynamicRecordResponse)res.Data!;
            IsBlank(shown.Values.GetValueOrDefault(K(field))).Should().BeTrue($"{K(field)} 回應要是清空後的值");
            IsBlank((await Reload(doc.Id)).Values.GetValueOrDefault(K(field))).Should().BeTrue("重讀不留舊值");
            IsBlank(Stored(doc.Id).GetValueOrDefault(K(field))).Should().BeTrue("保存值不留舊值");
            (await HistoryOf(doc.Id)).Count(h => h.FieldKey == K(field)).Should().Be(historyBefore + 1, "清空記一筆歷程");
            RowVersionOf(doc.Id).Should().NotBe(before.RowVersion);
            Stored(doc.Id)[K(r.Filed)]!.Value.GetBoolean().Should().BeTrue("沒送的註記保持原值");
        }
        Stored(doc.Id)[K(r.Amount)]!.Value.GetDecimal().Should().Be(10);
    }

    private static bool IsBlank(JsonElement? v) =>
        v is null or { ValueKind: JsonValueKind.Null } || v is { ValueKind: JsonValueKind.Array } a && a.GetArrayLength() == 0;

    /// <summary>
    /// R2：唯讀狀態（沒有事實鎖）只補註記，明細公式引用表頭公式（{$parent}）時，表頭公式、明細公式都保留保存值，
    /// 明細列版本與歷程不變，也不觸發沒指定監看的更新事件。
    /// </summary>
    [Fact]
    public async Task R2_annotation_only_on_a_read_only_record_does_not_rewrite_detail_rows()
    {
        var r = await BuildAsync("r2w", withEvent: false);
        await NewModule("r2w-line");
        await MustAdd("r2w-line", FieldType.Reference, RefTo(r.Doc, ReferenceRelation.Detail), "表頭");
        var twice = await MustAdd("r2w-line", FieldType.Formula,
            new FieldConfig { Formula = $"{{$parent.{r.X2}}} * 2", ResultType = "number" }, "表頭兩倍的兩倍");
        (await Send(new ActivateModuleRequest("r2w-line"))).IsSuccess.Should().BeTrue();
        var lineTitle = (await Detail("r2w-line")).TitleFieldId!.Value;
        var created = await Send(new CreateRecordRequest(r.Doc, Vals((r.Title, "\"D1\""), (r.Amount, "10")),
            Details: new() { ["r2w-line"] = [new DetailRowInput(null, Vals((lineTitle, "\"L\"")), null)] }));
        created.IsCreated.Should().BeTrue(Errors(created));
        var doc = (DynamicRecordResponse)created.Data!;
        var line = doc.Details!["r2w-line"].Single();
        (await Run(new UpdateRecordRequest(doc.Id, Vals((r.Status, $"\"{Opt(r.Posted)}\"")), RowVersionOf(doc.Id)))).IsSuccess.Should().BeTrue();
        (await Run(new UpdateRecordRequest(doc.Id, Vals((r.Status, $"\"{Opt(r.Closed)}\"")), RowVersionOf(doc.Id)))).IsSuccess.Should().BeTrue();
        // 記帳當時表頭公式是 999、明細照它算成 1998；現在重算會是 20 與 40
        await TamperAsync(doc.Id, K(r.X2), "999");
        await TamperAsync(line.Id, K(twice.Id), "1998");
        (await Run(new CreateEventRequest(Event("r2w-any", r.Doc, new EventTrigger("update", null, null, null),
            Create("any", r.Log, null, Const(r.LogTitle, "\"u\"")))))).IsCreated.Should().BeTrue();
        var lineVersion = RowVersionOf(line.Id);
        var logs = CountOf(r.Log);
        var history = (await HistoryOf(doc.Id)).Count;

        var res = await Run(new UpdateRecordRequest(doc.Id, Vals((r.Filed, "true")), RowVersionOf(doc.Id)));

        res.IsSuccess.Should().BeTrue(Errors(res));
        Stored(doc.Id)[K(r.Filed)]!.Value.GetBoolean().Should().BeTrue();
        Stored(doc.Id)[K(r.X2)]!.Value.GetDecimal().Should().Be(999, "表頭公式不重算");
        Stored(line.Id)[K(twice.Id)]!.Value.GetDecimal().Should().Be(1998, "沒送的明細不因表頭重算而改寫");
        RowVersionOf(line.Id).Should().Be(lineVersion);
        (await HistoryOf(doc.Id)).Count.Should().Be(history + 1, "只多註記那一筆歷程");
        CountOf(r.Log).Should().Be(logs, "只補註記不觸發更新事件");
    }

    /// <summary>R3 夾具：結案（唯讀）可以退回，退回時必填「退回原因」（規則）。</summary>
    private async Task<(long Returned, long Reason)> ReturnableAsync(Rig r)
    {
        var returned = await OptionAsync(r.Status, "已退回");
        var reason = await MustAdd(r.Doc, FieldType.Text, label: "退回原因");
        (await Send(new SaveWorkflowRequest(r.Doc, new WorkflowInput(r.Status, r.Draft,
            [new WorkflowState(r.Draft), new WorkflowState(r.Posted), new WorkflowState(r.Void, true, Cancelled: true), new WorkflowState(r.Closed, true),
                new WorkflowState(returned)],
            [new WorkflowTransition(r.Draft, r.Posted, []), new WorkflowTransition(r.Posted, r.Void, []), new WorkflowTransition(r.Posted, r.Closed, []),
                new WorkflowTransition(r.Closed, returned, [])])))).IsSuccess.Should().BeTrue();
        (await Send(new SaveRulesRequest(r.Doc, [new RuleInput(RuleKind.Required,
            J($"{{\"all\":[{{\"field\":{r.Status},\"op\":\"eq\",\"value\":\"{Opt(returned)}\"}}]}}"), [$"field:{reason.Id}"], null, null, true)])))
            .IsSuccess.Should().BeTrue();
        return (returned, reason.Id);
    }

    /// <summary>R3：唯讀狀態合法轉移，隨狀態必填的原因與註記一起存；沒填原因回 400，什麼都不存。</summary>
    [Fact]
    public async Task R3_legal_transition_saves_the_required_reason_with_the_annotation()
    {
        var r = await BuildAsync("r3a", withEvent: false);
        var (returned, reason) = await ReturnableAsync(r);
        var doc = await UnbookedAsync(r, r.Closed);

        var missing = await Run(new UpdateRecordRequest(doc.Id, Vals((r.Status, $"\"{Opt(returned)}\""), (r.Filed, "true")), doc.RowVersion));
        missing.IsInvalid.Should().BeTrue(Errors(missing) + "：轉移後必填的原因沒填要擋");
        missing.Errors.Should().ContainKey(K(reason));
        Stored(doc.Id)[K(r.Status)]!.Value.GetString().Should().Be(Opt(r.Closed));
        RowVersionOf(doc.Id).Should().Be(doc.RowVersion);

        var ok = await Run(new UpdateRecordRequest(doc.Id, Vals((r.Status, $"\"{Opt(returned)}\""), (reason, "\"客戶退貨\""), (r.Filed, "true")), doc.RowVersion));

        ok.IsSuccess.Should().BeTrue(Errors(ok));
        Stored(doc.Id)[K(r.Status)]!.Value.GetString().Should().Be(Opt(returned));
        Stored(doc.Id)[K(reason)]!.Value.GetString().Should().Be("客戶退貨", "隨狀態必填的欄位要真的存進去");
        Stored(doc.Id)[K(r.Filed)]!.Value.GetBoolean().Should().BeTrue();
    }

    /// <summary>R3：狀態欄位對使用者唯讀（欄位權限），請求的狀態不成立，原因就不算隨狀態必填：原因加註記整筆 409，什麼都不存。</summary>
    [Fact]
    public async Task R3_status_not_writable_gives_no_exemption()
    {
        var r = await BuildAsync("r3p", withEvent: false);
        var (returned, reason) = await ReturnableAsync(r);
        var doc = await UnbookedAsync(r, r.Closed);
        var editors = new PermissionGroup { Key = "r3p-ed", NameI18n = Text("r3p-ed") };
        Db.Context.Add(editors);
        await Db.Context.SaveForTestsAsync();
        Db.Context.Add(new UserGroupMapping { GroupId = editors.Id, UserId = "sales01" });
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();
        (await Send(new SaveModulePermissionsRequest(r.Doc, new ModulePermissionsDto(
            [new GroupPermissionDto(editors.Id, new PrivilegesDto(true, true, true, true, false, false, false), DataScope.All)], [],
            [new FieldPermissionDto(r.Status, editors.Id, FieldAccess.ReadOnly)], [])))).IsSuccess.Should().BeTrue();
        As("sales01");

        var res = await Run(new UpdateRecordRequest(doc.Id, Vals((r.Status, $"\"{Opt(returned)}\""), (reason, "\"偷改\""), (r.Filed, "true")), doc.RowVersion));

        res.IsConflict.Should().BeTrue(Errors(res));
        res.MessageKey.Should().Be(MessageText.ReadOnlyStateMixedEdit);
        As("admin");
        Stored(doc.Id)[K(r.Status)]!.Value.GetString().Should().Be(Opt(r.Closed));
        Stored(doc.Id).ContainsKey(K(reason)).Should().BeFalse();
        (Stored(doc.Id).GetValueOrDefault(K(r.Filed)) is { ValueKind: JsonValueKind.True }).Should().BeFalse("整筆不寫");
        RowVersionOf(doc.Id).Should().Be(doc.RowVersion);
    }

    /// <summary>R3：沒有定義的轉移（從結案直接作廢）不給豁免：原因加註記整筆 409。</summary>
    [Fact]
    public async Task R3_undefined_transition_gives_no_exemption()
    {
        var r = await BuildAsync("r3u", withEvent: false);
        var (_, reason) = await ReturnableAsync(r);
        (await Send(new SaveRulesRequest(r.Doc, [new RuleInput(RuleKind.Required,
            J($"{{\"all\":[{{\"field\":{r.Status},\"op\":\"eq\",\"value\":\"{Opt(r.Void)}\"}}]}}"), [$"field:{reason}"], null, null, true)])))
            .IsSuccess.Should().BeTrue();
        var doc = await UnbookedAsync(r, r.Closed);

        var res = await Run(new UpdateRecordRequest(doc.Id, Vals((r.Status, $"\"{Opt(r.Void)}\""), (reason, "\"偷改\""), (r.Filed, "true")), doc.RowVersion));

        res.IsConflict.Should().BeTrue(Errors(res));
        res.MessageKey.Should().Be(MessageText.ReadOnlyStateMixedEdit);
        Stored(doc.Id)[K(r.Status)]!.Value.GetString().Should().Be(Opt(r.Closed));
        Stored(doc.Id).ContainsKey(K(reason)).Should().BeFalse();
        RowVersionOf(doc.Id).Should().Be(doc.RowVersion);
    }

    /// <summary>R3：規則讓狀態欄位在結案時唯讀，狀態改不了，原因不算隨狀態必填：原因加註記整筆 409。</summary>
    [Fact]
    public async Task R3_status_locked_by_a_rule_gives_no_exemption()
    {
        var r = await BuildAsync("r3r", withEvent: false);
        var (returned, reason) = await ReturnableAsync(r);
        (await Send(new SaveRulesRequest(r.Doc, [
            new RuleInput(RuleKind.Required, J($"{{\"all\":[{{\"field\":{r.Status},\"op\":\"eq\",\"value\":\"{Opt(returned)}\"}}]}}"), [$"field:{reason}"], null, null, true),
            new RuleInput(RuleKind.ReadOnly, J($"{{\"all\":[{{\"field\":{r.Status},\"op\":\"eq\",\"value\":\"{Opt(r.Closed)}\"}}]}}"), [$"field:{r.Status}"], null, null, true)])))
            .IsSuccess.Should().BeTrue();
        var doc = await UnbookedAsync(r, r.Closed);

        var res = await Run(new UpdateRecordRequest(doc.Id, Vals((r.Status, $"\"{Opt(returned)}\""), (reason, "\"偷改\""), (r.Filed, "true")), doc.RowVersion));

        res.IsConflict.Should().BeTrue(Errors(res));
        res.MessageKey.Should().Be(MessageText.ReadOnlyStateMixedEdit);
        Stored(doc.Id)[K(r.Status)]!.Value.GetString().Should().Be(Opt(r.Closed));
        Stored(doc.Id).ContainsKey(K(reason)).Should().BeFalse();
        RowVersionOf(doc.Id).Should().Be(doc.RowVersion);
    }

    /// <summary>新群組（只有 <paramref name="user"/>）對單據的權限；<paramref name="hidden"/> 的欄位對它隱藏。</summary>
    private async Task GrantAsync(Rig r, string user, PrivilegesDto privileges, params long[] hidden)
    {
        var group = new PermissionGroup { Key = $"{r.Doc}-{user}", NameI18n = Text($"{r.Doc}-{user}") };
        Db.Context.Add(group);
        await Db.Context.SaveForTestsAsync();
        Db.Context.Add(new UserGroupMapping { GroupId = group.Id, UserId = user });
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();
        var existing = (ModulePermissionsResponse)(await Send(new Application.Dynamic.PermissionService.Queries.GetModulePermissions.GetModulePermissionsRequest(r.Doc))).Data!;
        var saved = await Run(new SaveModulePermissionsRequest(r.Doc, new ModulePermissionsDto(
            [.. existing.Groups.Where(g => g.GroupId != group.Id), new GroupPermissionDto(group.Id, privileges, DataScope.All)], existing.Users,
            [.. existing.Fields, .. hidden.Select(id => new FieldPermissionDto(id, group.Id, FieldAccess.Hidden))], existing.Options)));
        saved.IsSuccess.Should().BeTrue(Errors(saved));
    }

    private static readonly PrivilegesDto Editor = new(true, true, true, true, false, false, false);
    private static readonly PrivilegesDto Reader = new(true, false, false, false, false, false, false);

    private async Task<DynamicRecordResponse> ReadAs(string user, long id)
    {
        As(user);
        try { return await Reload(id); }
        finally { As("admin"); }
    }

    /// <summary>
    /// R5、R6：編輯等級只給等級不帶原因。系統管理員：草稿 full、結案（唯讀、有可補欄位）limited、作廢（取消類、沒有轉出）none；
    /// 只有讀取權的人不給（null）；回應不再有 annotationsClosed。
    /// </summary>
    [Fact]
    public async Task R5_edit_access_levels_for_editors_and_none_for_readers()
    {
        var r = await BuildAsync("r5l", withEvent: false);
        var draft = (DynamicRecordResponse)(await Send(new CreateRecordRequest(r.Doc, Vals((r.Title, "\"D0\""))))).Data!;
        var closed = await UnbookedAsync(r, r.Closed);
        var voided = await UnbookedAsync(r, r.Void);
        await GrantAsync(r, "sales02", Reader);

        (await Reload(draft.Id)).EditAccess.Should().Be(RecordEditAccess.Full);
        closed.EditAccess.Should().Be(RecordEditAccess.Limited);
        voided.EditAccess.Should().Be(RecordEditAccess.None);
        foreach (var id in new[] { draft.Id, closed.Id, voided.Id })
            (await ReadAs("sales02", id)).EditAccess.Should().BeNull("只有讀取權不給編輯資訊");
        typeof(DynamicRecordResponse).GetProperty("AnnotationsClosed").Should().BeNull("不再有直接還原取消的旗標");
    }

    /// <summary>
    /// R5、R6：狀態欄位看不到、沒有事實鎖。草稿直接取消（取消類）與一般唯讀（結案）兩種：看得到註記時結案 limited、取消 none；
    /// 連註記也看不到時兩張單的回答完全一樣（none），回應不帶狀態機也不帶取消旗標。
    /// </summary>
    [Fact]
    public async Task R6_hidden_status_without_facts_gets_a_level_without_the_reason()
    {
        var r = await BuildAsync("r6h", withEvent: false);
        (await Send(new SaveWorkflowRequest(r.Doc, new WorkflowInput(r.Status, r.Draft,
            [new WorkflowState(r.Draft), new WorkflowState(r.Posted), new WorkflowState(r.Void, true, Cancelled: true), new WorkflowState(r.Closed, true)],
            [new WorkflowTransition(r.Draft, r.Posted, []), new WorkflowTransition(r.Posted, r.Void, []), new WorkflowTransition(r.Posted, r.Closed, []),
                new WorkflowTransition(r.Draft, r.Void, [])])))).IsSuccess.Should().BeTrue();
        var created = (DynamicRecordResponse)(await Send(new CreateRecordRequest(r.Doc, Vals((r.Title, "\"D1\""))))).Data!;
        (await Run(new UpdateRecordRequest(created.Id, Vals((r.Status, $"\"{Opt(r.Void)}\"")), created.RowVersion))).IsSuccess.Should().BeTrue();
        var voided = await Reload(created.Id);
        voided.FrozenByEffects.Should().BeFalse("草稿直接取消，沒有事件事實");
        var closed = await UnbookedAsync(r, r.Closed);
        await GrantAsync(r, "sales01", Editor, r.Status);
        await GrantAsync(r, "sales02", Editor, r.Status, r.Filed);

        var seesNote = (await ReadAs("sales01", closed.Id), await ReadAs("sales01", voided.Id));
        seesNote.Item1.EditAccess.Should().Be(RecordEditAccess.Limited, "結案：一般欄位鎖住，還能補註記");
        seesNote.Item2.EditAccess.Should().Be(RecordEditAccess.None, "取消類：註記也照鎖，狀態看不到也轉不出去");
        seesNote.Item1.Values.Should().NotContainKey(K(r.Status));

        var blind = (await ReadAs("sales02", closed.Id), await ReadAs("sales02", voided.Id));
        blind.Item1.EditAccess.Should().Be(RecordEditAccess.None);
        blind.Item2.EditAccess.Should().Be(blind.Item1.EditAccess, "看不到狀態與註記時，兩張單的回答一樣");
    }

    /// <summary>R5：修改回應同樣只帶編輯等級：補完註記後的回應與重讀一致。</summary>
    [Fact]
    public async Task R5_update_response_carries_the_same_edit_access()
    {
        var r = await BuildAsync("r5u", withEvent: false);
        var closed = await UnbookedAsync(r, r.Closed);

        var res = await Run(new UpdateRecordRequest(closed.Id, Vals((r.Filed, "true")), closed.RowVersion));

        res.IsSuccess.Should().BeTrue(Errors(res));
        ((DynamicRecordResponse)res.Data!).EditAccess.Should().Be(RecordEditAccess.Limited);
        (await Reload(closed.Id)).EditAccess.Should().Be(RecordEditAccess.Limited);
    }
}
