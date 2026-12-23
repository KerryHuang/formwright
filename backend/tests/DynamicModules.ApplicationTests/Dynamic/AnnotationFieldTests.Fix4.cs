using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Application.Dynamic.ModuleService.Commands.ActivateModule;
using DynamicModules.Application.Dynamic.PermissionService.Commands.SaveModulePermissions;
using DynamicModules.Application.Dynamic.PermissionService.Data;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RuleService.Commands.SaveRules;
using DynamicModules.Application.Dynamic.RuleService.Data;
using DynamicModules.Application.Dynamic.WorkflowService.Commands.SaveWorkflow;
using DynamicModules.Application.Dynamic.WorkflowService.Data;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using DynamicModules.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>fl1 第四次複審 M1～M5：隨狀態必填的完整性、被丟棄的狀態輸入不解除快照、隱藏狀態的拒絕訊息、編輯等級的完整條件與時序。</summary>
public partial class AnnotationFieldTests
{
    /// <summary>新群組（只有 <paramref name="user"/>）對單據的權限，另設欄位權限。</summary>
    private async Task<long> GrantFieldsAsync(Rig r, string user, PrivilegesDto privileges, params (long Field, FieldAccess Access)[] fields)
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
            [.. existing.Fields, .. fields.Select(f => new FieldPermissionDto(f.Field, group.Id, f.Access))], existing.Options)));
        saved.IsSuccess.Should().BeTrue(Errors(saved));
        return group.Id;
    }

    private async Task<T> AsUser<T>(string user, Func<Task<T>> act)
    {
        As(user);
        try { return await act(); }
        finally { As("admin"); }
    }

    public enum ReasonLock { Config, Rule, Permission, Hidden }

    /// <summary>
    /// M1 夾具：合法轉移（沒有事實的唯讀結案 → 退回；已記帳的已過帳 → 作廢）進入目標狀態時必填「原因」，原因用 <paramref name="kind"/> 鎖成 sales01 不可寫。
    /// </summary>
    private async Task<(Rig R, DynamicRecordResponse Doc, long To, long Reason)> LockedReasonAsync(string p, bool booked, ReasonLock kind)
    {
        var r = await BuildAsync(p, withEvent: booked);
        var returned = await OptionAsync(r.Status, "已退回");
        var reason = await MustAdd(r.Doc, FieldType.Text, kind == ReasonLock.Config ? new FieldConfig { ReadOnly = true } : null, "原因");
        (await Send(new SaveWorkflowRequest(r.Doc, new WorkflowInput(r.Status, r.Draft,
            [new WorkflowState(r.Draft), new WorkflowState(r.Posted), new WorkflowState(r.Void, true, Cancelled: true), new WorkflowState(r.Closed, true),
                new WorkflowState(returned)],
            [new WorkflowTransition(r.Draft, r.Posted, []), new WorkflowTransition(r.Posted, r.Void, []), new WorkflowTransition(r.Posted, r.Closed, []),
                new WorkflowTransition(r.Closed, returned, [])])))).IsSuccess.Should().BeTrue();
        var to = booked ? r.Void : returned;
        var rules = new List<RuleInput>
        {
            new(RuleKind.Required, J($"{{\"all\":[{{\"field\":{r.Status},\"op\":\"eq\",\"value\":\"{Opt(to)}\"}}]}}"), [$"field:{reason.Id}"], null, null, true),
        };
        if (kind == ReasonLock.Rule)
            rules.Add(new(RuleKind.ReadOnly, J($"{{\"all\":[{{\"field\":{r.Title},\"op\":\"eq\",\"value\":\"D1\"}}]}}"), [$"field:{reason.Id}"], null, null, true));
        (await Send(new SaveRulesRequest(r.Doc, rules))).IsSuccess.Should().BeTrue();
        var doc = booked ? await PostedAsync(r) : await UnbookedAsync(r, r.Closed);
        await GrantFieldsAsync(r, "sales01", Editor, kind switch
        {
            ReasonLock.Permission => [(reason.Id, FieldAccess.ReadOnly)],
            ReasonLock.Hidden => [(reason.Id, FieldAccess.Hidden)],
            _ => [],
        });
        return (r, doc, to, reason.Id);
    }

    /// <summary>
    /// M1：合法轉移時，隨狀態必填的原因被設定、規則、欄位權限鎖成唯讀或隱藏，不論有沒有送原因都整筆拒絕：狀態、原因、註記、版本都不變；
    /// 原因看不到時錯誤掛在整筆、不帶原因欄位的鍵（不揭露隱藏欄位）。
    /// </summary>
    [Theory]
    [InlineData(false, ReasonLock.Config)]
    [InlineData(false, ReasonLock.Rule)]
    [InlineData(false, ReasonLock.Permission)]
    [InlineData(false, ReasonLock.Hidden)]
    [InlineData(true, ReasonLock.Config)]
    [InlineData(true, ReasonLock.Rule)]
    [InlineData(true, ReasonLock.Permission)]
    [InlineData(true, ReasonLock.Hidden)]
    public async Task M1_a_required_reason_the_user_cannot_write_blocks_the_transition(bool booked, ReasonLock kind)
    {
        var (r, doc, to, reason) = await LockedReasonAsync($"m1{(booked ? "b" : "u")}{(int)kind}", booked, kind);
        var from = Stored(doc.Id)[K(r.Status)]!.Value.GetString();

        foreach (var values in new[] { Vals((r.Status, $"\"{Opt(to)}\""), (reason, "\"補上\""), (r.Filed, "true")), Vals((r.Status, $"\"{Opt(to)}\""), (r.Filed, "true")) })
        {
            var res = await AsUser("sales01", () => Run(new UpdateRecordRequest(doc.Id, values, doc.RowVersion)));

            res.IsSuccess.Should().BeFalse($"{kind}：原因存不進去，轉移不成立");
            Stored(doc.Id)[K(r.Status)]!.Value.GetString().Should().Be(from);
            Stored(doc.Id).ContainsKey(K(reason)).Should().BeFalse();
            (Stored(doc.Id).GetValueOrDefault(K(r.Filed)) is { ValueKind: JsonValueKind.True }).Should().BeFalse("整筆不寫");
            RowVersionOf(doc.Id).Should().Be(doc.RowVersion);
            if (kind == ReasonLock.Hidden)
            {
                res.Errors.Should().NotContainKey(K(reason), "看不到的欄位不出現在錯誤鍵");
                Errors(res).Should().NotContain("原因");
            }
        }
    }

    /// <summary>M1 對照：同一個轉移，原因可寫時照常存（沒有事實、已記帳兩種）。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task M1_a_writable_required_reason_still_saves(bool booked)
    {
        var r = await BuildAsync($"m1w{(booked ? "b" : "u")}", withEvent: booked);
        var reason = await MustAdd(r.Doc, FieldType.Text, label: "原因");
        var to = booked ? r.Void : r.Closed;
        (await Send(new SaveRulesRequest(r.Doc, [new RuleInput(RuleKind.Required,
            J($"{{\"all\":[{{\"field\":{r.Status},\"op\":\"eq\",\"value\":\"{Opt(to)}\"}}]}}"), [$"field:{reason.Id}"], null, null, true)]))).IsSuccess.Should().BeTrue();
        DynamicRecordResponse doc;
        if (booked) doc = await PostedAsync(r);
        else
        {
            var created = (DynamicRecordResponse)(await Send(new CreateRecordRequest(r.Doc, Vals((r.Title, "\"D1\""), (r.Amount, "10"))))).Data!;
            (await Run(new UpdateRecordRequest(created.Id, Vals((r.Status, $"\"{Opt(r.Posted)}\"")), created.RowVersion))).IsSuccess.Should().BeTrue();
            doc = await Reload(created.Id);
        }

        var res = await Run(new UpdateRecordRequest(doc.Id, Vals((r.Status, $"\"{Opt(to)}\""), (reason.Id, "\"原因\""), (r.Filed, "true")), doc.RowVersion));

        res.IsSuccess.Should().BeTrue(Errors(res));
        Stored(doc.Id)[K(reason.Id)]!.Value.GetString().Should().Be("原因");
        Stored(doc.Id)[K(r.Status)]!.Value.GetString().Should().Be(Opt(to));
    }

    public enum StatusLock { Rule, Permission }

    /// <summary>
    /// M2：狀態欄位被規則（或欄位權限）鎖住、請求卻送了另一個狀態加註記：狀態被丟棄，剩下只有註記，照純補註記的保存快照存——
    /// 表頭公式、明細的 {$parent} 公式不重算、明細列版本不變、只多註記一筆歷程、不觸發沒指定監看的更新事件。
    /// </summary>
    [Theory]
    [InlineData(StatusLock.Rule)]
    [InlineData(StatusLock.Permission)]
    public async Task M2_a_dropped_status_input_still_takes_the_annotation_snapshot(StatusLock kind)
    {
        var p = $"m2{(int)kind}";
        var r = await BuildAsync(p, withEvent: false);
        var (returned, reason) = await ReturnableAsync(r);
        if (kind == StatusLock.Rule)
            (await Send(new SaveRulesRequest(r.Doc, [
                new RuleInput(RuleKind.Required, J($"{{\"all\":[{{\"field\":{r.Status},\"op\":\"eq\",\"value\":\"{Opt(returned)}\"}}]}}"), [$"field:{reason}"], null, null, true),
                new RuleInput(RuleKind.ReadOnly, J($"{{\"all\":[{{\"field\":{r.Status},\"op\":\"eq\",\"value\":\"{Opt(r.Closed)}\"}}]}}"), [$"field:{r.Status}"], null, null, true)])))
                .IsSuccess.Should().BeTrue();
        await NewModule($"{p}-line");
        await MustAdd($"{p}-line", FieldType.Reference, RefTo(r.Doc, ReferenceRelation.Detail), "表頭");
        var twice = await MustAdd($"{p}-line", FieldType.Formula, new FieldConfig { Formula = $"{{$parent.{r.X2}}} * 2", ResultType = "number" }, "表頭兩倍的兩倍");
        (await Send(new ActivateModuleRequest($"{p}-line"))).IsSuccess.Should().BeTrue();
        var lineTitle = (await Detail($"{p}-line")).TitleFieldId!.Value;
        var created = await Send(new CreateRecordRequest(r.Doc, Vals((r.Title, "\"D1\""), (r.Amount, "10")),
            Details: new() { [$"{p}-line"] = [new DetailRowInput(null, Vals((lineTitle, "\"L\"")), null)] }));
        created.IsCreated.Should().BeTrue(Errors(created));
        var doc = (DynamicRecordResponse)created.Data!;
        var line = doc.Details![$"{p}-line"].Single();
        (await Run(new UpdateRecordRequest(doc.Id, Vals((r.Status, $"\"{Opt(r.Posted)}\"")), RowVersionOf(doc.Id)))).IsSuccess.Should().BeTrue();
        (await Run(new UpdateRecordRequest(doc.Id, Vals((r.Status, $"\"{Opt(r.Closed)}\"")), RowVersionOf(doc.Id)))).IsSuccess.Should().BeTrue();
        await TamperAsync(doc.Id, K(r.X2), "999");
        await TamperAsync(line.Id, K(twice.Id), "1998");
        (await Run(new CreateEventRequest(Event($"{p}-any", r.Doc, new EventTrigger("update", null, null, null),
            Create("any", r.Log, null, Const(r.LogTitle, "\"u\"")))))).IsCreated.Should().BeTrue();
        await GrantFieldsAsync(r, "sales01", Editor, kind == StatusLock.Permission ? [(r.Status, FieldAccess.ReadOnly)] : []);
        var lineVersion = RowVersionOf(line.Id);
        var logs = CountOf(r.Log);
        var history = (await HistoryOf(doc.Id)).Count;

        var res = await AsUser("sales01", () => Run(new UpdateRecordRequest(doc.Id, Vals((r.Status, $"\"{Opt(returned)}\""), (r.Filed, "true")), RowVersionOf(doc.Id))));

        res.IsSuccess.Should().BeTrue(Errors(res));
        Stored(doc.Id)[K(r.Filed)]!.Value.GetBoolean().Should().BeTrue();
        Stored(doc.Id)[K(r.Status)]!.Value.GetString().Should().Be(Opt(r.Closed), "鎖住的狀態不變");
        Stored(doc.Id)[K(r.X2)]!.Value.GetDecimal().Should().Be(999, "表頭公式不重算");
        Stored(line.Id)[K(twice.Id)]!.Value.GetDecimal().Should().Be(1998, "明細不因表頭重算而改寫");
        RowVersionOf(line.Id).Should().Be(lineVersion);
        (await HistoryOf(doc.Id)).Count.Should().Be(history + 1, "只多註記那一筆歷程");
        CountOf(r.Log).Should().Be(logs, "只補註記不觸發更新事件");
    }

    /// <summary>
    /// M3（使用者裁決 2026-12-23）：狀態欄位看不到的人，取消類補註記照舊 400、唯讀狀態混改照舊 409，但訊息不說「已取消」「唯讀」；
    /// 看得到狀態的人照舊收到帶原因的訊息。
    /// </summary>
    [Fact]
    public async Task M3_rejections_name_the_state_only_to_readers_who_see_it()
    {
        var r = await BuildAsync("m3h", withEvent: false);
        (await Send(new SaveWorkflowRequest(r.Doc, new WorkflowInput(r.Status, r.Draft,
            [new WorkflowState(r.Draft), new WorkflowState(r.Posted), new WorkflowState(r.Void, true, Cancelled: true), new WorkflowState(r.Closed, true)],
            [new WorkflowTransition(r.Draft, r.Posted, []), new WorkflowTransition(r.Posted, r.Void, []), new WorkflowTransition(r.Posted, r.Closed, []),
                new WorkflowTransition(r.Draft, r.Void, [])])))).IsSuccess.Should().BeTrue();
        var created = (DynamicRecordResponse)(await Send(new CreateRecordRequest(r.Doc, Vals((r.Title, "\"D1\""), (r.Amount, "10"))))).Data!;
        (await Run(new UpdateRecordRequest(created.Id, Vals((r.Status, $"\"{Opt(r.Void)}\"")), created.RowVersion))).IsSuccess.Should().BeTrue();
        var voided = await Reload(created.Id);
        var closed = await UnbookedAsync(r, r.Closed);
        await GrantAsync(r, "sales01", Editor, r.Status);
        await GrantAsync(r, "sales02", Editor);

        var blindCancel = await AsUser("sales01", () => Run(new UpdateRecordRequest(voided.Id, Vals((r.Filed, "true")), voided.RowVersion)));
        var blindMixed = await AsUser("sales01", () => Run(new UpdateRecordRequest(closed.Id, Vals((r.Filed, "true"), (r.Amount, "99")), closed.RowVersion)));

        blindCancel.IsInvalid.Should().BeTrue(Errors(blindCancel));
        Err(blindCancel, RecordValueProcessor.RecordErrorKey).Should().Be("此記錄目前不可修改");
        Errors(blindCancel).Should().NotContain("取消");
        blindMixed.IsConflict.Should().BeTrue(Errors(blindMixed));
        blindMixed.MessageKey.Should().Be(MessageText.AnnotationOnlyMixedEdit);
        blindMixed.Message.Should().NotContain("唯讀").And.NotContain("狀態");

        var seenCancel = await AsUser("sales02", () => Run(new UpdateRecordRequest(voided.Id, Vals((r.Filed, "true")), voided.RowVersion)));
        var seenMixed = await AsUser("sales02", () => Run(new UpdateRecordRequest(closed.Id, Vals((r.Filed, "true"), (r.Amount, "99")), closed.RowVersion)));
        Err(seenCancel, RecordValueProcessor.RecordErrorKey).Should().Be("已取消的單據不能補註記欄位");
        seenMixed.MessageKey.Should().Be(MessageText.ReadOnlyStateMixedEdit);

        RowVersionOf(voided.Id).Should().Be(voided.RowVersion);
        RowVersionOf(closed.Id).Should().Be(closed.RowVersion);
    }

    /// <summary>M4：讀取範圍是全部、修改範圍只有本人時，別人的單據回 none（不是 full／limited），修改照舊當不存在。</summary>
    [Fact]
    public async Task M4_edit_access_follows_the_edit_scope_not_the_read_scope()
    {
        var r = await BuildAsync("m4s", withEvent: false);
        var draft = (DynamicRecordResponse)(await Send(new CreateRecordRequest(r.Doc, Vals((r.Title, "\"D0\""))))).Data!;
        var closed = await UnbookedAsync(r, r.Closed);
        var group = await GrantFieldsAsync(r, "sales01", Editor);
        var moduleId = Db.Context.Set<Module>().AsNoTracking().Single(m => m.Key == r.Doc).Id;
        Db.Context.AddRange(
            new ModuleActionScope { ModuleId = moduleId, GroupId = group, Action = PermissionAction.Read, Scope = DataScope.All },
            new ModuleActionScope { ModuleId = moduleId, GroupId = group, Action = PermissionAction.Edit, Scope = DataScope.Own });
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();

        (await ReadAs("sales01", draft.Id)).EditAccess.Should().Be(RecordEditAccess.None, "修改範圍外");
        (await ReadAs("sales01", closed.Id)).EditAccess.Should().Be(RecordEditAccess.None);
        (await AsUser("sales01", () => Run(new UpdateRecordRequest(closed.Id, Vals((r.Filed, "true")), closed.RowVersion)))).IsNotFound.Should().BeTrue();
    }

    /// <summary>M4：整單唯讀規則成立時，一般可編輯的單與唯讀狀態有可補欄位的單都是 none；修改照舊整筆 400。</summary>
    [Fact]
    public async Task M4_a_whole_record_read_only_rule_gives_none()
    {
        var r = await BuildAsync("m4a", withEvent: false);
        var draft = (DynamicRecordResponse)(await Send(new CreateRecordRequest(r.Doc, Vals((r.Title, "\"D1\""))))).Data!;
        var closed = await UnbookedAsync(r, r.Closed);
        (await Send(new SaveRulesRequest(r.Doc, [new RuleInput(RuleKind.ReadOnly,
            J($"{{\"all\":[{{\"field\":{r.Title},\"op\":\"eq\",\"value\":\"D1\"}}]}}"), ["*"], null, null, true)]))).IsSuccess.Should().BeTrue();

        (await Reload(draft.Id)).EditAccess.Should().Be(RecordEditAccess.None);
        (await Reload(closed.Id)).EditAccess.Should().Be(RecordEditAccess.None);
        var res = await Run(new UpdateRecordRequest(closed.Id, Vals((r.Filed, "true")), RowVersionOf(closed.Id)));
        Err(res, RecordValueProcessor.RecordErrorKey).Should().Be("此記錄目前不可修改");
    }

    /// <summary>M4：唯一的可補欄位被規則隱藏，或被參照鎖鎖住，又沒有能做的轉移（結案沒有轉出）時是 none，不是 limited。</summary>
    [Theory]
    [InlineData("hidden")]
    [InlineData("referenced")]
    public async Task M4_an_annotation_that_cannot_be_written_is_not_counted(string how)
    {
        var r = await BuildAsync($"m4{how[0]}", withEvent: false);
        var closed = await UnbookedAsync(r, r.Closed);
        (await Reload(closed.Id)).EditAccess.Should().Be(RecordEditAccess.Limited, "前置：只有可補欄位可寫");
        if (how == "hidden")
            // 可見性規則：條件不成立時隱藏（標題不是「另一張」，這張的可補欄位就隱藏）
            (await Send(new SaveRulesRequest(r.Doc, [new RuleInput(RuleKind.Visibility,
                J($"{{\"all\":[{{\"field\":{r.Title},\"op\":\"eq\",\"value\":\"另一張\"}}]}}"), [$"field:{r.Filed}"], null, null, true)]))).IsSuccess.Should().BeTrue();
        else
        {
            var f = await FieldOf(r.Doc, r.Filed);
            (await Run(new Application.Dynamic.FieldService.Commands.UpdateField.UpdateFieldRequest(
                f.Id, f.Type, f.Label, f.Config with { LockWhenReferenced = new LockWhenReferencedConfig(true, null) }, f.BlockId))).IsSuccess.Should().BeTrue();
            await NewModule("m4r-ref");
            var refField = await MustAdd("m4r-ref", FieldType.Reference, RefTo(r.Doc), "單據");
            (await Send(new ActivateModuleRequest("m4r-ref"))).IsSuccess.Should().BeTrue();
            var refTitle = (await Detail("m4r-ref")).TitleFieldId!.Value;
            (await Send(new CreateRecordRequest("m4r-ref", Vals((refTitle, "\"x\""), (refField.Id, closed.Id.ToString()))))).IsCreated.Should().BeTrue();
        }

        (await Reload(closed.Id)).EditAccess.Should().Be(RecordEditAccess.None);
    }

    /// <summary>M5：這次修改才產生事件事實（首次過帳），修改回應的編輯等級與隨後讀取相同；之後轉作廢也一樣。</summary>
    [Fact]
    public async Task M5_the_first_posting_response_carries_the_level_after_the_facts()
    {
        var r = await BuildAsync("m5p");
        var created = (DynamicRecordResponse)(await Send(new CreateRecordRequest(r.Doc, Vals((r.Title, "\"D1\""), (r.Amount, "10"))))).Data!;
        (await Reload(created.Id)).EditAccess.Should().Be(RecordEditAccess.Full);

        var posted = await Run(new UpdateRecordRequest(created.Id, Vals((r.Status, $"\"{Opt(r.Posted)}\"")), created.RowVersion));

        posted.IsSuccess.Should().BeTrue(Errors(posted));
        var reread = await Reload(created.Id);
        reread.FrozenByEffects.Should().BeTrue("前置：這次過帳產生了事實");
        ((DynamicRecordResponse)posted.Data!).EditAccess.Should().Be(reread.EditAccess).And.Be(RecordEditAccess.Limited);

        var voided = await Run(new UpdateRecordRequest(created.Id, Vals((r.Status, $"\"{Opt(r.Void)}\"")), reread.RowVersion));
        voided.IsSuccess.Should().BeTrue(Errors(voided));
        ((DynamicRecordResponse)voided.Data!).EditAccess.Should().Be((await Reload(created.Id)).EditAccess).And.Be(RecordEditAccess.None);
    }
}
