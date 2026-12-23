using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Domain.Approvals;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.ApplicationTests.Dynamic.Approvals;

/// <summary>
/// #555：「只改了狀態沒有」的分辨（簽核中「請先撤回／不可修改」、進入變更狀態「只能改狀態」）只看欄位權限可寫的欄位。
/// 狀態寫得了、但某欄位看不到的人，送「改狀態＋隱藏欄位猜值」，猜中、猜錯、送空值、不帶的回應都一樣，不能反推隱藏欄位的值；
/// 改的是看得到、寫得了的欄位就照舊算有變更。
/// </summary>
public class ApprovalHiddenFieldProbeTests : ApprovalTestBase
{
    protected override bool ScopePerRequest => true;

    private PurchaseRig _r = null!;
    private ApprovalFlow _flow = null!;

    private static JsonElement? O(long id) => JsonSerializer.SerializeToElement($"opt_{id}");
    private static JsonElement? S(string s) => JsonSerializer.SerializeToElement(s);

    private static string Shape(ServiceResult r) =>
        $"{r.IsSuccess}|{r.IsInvalid}|{r.IsConflict}|{r.MessageKey}|{r.Message}|" + string.Join(";", r.Errors.OrderBy(e => e.Key).Select(e => e.Key + "=" + string.Join("|", e.Value)));

    /// <summary>草稿 → 已確認 需簽核；草稿 → 已退回、草稿 → 變更中 一般轉移（變更中是變更狀態）。組織成員看不到備註，備註存「秘密」。</summary>
    private async Task<long> Rig()
    {
        _r = await BuildPurchase();
        _flow = await SeedFlow(_r, "po-h", _r.Confirmed, 1, Def(null, Stage("lead", Group(PurchaseLeadGroup))));
        var wf = await SaveWorkflow(_r, [Needs(_r.Draft, _r.Confirmed), Plain(_r.Draft, _r.Returned), Plain(_r.Draft, _r.Changing),
            Plain(_r.Changing, _r.Draft)],
            [.. AllStates(_r, _r.Draft).Where(s => s.OptionId != _r.Changing), new WorkflowState(_r.Changing, Editable: true, Amending: new AmendingFlag())]);
        wf.IsSuccess.Should().BeTrue(Dump(wf));
        await GrantEveryone(_r.Module);
        var everyone = Db.Context.Set<PermissionGroup>().AsNoTracking().Single(g => g.Key == "everyone").Id;
        await HideFor(_r.Module, _r.Memo, everyone);

        var po = await NewPo(_r);
        (await Put(po.Id, new() { [$"f_{_r.Memo}"] = S("秘密") })).IsSuccess.Should().BeTrue();
        return po.Id;
    }

    private (string Name, Dictionary<string, JsonElement?> Extra)[] Guesses() =>
    [
        ("猜中", new() { [$"f_{_r.Memo}"] = S("秘密") }),
        ("猜錯", new() { [$"f_{_r.Memo}"] = S("猜錯") }),
        ("空值", new() { [$"f_{_r.Memo}"] = null }),
        ("不帶", new()),
    ];

    private async Task<string> PutAs(string user, long id, Dictionary<string, JsonElement?> input)
    {
        As(user);
        try
        {
            var res = await Put(id, input);
            if (!res.IsSuccess) Db.Context.ChangeTracker.Clear();
            return Shape(res);
        }
        finally { As("admin"); }
    }

    private async Task<List<string>> ProbeAsync(long id, long toState)
    {
        var answers = new List<string>();
        foreach (var (_, extra) in Guesses())
            answers.Add(await PutAs("emp1", id, new Dictionary<string, JsonElement?>(extra) { [$"f_{_r.Status}"] = O(toState) }));
        return answers;
    }

    [Fact]
    public async Task Pending_record_answers_the_same_whatever_the_hidden_field_guess()
    {
        var id = await Rig();
        await SeedInstance(_r, _flow, recordId: id);

        var answers = await ProbeAsync(id, _r.Returned);

        answers.Distinct().Should().ContainSingle(string.Join(" / ", answers));
        answers[0].Should().Contain(MessageText.ApprovalWithdrawFirst, "只改狀態（隱藏欄位不算變更）就是請先撤回");
        StateOf(_r, id).Should().Be(_r.Draft);
    }

    /// <summary>進入變更狀態「只能改狀態」也一樣：隱藏欄位的猜值不算內容變更，四種猜法都照只改狀態處理（轉進變更中）。</summary>
    [Fact]
    public async Task Entering_amend_answers_the_same_whatever_the_hidden_field_guess()
    {
        var id = await Rig();

        var answers = new List<string>();
        foreach (var (_, extra) in Guesses())
        {
            answers.Add(await PutAs("emp1", id, new Dictionary<string, JsonElement?>(extra) { [$"f_{_r.Status}"] = O(_r.Changing) }));
            StateOf(_r, id).Should().Be(_r.Changing, string.Join(" / ", answers));
            (await Put(id, new() { [$"f_{_r.Status}"] = O(_r.Draft) })).IsSuccess.Should().BeTrue("轉回草稿再試下一種猜法");
        }

        answers.Should().AllSatisfy(a => a.Should().StartWith("True|", string.Join(" / ", answers)));
        Rec(id).Values[$"f_{_r.Memo}"]!.Value.GetString().Should().Be("秘密", "隱藏欄位的輸入被丟掉");
    }

    /// <summary>反向：同一個人改的是看得到、寫得了的欄位，照舊算有變更——簽核中回「不可修改」，進入變更狀態回「只能改狀態」。</summary>
    [Fact]
    public async Task Visible_writable_field_still_counts_as_a_change()
    {
        var id = await Rig();
        var withDue = new Dictionary<string, JsonElement?> { [$"f_{_r.DueDate}"] = S("2026-12-31") };

        var amend = await PutAs("emp1", id, new(withDue) { [$"f_{_r.Status}"] = O(_r.Changing) });
        amend.Should().Contain("進入變更時不能同時修改內容");
        StateOf(_r, id).Should().Be(_r.Draft);

        await SeedInstance(_r, _flow, recordId: id);
        var pending = await PutAs("emp1", id, new(withDue) { [$"f_{_r.Status}"] = O(_r.Returned) });
        pending.Should().Contain(MessageText.ApprovalPending);
    }
}
