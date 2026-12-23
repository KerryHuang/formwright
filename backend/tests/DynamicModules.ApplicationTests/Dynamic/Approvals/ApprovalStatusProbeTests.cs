using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.ApprovalService;
using DynamicModules.Domain.Approvals;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.ApplicationTests.Dynamic.Approvals;

/// <summary>
/// #550：狀態欄位對使用者看不到時，請求帶的狀態之後一定被丟掉；簽核入口（需簽核轉移 400、簽核中先撤回 409）與
/// 「進入變更狀態只能改狀態」也只看丟掉狀態後的輸入，看不到狀態的人送不同的候選狀態，回應都一樣，無法反推目前狀態。
/// 看得到狀態的人（含看得到但不可寫）照舊被擋。
/// </summary>
public class ApprovalStatusProbeTests : ApprovalTestBase
{
    protected override bool ScopePerRequest => true;

    private PurchaseRig _r = null!;
    private ApprovalFlow _flow = null!;

    /// <summary>草稿 → 已確認 需簽核；草稿 → 已退回、草稿 → 變更中 一般轉移（變更中是變更狀態）。組織成員看不到（或唯讀）狀態欄位。</summary>
    private async Task Rig(FieldAccess statusAccess)
    {
        _r = await BuildPurchase();
        _flow = await SeedFlow(_r, "po-p", _r.Confirmed, 1, Def(null, Stage("lead", Group(PurchaseLeadGroup))));
        var wf = await SaveWorkflow(_r, [Needs(_r.Draft, _r.Confirmed), Plain(_r.Draft, _r.Returned), Plain(_r.Draft, _r.Changing),
            Plain(_r.Changing, _r.Draft)],
            [.. AllStates(_r, _r.Draft).Where(s => s.OptionId != _r.Changing), new WorkflowState(_r.Changing, Editable: true, Amending: new AmendingFlag())]);
        wf.IsSuccess.Should().BeTrue(Dump(wf));
        await GrantEveryone(_r.Module);
        var everyone = Db.Context.Set<PermissionGroup>().AsNoTracking().Single(g => g.Key == "everyone").Id;
        if (statusAccess == FieldAccess.Hidden) await HideFor(_r.Module, _r.Status, everyone);
        else await ReadOnlyFor(_r.Module, _r.Status, everyone);
    }

    private static JsonElement? O(long id) => JsonSerializer.SerializeToElement($"opt_{id}");

    /// <summary>回應的可比較形狀：狀態類別、訊息鍵、錯誤鍵與訊息。</summary>
    private static string Shape(ServiceResult r) =>
        $"{r.IsSuccess}|{r.IsInvalid}|{r.IsConflict}|{r.MessageKey}|{r.Message}|" + string.Join(";", r.Errors.OrderBy(e => e.Key).Select(e => e.Key + "=" + string.Join("|", e.Value)));

    private async Task<string> PutAs(string user, long id, long state)
    {
        As(user);
        try
        {
            var res = await Put(id, new() { [$"f_{_r.Status}"] = O(state), [$"f_{_r.Memo}"] = JsonSerializer.SerializeToElement("改備註") });
            if (!res.IsSuccess) Db.Context.ChangeTracker.Clear();
            return Shape(res) is var s && res.IsSuccess ? "success" : s;
        }
        finally { As("admin"); }
    }

    /// <summary>看不到狀態的人：草稿單與已退回單（目前狀態不同、不是同一個起始狀態）各送四個候選狀態，八個回應全部一樣，狀態都沒變。</summary>
    [Fact]
    public async Task Candidate_states_get_the_same_answer_whatever_the_current_state_when_the_status_is_hidden()
    {
        await Rig(FieldAccess.Hidden);
        var draft = await NewPo(_r);
        var returned = await NewPo(_r, title: "已退回的單");
        (await Put(returned.Id, new() { [$"f_{_r.Status}"] = O(_r.Returned) })).IsSuccess.Should().BeTrue();

        var answers = new List<string>();
        foreach (var po in new[] { draft.Id, returned.Id })
            foreach (var state in new[] { _r.Confirmed, _r.Returned, _r.Changing, _r.Draft })
                answers.Add(await PutAs("emp1", po, state));

        answers.Distinct().Should().ContainSingle(string.Join(" / ", answers));
        StateOf(_r, draft.Id).Should().Be(_r.Draft);
        StateOf(_r, returned.Id).Should().Be(_r.Returned);
    }

    /// <summary>看不到狀態的人對簽核中的單送任何候選狀態（含目前狀態本身），一律「簽核中，不可修改」，不分「請先撤回」。</summary>
    [Fact]
    public async Task Pending_record_gives_the_same_answer_for_every_candidate_state_when_the_status_is_hidden()
    {
        await Rig(FieldAccess.Hidden);
        var po = await NewPo(_r);
        await SeedInstance(_r, _flow, recordId: po.Id);

        var answers = new List<string>();
        foreach (var state in new[] { _r.Draft, _r.Returned, _r.Confirmed })
        {
            As("emp1");
            try
            {
                var res = await Put(po.Id, new() { [$"f_{_r.Status}"] = O(state) });
                if (!res.IsSuccess) Db.Context.ChangeTracker.Clear();
                answers.Add(Shape(res));
            }
            finally { As("admin"); }
        }

        answers.Distinct().Should().ContainSingle(string.Join(" / ", answers));
        answers[0].Should().Contain(ApprovalMessages.Pending.Resolve(null));
    }

    /// <summary>
    /// 看得到但不可寫狀態的人（欄位唯讀）照舊（簽核設計 §5.3，主控裁決 #550 M1）：送需簽核的目標狀態回 400、整筆不存；
    /// 簽核中送非目前狀態回「請先撤回」。看得到狀態就沒有探測問題，不過濾。
    /// </summary>
    [Fact]
    public async Task Visible_but_read_only_status_still_gets_the_approval_rejections()
    {
        await Rig(FieldAccess.ReadOnly);
        var po = await NewPo(_r);

        As("emp1");
        try
        {
            var res = await Put(po.Id, new() { [$"f_{_r.Status}"] = O(_r.Confirmed), [$"f_{_r.Memo}"] = JsonSerializer.SerializeToElement("改備註") });
            if (!res.IsSuccess) Db.Context.ChangeTracker.Clear();
            res.Errors[$"f_{_r.Status}"].Should().Equal(ApprovalMessages.NeedsSubmit.Resolve(null));
        }
        finally { As("admin"); }
        Rec(po.Id).Values.ContainsKey($"f_{_r.Memo}").Should().BeFalse("整筆不存");
        StateOf(_r, po.Id).Should().Be(_r.Draft);

        await SeedInstance(_r, _flow, recordId: po.Id);
        As("emp1");
        try
        {
            var res = await Put(po.Id, new() { [$"f_{_r.Status}"] = O(_r.Returned) });
            if (!res.IsSuccess) Db.Context.ChangeTracker.Clear();
            res.MessageKey.Should().Be(MessageText.ApprovalWithdrawFirst, Dump(res));
        }
        finally { As("admin"); }
    }

    /// <summary>看得到、寫得了狀態的人（系統管理員）照舊：需簽核轉移 400，進入變更狀態同時改內容回「只能改狀態」。</summary>
    [Fact]
    public async Task Writable_status_still_gets_the_approval_and_amend_rejections()
    {
        await Rig(FieldAccess.Hidden);
        var po = await NewPo(_r);

        var approval = await Put(po.Id, new() { [$"f_{_r.Status}"] = O(_r.Confirmed) });
        approval.Errors[$"f_{_r.Status}"].Should().Equal(ApprovalMessages.NeedsSubmit.Resolve(null));
        Db.Context.ChangeTracker.Clear();
        var amend = await Put(po.Id, new() { [$"f_{_r.Status}"] = O(_r.Changing), [$"f_{_r.Memo}"] = JsonSerializer.SerializeToElement("改") });
        amend.IsInvalid.Should().BeTrue(Dump(amend));
        Dump(amend).Should().Contain("進入變更時不能同時修改內容");
        StateOf(_r, po.Id).Should().Be(_r.Draft);
    }
}
