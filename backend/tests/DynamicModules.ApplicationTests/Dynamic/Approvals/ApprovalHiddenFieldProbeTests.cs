using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Domain.Approvals;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.ApplicationTests.Dynamic.Approvals;

/// <summary>
/// #555：簽核中的單，「請先撤回」與「簽核中，不可修改」的分辨只看使用者能寫的輸入。狀態寫得了、但某欄位看不到的人，
/// 送「改狀態＋隱藏欄位猜值」，猜中、猜錯、不帶、送空值的回應都一樣，不能反推隱藏欄位的值。
/// </summary>
public class ApprovalHiddenFieldProbeTests : ApprovalTestBase
{
    protected override bool ScopePerRequest => true;

    private static JsonElement? O(long id) => JsonSerializer.SerializeToElement($"opt_{id}");
    private static JsonElement? S(string s) => JsonSerializer.SerializeToElement(s);

    private static string Shape(ServiceResult r) =>
        $"{r.IsSuccess}|{r.IsInvalid}|{r.IsConflict}|{r.MessageKey}|{r.Message}|" + string.Join(";", r.Errors.OrderBy(e => e.Key).Select(e => e.Key + "=" + string.Join("|", e.Value)));

    [Fact]
    public async Task Pending_record_answers_the_same_whatever_the_hidden_field_guess()
    {
        var r = await BuildPurchase();
        var flow = await SeedFlow(r, "po-h", r.Confirmed, 1, Def(null, Stage("lead", Group(PurchaseLeadGroup))));
        var wf = await SaveWorkflow(r, [Needs(r.Draft, r.Confirmed), Plain(r.Draft, r.Returned)], AllStates(r, r.Draft));
        wf.IsSuccess.Should().BeTrue(Dump(wf));
        await GrantEveryone(r.Module);
        var everyone = Db.Context.Set<PermissionGroup>().AsNoTracking().Single(g => g.Key == "everyone").Id;
        await HideFor(r.Module, r.Memo, everyone);

        var po = await NewPo(r);
        (await Put(po.Id, new() { [$"f_{r.Memo}"] = S("秘密") })).IsSuccess.Should().BeTrue();
        await SeedInstance(r, flow, recordId: po.Id);

        var guesses = new (string Name, Dictionary<string, JsonElement?> Extra)[]
        {
            ("猜中", new() { [$"f_{r.Memo}"] = S("秘密") }),
            ("猜錯", new() { [$"f_{r.Memo}"] = S("猜錯") }),
            ("空值", new() { [$"f_{r.Memo}"] = null }),
            ("不帶", new()),
        };
        var answers = new List<string>();
        foreach (var (name, extra) in guesses)
        {
            As("emp1");
            try
            {
                var input = new Dictionary<string, JsonElement?>(extra) { [$"f_{r.Status}"] = O(r.Returned) };
                var res = await Put(po.Id, input);
                if (!res.IsSuccess) Db.Context.ChangeTracker.Clear();
                answers.Add(name + "→" + Shape(res));
            }
            finally { As("admin"); }
        }

        answers.Select(a => a[(a.IndexOf('→') + 1)..]).Distinct().Should().ContainSingle(string.Join(" / ", answers));
        answers[0].Should().Contain(MessageText.ApprovalWithdrawFirst, "只改狀態（隱藏欄位不算變更）就是請先撤回");
        StateOf(r, po.Id).Should().Be(r.Draft);
    }
}
