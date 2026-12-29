using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Application.Dynamic.ModuleService.Commands.ActivateModule;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.DeleteRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.WorkflowService.Commands.SaveWorkflow;
using DynamicModules.Application.Dynamic.WorkflowService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// #549、#550：被擋下時回應內容依「別張單據」的狀態而不同的地方，收訊息的人看不到那張單或它的狀態欄位，就只收通用的「此記錄目前不可修改」，
/// 不揭露那張單處於唯讀或已記帳；看得到的人訊息照舊。擋下的條件與狀態碼不變。
/// </summary>
public partial class AnnotationFieldTests
{
    /// <summary>收訊息的人和那張單據的關係：看得到單與狀態、狀態欄位隱藏、沒有讀取權、單據在讀取範圍外。</summary>
    public enum Viewer { Sees, StatusHidden, NoRead, OutOfScope }

    /// <summary>sales01 對單據的權限依 <paramref name="viewer"/> 設定（單據擁有者是 admin，範圍外用「本人」範圍）。</summary>
    private async Task GrantDocAsync(Rig r, Viewer viewer)
    {
        switch (viewer)
        {
            case Viewer.Sees: await GrantModuleAsync(r.Doc, "sales01", Reader, DataScope.All); break;
            case Viewer.StatusHidden: await GrantModuleAsync(r.Doc, "sales01", Reader, DataScope.All, r.Status); break;
            case Viewer.OutOfScope: await GrantModuleAsync(r.Doc, "sales01", Reader, DataScope.Own); break;
        }
    }

    /// <summary>
    /// #549：刪除被參照的主檔，清空參照會動到一張唯讀（結案、沒有事實）或已記帳（已過帳）的單據而被擋，一律 409。
    /// 唯讀那句只給看得到單據狀態的人；已記帳那句只給看得到那張單據的人；其餘收到通用訊息。主檔與單據都不變。
    /// </summary>
    [Theory]
    [InlineData(false, Viewer.Sees, MessageText.DeleteLockedReferenced)]
    [InlineData(false, Viewer.StatusHidden, MessageText.RecordReadOnly)]
    [InlineData(false, Viewer.NoRead, MessageText.RecordReadOnly)]
    [InlineData(false, Viewer.OutOfScope, MessageText.RecordReadOnly)]
    [InlineData(true, Viewer.Sees, MessageText.DeleteBookedReferenced)]
    [InlineData(true, Viewer.StatusHidden, MessageText.DeleteBookedReferenced)]
    [InlineData(true, Viewer.NoRead, MessageText.RecordReadOnly)]
    [InlineData(true, Viewer.OutOfScope, MessageText.RecordReadOnly)]
    public async Task F549_deleting_a_referenced_master_names_the_lock_only_to_readers_who_see_the_document(bool booked, Viewer viewer, string expected)
    {
        var p = $"f549{(booked ? "b" : "l")}{(int)viewer}";
        var r = await BuildAsync(p, withEvent: booked);
        await NewModule($"{p}-party");
        (await Send(new ActivateModuleRequest($"{p}-party"))).IsSuccess.Should().BeTrue();
        var partyTitle = (await Detail($"{p}-party")).TitleFieldId!.Value;
        var refField = await MustAdd(r.Doc, FieldType.Reference, RefTo($"{p}-party", onDelete: ReferenceOnDelete.SetNull), "往來");
        var party = (DynamicRecordResponse)(await Send(new CreateRecordRequest($"{p}-party", Vals((partyTitle, "\"往來甲\""))))).Data!;
        var made = await Send(new CreateRecordRequest(r.Doc, Vals((r.Title, "\"D1\""), (r.Amount, "10"), (refField.Id, party.Id.ToString()))));
        made.IsCreated.Should().BeTrue(Errors(made));
        var docId = ((DynamicRecordResponse)made.Data!).Id;
        (await Run(new UpdateRecordRequest(docId, Vals((r.Status, $"\"{Opt(r.Posted)}\"")), RowVersionOf(docId)))).IsSuccess.Should().BeTrue();
        if (!booked) (await Run(new UpdateRecordRequest(docId, Vals((r.Status, $"\"{Opt(r.Closed)}\"")), RowVersionOf(docId)))).IsSuccess.Should().BeTrue();
        (await Reload(docId)).FrozenByEffects.Should().Be(booked);
        await GrantModuleAsync($"{p}-party", "sales01", Editor, DataScope.All);
        await GrantDocAsync(r, viewer);
        var docVersion = RowVersionOf(docId);

        var res = await AsUser("sales01", () => Run(new DeleteRecordRequest(party.Id, RowVersionOf(party.Id))));

        res.IsConflict.Should().BeTrue(Errors(res));
        res.MessageKey.Should().Be(expected);
        if (expected == MessageText.RecordReadOnly) res.Message.Should().NotContain("唯讀").And.NotContain("記帳");
        Db.Context.Set<DynamicModules.Domain.Entities.Dynamic.Record>().AsNoTracking().Single(x => x.Id == party.Id).DeleteFlag.Should().BeFalse();
        RowVersionOf(docId).Should().Be(docVersion, "單據的參照沒被清空");
    }

    /// <summary>
    /// #550：觸發者存檔讓事件去改一張唯讀狀態的目標單而被擋，一律 409。「目標記錄處於唯讀狀態」只給看得到目標單狀態的觸發者，
    /// 其餘（狀態欄位隱藏、沒有讀取權、範圍外）收到通用訊息；整筆回滾，目標單不變。
    /// </summary>
    [Theory]
    [InlineData(Viewer.Sees)]
    [InlineData(Viewer.StatusHidden)]
    [InlineData(Viewer.NoRead)]
    [InlineData(Viewer.OutOfScope)]
    public async Task F550_event_update_blocked_by_a_read_only_target_names_the_state_only_to_triggers_who_see_it(Viewer viewer)
    {
        var p = $"f550u{(int)viewer}";
        var r = await BuildAsync(p, withEvent: false);
        var target = await UnbookedAsync(r, r.Closed);
        var (src, srcStatus, sent, srcId) = await TouchSourceAsync(p, r, target.Id);
        await GrantModuleAsync(src, "sales01", Editor, DataScope.All);
        await GrantDocAsync(r, viewer);

        var res = await AsUser("sales01", () => Run(new UpdateRecordRequest(srcId, Vals((srcStatus, $"\"{Opt(sent)}\"")), RowVersionOf(srcId))));

        res.IsConflict.Should().BeTrue(Errors(res));
        // 事件失敗的訊息包一層「自動動作「…」的效果「…」失敗：」，內層才是被擋的原因
        if (viewer == Viewer.Sees) res.Message.Should().EndWith("目標記錄處於唯讀狀態，無法更新");
        else res.Message.Should().EndWith("此記錄目前不可修改").And.NotContain("唯讀");
        RowVersionOf(target.Id).Should().Be(target.RowVersion);
    }

    /// <summary>
    /// #550 審查 S1、S3：事件寫入器直接改或同步明細到唯讀狀態的目標單，訊息依讀者分流。排程的內部執行帶原因，
    /// 只是沒有身分（沒有內部執行標記）一律不透露（vg1 M1）；
    /// 身分不是使用者（資料饋送「feed:…」，在系統身分內）查不到權限，不透露；狀態隱藏的使用者不透露、看得到的使用者帶原因，
    /// 外層已在系統身分內（例如簽核轉移再觸發事件）也照原操作者判斷。
    /// </summary>
    [Theory]
    [InlineData("", false, false)]
    [InlineData("", false, true, true)]
    [InlineData("feed:1.f550", true, false)]
    [InlineData("sales01", false, false)]
    [InlineData("sales01", true, false)]
    [InlineData("sales02", false, true)]
    [InlineData("sales02", true, true)]
    public async Task F550_effect_writer_names_the_read_only_target_only_to_readers_who_see_its_state(string identity, bool underSystem, bool named, bool scheduled = false)
    {
        var p = $"f550w{identity.Length}{(underSystem ? "s" : scheduled ? "r" : "u")}";
        var r = await BuildAsync(p, withEvent: false);
        var target = await UnbookedAsync(r, r.Closed);
        await GrantModuleAsync(r.Doc, "sales01", Reader, DataScope.All, r.Status);
        await GrantModuleAsync(r.Doc, "sales02", Reader, DataScope.All);

        As(identity);
        ServiceResult update, sync;
        try
        {
            using var scope = NewScope();
            var sp = scope.ServiceProvider;
            var writer = sp.GetRequiredService<EffectWriter>();
            using var run = !scheduled ? null : (IDisposable)typeof(Application.Common.Visibility.ScheduledRun)   // Enter 是 internal，正式程式只有排程能呼叫
                .GetMethod("Enter", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(sp.GetRequiredService<Application.Common.Visibility.ScheduledRun>(), null)!;
            using var outer = underSystem ? sp.GetRequiredService<Application.Common.Security.ISystemIdentity>().Enter(null) : null;
            update = await writer.UpdateAsync(target.Id, Vals((r.Note, "\"事件改\"")), CancellationToken.None);
            sync = await writer.SyncDetailsAsync(target.Id, $"{p}-line", [], CancellationToken.None);
        }
        finally { As("admin"); }

        foreach (var res in new[] { update, sync })
        {
            res.IsConflict.Should().BeTrue(Errors(res));
            if (named) res.Message.Should().Be("目標記錄處於唯讀狀態，無法更新");
            else
            {
                res.MessageKey.Should().Be(MessageText.RecordReadOnly);
                res.Message.Should().NotContain("唯讀");
            }
        }
        RowVersionOf(target.Id).Should().Be(target.RowVersion);
    }

    /// <summary>來源模組：參照目標單據，草稿 → 已送出時事件改目標單的備註。回傳來源模組、狀態欄位、「已送出」與一筆指向目標的來源記錄（admin 建）。</summary>
    private async Task<(string Src, long Status, long Sent, long RecordId)> TouchSourceAsync(string p, Rig r, long targetId)
    {
        var src = $"{p}-src";
        await NewModule(src);
        var via = await MustAdd(src, FieldType.Reference, RefTo(r.Doc), "目標");
        var status = await MustAdd(src, FieldType.Enum, label: "狀態");
        var draft = await OptionAsync(status.Id, "草稿");
        var sent = await OptionAsync(status.Id, "已送出");
        (await Send(new ActivateModuleRequest(src))).IsSuccess.Should().BeTrue();
        (await Send(new SaveWorkflowRequest(src, new WorkflowInput(status.Id, draft,
            [new WorkflowState(draft), new WorkflowState(sent)], [new WorkflowTransition(draft, sent, [])])))).IsSuccess.Should().BeTrue();
        var ev = await Send(new CreateEventRequest(Event($"{p}-touch", src, OnTransition(sent), UpdateVia("touch", r.Doc, via.Id, Const(r.Note, "\"事件改\"")))));
        ev.IsCreated.Should().BeTrue(Errors(ev));
        var made = await Send(new CreateRecordRequest(src, Vals(((await Detail(src)).TitleFieldId!.Value, "\"S1\""), (via.Id, targetId.ToString()))));
        made.IsCreated.Should().BeTrue(Errors(made));
        return (src, status.Id, sent, ((DynamicRecordResponse)made.Data!).Id);
    }
}
