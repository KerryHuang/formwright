using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.ApprovalService;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.DeleteRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Approvals;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;
using Microsoft.Extensions.DependencyInjection;

namespace DynamicModules.ApplicationTests.Dynamic.Approvals;

/// <summary>簽核中的寫入後盾與需簽核轉移的入口（設計 §5.3、§8.5）；pending 實例直接放在 Db。</summary>
public class ApprovalBackstopTests : ApprovalTestBase
{
    protected override bool ScopePerRequest => true;

    private PurchaseRig _r = null!;
    private ApprovalFlow _flow = null!;

    /// <summary>草稿 → 已確認 需簽核（block），另有一般轉移 草稿 → 已退回。</summary>
    private async Task<PurchaseRig> Rig()
    {
        _r = await BuildPurchase();
        _flow = await SeedFlow(_r, "po-b", _r.Confirmed, 1, Def(null, Stage("lead", Group(PurchaseLeadGroup))));
        var wf = await SaveWorkflow(_r, [Needs(_r.Draft, _r.Confirmed), Plain(_r.Confirmed, _r.Partial), Plain(_r.Partial, _r.Received),
            Plain(_r.Confirmed, _r.Cancelled), Plain(_r.Draft, _r.Returned)]);
        wf.IsSuccess.Should().BeTrue(string.Join("；", wf.Errors.Select(e => $"{e.Key}={e.Value[0]}")));
        return _r;
    }

    private async Task<DynamicRecordResponse> PendingPo(Dictionary<string, JsonElement?>? extra = null)
    {
        var po = await NewPo(_r, extra: extra);
        await SeedInstance(_r, _flow, recordId: po.Id);
        return po;
    }

    private string Status => $"f_{_r.Status}";
    private static JsonElement? O(long id) => JsonSerializer.SerializeToElement($"opt_{id}");

    [Fact]
    public async Task Put_Pending_409_And_Put_StatusToApprovalTarget_400_EvenWhenPending()
    {
        await Rig();
        var po = await PendingPo();

        var memo = await Put(po.Id, V((_r.Memo, "改")));
        memo.IsConflict.Should().BeTrue();
        memo.Message.Should().Be("簽核中，不可修改");

        var status = await Put(po.Id, new() { [Status] = O(_r.Confirmed) });
        status.Errors[Status].Should().Equal("這個狀態需要送出簽核");

        var other = await Put(po.Id, new() { [Status] = O(_r.Returned) });
        other.IsConflict.Should().BeTrue();
        other.Message.Should().Be(ApprovalMessages.WithdrawFirst.Resolve(null));
    }

    /// <summary>#556：HTTP 送來的 JSON 不跳脫中文、保存值會跳脫；原封送回的欄位要以值比較，仍算「只改狀態」。</summary>
    [Fact]
    public async Task Put_Pending_StatusWithUnchangedNonAsciiField_StillWithdrawFirst()
    {
        await Rig();
        var po = await PendingPo(V((_r.Memo, "急件，請優先")));

        var same = await Put(po.Id, new() { [Status] = O(_r.Returned), [$"f_{_r.Memo}"] = JsonDocument.Parse("\"急件，請優先\"").RootElement });
        same.IsConflict.Should().BeTrue();
        same.Message.Should().Be(ApprovalMessages.WithdrawFirst.Resolve(null));

        var edited = await Put(po.Id, new() { [Status] = O(_r.Returned), [$"f_{_r.Memo}"] = JsonDocument.Parse("\"急件\"").RootElement });
        edited.IsConflict.Should().BeTrue();
        edited.Message.Should().Be(ApprovalMessages.Pending.Resolve(null));
    }

    /// <summary>#556：數字以值比較（1 與 1.0 相同）；超出 decimal 範圍的輸入算有變更，仍回 409 不丟例外。</summary>
    [Theory]
    [InlineData("100.0", true)]
    [InlineData("1e2", true)]
    [InlineData("101", false)]
    [InlineData("1e30", false)]
    public async Task Put_Pending_StatusWithNumberField_ComparedByValue(string sent, bool withdrawFirst)
    {
        await Rig();
        var po = await PendingPo(V((_r.Discount, 100)));

        var res = await Put(po.Id, new() { [Status] = O(_r.Returned), [$"f_{_r.Discount}"] = JsonDocument.Parse(sent).RootElement });
        res.IsConflict.Should().BeTrue();
        res.Message.Should().Be((withdrawFirst ? ApprovalMessages.WithdrawFirst : ApprovalMessages.Pending).Resolve(null));
    }

    [Fact]
    public async Task Put_StatusToApprovalTarget_AsAdmin_400()
    {
        await Rig();
        var po = await NewPo(_r);   // 目前使用者是系統管理員，也不能用 PUT 走需簽核轉移
        var res = await Put(po.Id, new() { [Status] = O(_r.Confirmed) });
        res.Errors[Status].Should().Equal(ApprovalMessages.NeedsSubmit.Resolve(null));
        StateOf(_r, po.Id).Should().Be(_r.Draft);
        // 一般轉移照舊
        (await Put(po.Id, new() { [Status] = O(_r.Returned) })).IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task Delete_Pending_409()
    {
        await Rig();
        var po = await PendingPo();
        var res = await Send(new DeleteRecordRequest(po.Id, Rec(po.Id).Row.RowVersion));
        res.IsConflict.Should().BeTrue();
        res.Message.Should().Be(ApprovalMessages.Pending.Resolve(null));
        Rec(po.Id).Row.DeleteFlag.Should().BeFalse();
    }

    [Fact]
    public async Task DetailRowEdit_Pending_409()
    {
        await Rig();
        var po = await PendingPo();
        var row = new DetailRowInput(null, V(((await Detail(_r.Line)).TitleFieldId!.Value, "列"), (_r.LineQty, 5), (_r.LinePrice, 10)), null);
        var res = await Put(po.Id, [], new() { [_r.Line] = [row] });
        res.IsConflict.Should().BeTrue();
        res.Message.Should().Be(ApprovalMessages.Pending.Resolve(null));
    }

    private Record LineOf(long poId)
    {
        var lineModule = Db.Context.Set<Module>().AsNoTracking().Single(m => m.Key == _r.Line).Id;
        return Db.Context.Set<Record>().AsNoTracking().Where(x => x.ModuleId == lineModule).ToList()   // 先取完再逐筆查：PostgreSQL 同一條連線不能同時開兩個讀取器
            .Single(x => Rec(x.Id).Values.TryGetValue($"f_{_r.LineHead}", out var h) && h is { } e && e.GetInt64() == poId);
    }

    /// <summary>
    /// 明細模組自己的寫入（不經表頭的入口閘門；使用者 PUT 明細模組會 404，所以只會來自事件或系統寫入）：
    /// 在同一個 scope 直接改明細記錄、經 IUnitOfWork 寫進日誌，再跑後盾。
    /// </summary>
    private async Task<ServiceResult?> WriteLineDirect(long lineId, (long Field, object Value) change)
    {
        using var scope = NewScope();
        var sp = scope.ServiceProvider;
        var row = (await sp.GetRequiredService<IRecordRepository>().GetAsync(lineId, CancellationToken.None))!;
        var values = RecordValueProcessor.Parse(row.ValuesJson);
        values[$"f_{change.Field}"] = JsonSerializer.SerializeToElement(change.Value);
        row.ValuesJson = JsonSerializer.Serialize(values);
        await sp.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        return await sp.GetRequiredService<ApprovalBackstopStage>().RunAsync(CancellationToken.None);
    }

    [Fact]
    public async Task DetailModuleOwnWrite_HeaderPending_EventBlocked()
    {
        // 明細模組自己的寫入走後盾的表頭判斷（審查測試缺口 6）
        await Rig();
        var po = await PendingPo();
        var res = await WriteLineDirect(LineOf(po.Id).Id, (_r.LineQty, 99));
        res!.Message.Should().Be(ApprovalMessages.EventBlocked(po.Id).Resolve(null));
    }

    [Fact]
    public async Task DetailRowMovedIntoPendingHeader_409()
    {
        // 明細列從非簽核中的表頭搬到簽核中的表頭：新表頭也要檢查（審查建議 8）
        await Rig();
        var free = await NewPo(_r);
        var pending = await PendingPo();
        var res = await WriteLineDirect(LineOf(free.Id).Id, (_r.LineHead, pending.Id));
        res!.Message.Should().Be(ApprovalMessages.EventBlocked(pending.Id).Resolve(null));
    }

    private const string NotEditable = "此記錄目前不可修改";

    /// <summary>不帶代碼、參數、欄位錯誤的通用 409；不含記錄 id 與簽核字樣。</summary>
    private static void ShouldBeGeneric(ServiceResult? res)
    {
        res.Should().NotBeNull();
        res!.IsConflict.Should().BeTrue();
        res.Message.Should().Be(NotEditable);
        res.Code.Should().BeNull();
        res.Errors.Should().BeEmpty();
    }

    /// <summary>
    /// VG-25（#554-3）：事件或系統寫入碰到簽核中的記錄、明細列（以根表頭判斷）。看得到狀態的人照舊；狀態隱藏、或讀不到那張單時是通用 409。
    /// </summary>
    [Theory]
    [InlineData("status")]
    [InlineData("read")]
    public async Task VG25_EventBlocked_HiddenState_GenericConflict(string hidden)
    {
        await Rig();
        await GrantEveryone(_r.Module);
        var po = await PendingPo();
        var line = LineOf(po.Id).Id;
        As("emp1");
        (await WriteLineDirect(line, (_r.LineQty, 99)))!.Message.Should().Be(ApprovalMessages.EventBlocked(po.Id).Resolve(null));

        As("admin");
        if (hidden == "status") await HideFor(_r.Module, _r.Status, Everyone());
        else await RevokeAll(_r.Module);
        As("emp1");
        ShouldBeGeneric(await WriteLineDirect(line, (_r.LineQty, 98)));
        ShouldBeGeneric(await WriteDirect(po.Id, (_r.Memo, "改")));
    }

    /// <summary>VG-25：刪除簽核中的記錄。看得到的人契約不變（記錄剛在這次寫入刪掉，仍然認得出來）；看不到狀態是通用 409。</summary>
    [Fact]
    public async Task VG25_EventBlocked_DeletedPendingRecord()
    {
        await Rig();
        await GrantEveryone(_r.Module);
        var po = await PendingPo();
        As("emp1");
        (await WriteDirect(po.Id, deleted: true))!.Message.Should().Be(ApprovalMessages.EventBlocked(po.Id).Resolve(null));

        var other = await PendingPoAs("admin");
        As("admin");
        await HideFor(_r.Module, _r.Status, Everyone());
        As("emp1");
        ShouldBeGeneric(await WriteDirect(other, deleted: true));
    }

    /// <summary>VG-25：系統推動需要送簽的轉移。</summary>
    [Fact]
    public async Task VG25_TransitionBlocked_HiddenState_GenericConflict()
    {
        await Rig();
        await GrantEveryone(_r.Module);
        var first = await NewPo(_r);
        var second = await NewPo(_r);
        As("emp1");
        (await SystemSteps(first.Id, _r.Confirmed))!.Message.Should().Be(ApprovalMessages.TransitionBlocked(first.Id).Resolve(null));
        As("admin");
        await HideFor(_r.Module, _r.Status, Everyone());
        As("emp1");
        ShouldBeGeneric(await SystemSteps(second.Id, _r.Confirmed));
    }

    private long Everyone() => Db.Context.Set<PermissionGroup>().AsNoTracking().Single(g => g.Key == "everyone").Id;

    private async Task<long> PendingPoAs(string user)
    {
        As(user);
        return (await PendingPo()).Id;
    }

    /// <summary>不經入口閘門的系統寫入：同一個 scope 改表頭的值或刪除，經 IUnitOfWork 寫進日誌再跑後盾。</summary>
    private async Task<ServiceResult?> WriteDirect(long id, (long Field, object Value)? change = null, bool deleted = false)
    {
        using var scope = NewScope();
        var sp = scope.ServiceProvider;
        var row = (await sp.GetRequiredService<IRecordRepository>().GetAsync(id, CancellationToken.None))!;
        if (change is var (field, value))
        {
            var values = RecordValueProcessor.Parse(row.ValuesJson);
            values[$"f_{field}"] = JsonSerializer.SerializeToElement(value);
            row.ValuesJson = JsonSerializer.Serialize(values);
        }
        row.DeleteFlag = deleted;
        await sp.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        return await sp.GetRequiredService<ApprovalBackstopStage>().RunAsync(CancellationToken.None);
    }

    [Fact]
    public async Task EventUpdate_OnPendingRecord_Rollback409()
    {
        await Rig();
        var created = await Send(new CreateEventRequest(Event("po-touch", _r.Extra, new EventTrigger("create", null, null, null),
            UpdateVia("memo", _r.Module, _r.ExtraRef, Const(_r.Memo, "\"x\"")))));
        created.IsCreated.Should().BeTrue(string.Join("；", created.Errors.Select(e => $"{e.Key}={e.Value[0]}")));
        var po = await PendingPo();
        var before = Rec(po.Id).Row.ValuesJson;

        var res = await NewExtra(po.Id, 100);
        res.IsConflict.Should().BeTrue();
        res.Message.Should().Be(ApprovalMessages.EventBlocked(po.Id).Resolve(null));
        Rec(po.Id).Row.ValuesJson.Should().Be(before);
        Db.Context.Set<Record>().AsNoTracking().Count(x => x.ModuleId == ExtraModuleId()).Should().Be(0);
    }

    [Fact]
    public async Task ReferenceSetNull_OnPendingRecord_409()
    {
        await Rig();
        var vendorRef = await MustAdd(_r.Module, FieldType.Reference, RefTo(_r.Vendor, onDelete: ReferenceOnDelete.SetNull), "備用供應商");
        var vendorTitle = (await Detail(_r.Vendor)).TitleFieldId!.Value;
        var vendor = (DynamicRecordResponse)(await Send(new CreateRecordRequest(_r.Vendor, V((vendorTitle, "v1"))))).Data!;
        var po = await PendingPo(V((vendorRef.Id, vendor.Id)));

        var res = await Send(new DeleteRecordRequest(vendor.Id, Rec(vendor.Id).Row.RowVersion));
        res.IsConflict.Should().BeTrue();
        res.Message.Should().Be(ApprovalMessages.EventBlocked(po.Id).Resolve(null));
        Rec(vendor.Id).Row.DeleteFlag.Should().BeFalse();
    }

    [Fact]
    public async Task RollupFromIndependentModule_Allowed()
    {
        await Rig();
        var po = await PendingPo();
        var res = await NewExtra(po.Id, 250);
        res.IsCreated.Should().BeTrue(res.Message);
        Rec(po.Id).Values[$"f_{_r.ExtraSum}"]!.Value.GetDecimal().Should().Be(250);
    }

    [Fact]
    public async Task Runner_ExemptOnlyOwnRecordAndKeys()
    {
        await Rig();
        var po = await NewPo(_r);
        var inst = await SeedInstance(_r, _flow, recordId: po.Id);

        // 豁免 A 的狀態鍵；同一請求以系統身分改 A 的備註 → 409
        (await RunInOneRequest(inst.Id, po.Id, alsoMemo: true)).Should().Match<ServiceResult?>(x => x != null && x.IsConflict);
        // 只走豁免的狀態鍵 → 放行
        var other = await NewPo(_r);
        var inst2 = await SeedInstance(_r, _flow, recordId: other.Id);
        (await RunInOneRequest(inst2.Id, other.Id, alsoMemo: false)).Should().BeNull();
    }

    [Fact]
    public async Task SystemPushToApprovalTarget_WithoutExempt_409()
    {
        await Rig();
        var po = await NewPo(_r);
        using var scope = NewScope();
        var sp = scope.ServiceProvider;
        var update = sp.GetRequiredService<IRequestHandler<UpdateRecordRequest, ServiceResult>>();
        using (sp.GetRequiredService<ISystemIdentity>().Enter(null))
            (await update.Handle(new UpdateRecordRequest(po.Id, new() { [Status] = O(_r.Confirmed) }, Rec(po.Id).Row.RowVersion, null,
                new HashSet<string> { Status }), CancellationToken.None)).IsSuccess.Should().BeTrue();
        await sp.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        var res = await sp.GetRequiredService<ApprovalBackstopStage>().RunAsync(CancellationToken.None);
        res!.Message.Should().Be(ApprovalMessages.TransitionBlocked(po.Id).Resolve(null));
    }

    /// <summary>同一個 scope 內以系統身分依序改狀態（每步各自 commit，同一份寫入日誌），最後跑後盾。</summary>
    private async Task<ServiceResult?> SystemSteps(long recordId, params long[] states)
    {
        using var scope = NewScope();
        var sp = scope.ServiceProvider;
        var update = sp.GetRequiredService<IRequestHandler<UpdateRecordRequest, ServiceResult>>();
        foreach (var to in states)
        {
            var row = await sp.GetRequiredService<IRecordRepository>().GetAsync(recordId, CancellationToken.None);
            using (sp.GetRequiredService<ISystemIdentity>().Enter(null))
                (await update.Handle(new UpdateRecordRequest(recordId, new() { [Status] = O(to) }, row!.RowVersion, null,
                    new HashSet<string> { Status }), CancellationToken.None)).IsSuccess.Should().BeTrue();
            await sp.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        }
        return await sp.GetRequiredService<ApprovalBackstopStage>().RunAsync(CancellationToken.None);
    }

    [Fact]
    public async Task SystemChain_PlainThenApprovalTransition_InOneRequest_409()
    {
        // 草稿 → 已退回（一般）→ 已取消（需簽核）：合併後只看得到「草稿 → 已取消」這條不存在的轉移，要逐筆看（審查建議 1）
        _r = await BuildPurchase();
        _flow = await SeedFlow(_r, "po-b", _r.Confirmed, 1, Def(null, Stage("lead", Group(PurchaseLeadGroup))));
        await SeedFlow(_r, "po-c", _r.Cancelled, 1, Def(null, Stage("lead", Group(PurchaseLeadGroup))));
        var wf = await SaveWorkflow(_r, [Needs(_r.Draft, _r.Confirmed), Plain(_r.Confirmed, _r.Partial), Plain(_r.Partial, _r.Received),
            Needs(_r.Confirmed, _r.Cancelled), Plain(_r.Draft, _r.Returned), Needs(_r.Returned, _r.Cancelled)]);
        wf.IsSuccess.Should().BeTrue(Dump(wf));
        var po = await NewPo(_r);
        (await SystemSteps(po.Id, _r.Returned, _r.Cancelled))!.Message.Should().Be(ApprovalMessages.TransitionBlocked(po.Id).Resolve(null));
    }

    [Fact]
    public async Task Runner_ExemptChecksValue_LaterWriteMovesStatusAgain_409()
    {
        // 豁免只放行簽核自己寫的值：同一請求裡狀態又被推到別處（已確認 → 部分到貨）→ 409（審查建議 1）
        await Rig();
        var po = await NewPo(_r);
        var inst = await SeedInstance(_r, _flow, recordId: po.Id);
        using var scope = NewScope();
        var sp = scope.ServiceProvider;
        var loaded = (await sp.GetRequiredService<IApprovalInstanceRepository>().GetAsync(inst.Id, CancellationToken.None))!;
        (await sp.GetRequiredService<ApprovalTransitionRunner>().RunAsync(loaded, _r.Confirmed, null, CancellationToken.None)).IsSuccess.Should().BeTrue();
        await sp.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        var row = await sp.GetRequiredService<IRecordRepository>().GetAsync(po.Id, CancellationToken.None);
        using (sp.GetRequiredService<ISystemIdentity>().Enter(null))
            (await sp.GetRequiredService<IRequestHandler<UpdateRecordRequest, ServiceResult>>().Handle(new UpdateRecordRequest(po.Id,
                new() { [Status] = O(_r.Partial) }, row!.RowVersion, null, new HashSet<string> { Status }), CancellationToken.None)).IsSuccess.Should().BeTrue();
        await sp.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        (await sp.GetRequiredService<ApprovalBackstopStage>().RunAsync(CancellationToken.None))!.Message.Should().Be(ApprovalMessages.EventBlocked(po.Id).Resolve(null));
    }

    [Fact]
    public async Task Runner_ExemptOnlyRunnersOwnEntry_LoopBackIntoApprovedState_409()
    {
        // 複審建議：runner 轉到已確認（豁免值＝已確認）；同一請求再以系統身分 已確認 → 部分到貨（一般）→ 已確認（需簽核）。
        // 最後一步的值等於豁免值，但不是 runner 寫的那一筆，要擋
        _r = await BuildPurchase();
        _flow = await SeedFlow(_r, "po-b", _r.Confirmed, 1, Def(null, Stage("lead", Group(PurchaseLeadGroup))));
        var wf = await SaveWorkflow(_r, [Needs(_r.Draft, _r.Confirmed), Plain(_r.Confirmed, _r.Partial), Needs(_r.Partial, _r.Confirmed),
            Plain(_r.Partial, _r.Received), Plain(_r.Confirmed, _r.Cancelled)]);
        wf.IsSuccess.Should().BeTrue(Dump(wf));
        var po = await NewPo(_r);
        var inst = await SeedInstance(_r, _flow, recordId: po.Id);
        using var scope = NewScope();
        var sp = scope.ServiceProvider;
        var loaded = (await sp.GetRequiredService<IApprovalInstanceRepository>().GetAsync(inst.Id, CancellationToken.None))!;
        (await sp.GetRequiredService<ApprovalTransitionRunner>().RunAsync(loaded, _r.Confirmed, null, CancellationToken.None)).IsSuccess.Should().BeTrue();
        await sp.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        foreach (var to in new[] { _r.Partial, _r.Confirmed })
        {
            var row = await sp.GetRequiredService<IRecordRepository>().GetAsync(po.Id, CancellationToken.None);
            using (sp.GetRequiredService<ISystemIdentity>().Enter(null))
                (await sp.GetRequiredService<IRequestHandler<UpdateRecordRequest, ServiceResult>>().Handle(new UpdateRecordRequest(po.Id,
                    new() { [Status] = O(to) }, row!.RowVersion, null, new HashSet<string> { Status }), CancellationToken.None)).IsSuccess.Should().BeTrue();
            await sp.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        }
        (await sp.GetRequiredService<ApprovalBackstopStage>().RunAsync(CancellationToken.None))!.Message.Should().Be(ApprovalMessages.TransitionBlocked(po.Id).Resolve(null));
    }

    private async Task<ServiceResult?> RunInOneRequest(long instanceId, long recordId, bool alsoMemo)
    {
        using var scope = NewScope();
        var sp = scope.ServiceProvider;
        var inst = (await sp.GetRequiredService<IApprovalInstanceRepository>().GetAsync(instanceId, CancellationToken.None))!;
        (await sp.GetRequiredService<ApprovalTransitionRunner>().RunAsync(inst, _r.Confirmed, null, CancellationToken.None))
            .IsSuccess.Should().BeTrue();
        await sp.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        if (alsoMemo)
        {
            var update = sp.GetRequiredService<IRequestHandler<UpdateRecordRequest, ServiceResult>>();
            var row = await sp.GetRequiredService<IRecordRepository>().GetAsync(recordId, CancellationToken.None);
            using (sp.GetRequiredService<ISystemIdentity>().Enter(null))
                (await update.Handle(new UpdateRecordRequest(recordId, V((_r.Memo, "改")), row!.RowVersion, null,
                    new HashSet<string> { $"f_{_r.Memo}" }), CancellationToken.None)).IsSuccess.Should().BeTrue();
            await sp.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        }
        return await sp.GetRequiredService<ApprovalBackstopStage>().RunAsync(CancellationToken.None);
    }

    private long ExtraModuleId() => Db.Context.Set<Module>().AsNoTracking().Single(m => m.Key == _r.Extra).Id;

    private async Task<ServiceResult> NewExtra(long poId, decimal amount)
    {
        var title = (await Detail(_r.Extra)).TitleFieldId!.Value;
        return await Send(new CreateRecordRequest(_r.Extra, V((title, "追加"), (_r.ExtraRef, poId), (_r.ExtraAmount, amount))));
    }
}
