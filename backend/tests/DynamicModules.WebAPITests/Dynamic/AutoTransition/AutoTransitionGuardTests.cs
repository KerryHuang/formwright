using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.TraceTotalRig;

namespace DynamicModules.WebAPITests.Dynamic.AutoTransition;

/// <summary>
/// s2e 設計 §9.3 T-B1(3)（設計器保存）、T-B2(8)（簽核中）、T-B2(11)（依賴保護）、T-B2(12)（檢查看得到轉移後狀態）、
/// T-B1(2) 設計器事件（驗證第 4 條）。
/// </summary>
[Trait("Category", "Postgres")]
public class AutoTransitionGuardTests(TestApp app) : IClassFixture<TestApp>
{
    private readonly AutoTransitionRig _rig = new(app);
    private TraceTotalRig T => _rig.Trace;

    private async Task<JsonElement> WorkflowAsync(AutoTransitionRig.Auto a) =>
        await JsonOf(await T.Admin.GetAsync($"{Base}/modules/{a.R.Tgt}/workflow"));

    /// <summary>把讀到的狀態機原樣送回（transitions 可改寫）。</summary>
    private Task<HttpResponseMessage> SaveAsync(AutoTransitionRig.Auto a, JsonElement wf, Func<JsonElement, IEnumerable<object>>? transitions = null,
        Func<JsonElement, object>? state = null) =>
        T.Admin.PutAsJsonAsync($"{Base}/modules/{a.R.Tgt}/workflow", new
        {
            statusFieldId = wf.GetProperty("statusFieldId").GetInt64(),
            initialOptionId = wf.GetProperty("initialOptionId").GetInt64(),
            states = wf.GetProperty("states").EnumerateArray().Select(s => state?.Invoke(s) ?? JsonSerializer.Deserialize<object>(s.GetRawText())!).ToArray(),
            transitions = (transitions?.Invoke(wf) ?? wf.GetProperty("transitions").EnumerateArray()
                .Select(t => (object)new { from = t.GetProperty("from").GetInt64(), to = t.GetProperty("to").GetInt64(), groupIds = Array.Empty<long>() })).ToArray()
        });

    private Workflow Stored(AutoTransitionRig.Auto a) => T.Query(db => db.Set<Workflow>().Single(w => w.ModuleId == a.TgtModuleId));

    [Fact]
    public async Task TB1_3_DesignerSave_WithoutAuto_Keeps_RemovedOrDifferent_400()
    {
        var a = await _rig.SetupAsync();
        var wf = await WorkflowAsync(a);
        wf.GetProperty("transitions").EnumerateArray().Single(t => t.GetProperty("to").GetInt64() == a.Done)
            .GetProperty("auto").GetProperty("fieldId").GetInt64().Should().Be(a.R.GotId, "結構回應帶 auto，給狀態流程分頁顯示");

        // 沒帶 auto → 保留
        await OkAsync(await SaveAsync(a, wf));
        Stored(a).Find(a.R.Open, a.Done)!.Auto.Should().NotBeNull();

        // 移除整條自動轉移 → 400
        var removed = await SaveAsync(a, wf, w => w.GetProperty("transitions").EnumerateArray()
            .Where(t => t.GetProperty("to").GetInt64() != a.Done)
            .Select(t => (object)new { from = t.GetProperty("from").GetInt64(), to = t.GetProperty("to").GetInt64(), groupIds = Array.Empty<long>() }));
        (await StatusBodyAsync(removed, HttpStatusCode.BadRequest)).Should().Contain("自動轉移由積木包定義");

        // 帶了不同的 auto → 400
        var changed = await SaveAsync(a, wf, w => w.GetProperty("transitions").EnumerateArray().Select(t => t.GetProperty("to").GetInt64() == a.Done
            ? (object)new { from = t.GetProperty("from").GetInt64(), to = a.Done, groupIds = Array.Empty<long>(),
                auto = new { linesModuleId = a.R.TgtLineModuleId, match = "any", fieldId = a.R.GotId, op = "gte", compareFieldId = a.R.QtyId } }
            : new { from = t.GetProperty("from").GetInt64(), to = t.GetProperty("to").GetInt64(), groupIds = Array.Empty<long>() }));
        (await StatusBodyAsync(changed, HttpStatusCode.BadRequest)).Should().Contain("自動轉移由積木包定義");
        Stored(a).Find(a.R.Open, a.Done)!.Auto!.Match.Should().Be("all");
    }

    [Fact]
    public async Task TB1_3_DesignerConflictingTransitions_OrAutoGroups_400_OtherManualKept()   // 審查 2：合併後的完整候選跑第 2 條
    {
        var a = await _rig.SetupAsync();
        var r = a.R;
        var wf = await WorkflowAsync(a);
        IEnumerable<object> Same(JsonElement w) => w.GetProperty("transitions").EnumerateArray()
            .Select(t => (object)new { from = t.GetProperty("from").GetInt64(), to = t.GetProperty("to").GetInt64(), groupIds = Array.Empty<long>() });

        // 另加進入 done 的手動轉移（closed → done）→ 400
        var into = await SaveAsync(a, wf, w => Same(w).Append(new { from = r.Closed, to = a.Done, groupIds = Array.Empty<long>() }));
        (await StatusBodyAsync(into, HttpStatusCode.BadRequest)).Should().Contain("不能另有進入");
        // 顯式反向（done → open）→ 400
        var reverse = await SaveAsync(a, wf, w => Same(w).Append(new { from = a.Done, to = r.Open, groupIds = Array.Empty<long>() }));
        (await StatusBodyAsync(reverse, HttpStatusCode.BadRequest)).Should().Contain("不能另有手動轉移");
        // auto 列改群組 → 400
        var group = T.Query(db => db.Set<PermissionGroup>().OrderBy(g => g.Id).First().Id);
        var grouped = await SaveAsync(a, wf, w => w.GetProperty("transitions").EnumerateArray().Select(t => (object)new
        {
            from = t.GetProperty("from").GetInt64(), to = t.GetProperty("to").GetInt64(),
            groupIds = t.GetProperty("to").GetInt64() == a.Done && t.GetProperty("from").GetInt64() == r.Open ? new[] { group } : Array.Empty<long>()
        }));
        (await StatusBodyAsync(grouped, HttpStatusCode.BadRequest)).Should().Contain("群組或簽核");
        var stored = Stored(a);
        stored.Transitions.Should().HaveCount(4, "全部被擋，原樣保留");
        stored.Find(a.Done, r.Closed).Should().NotBeNull();
        // 合法的其他手動轉移照常可加（closed → done 以外，例如 done → closed 改群組）
        await OkAsync(await SaveAsync(a, wf, w => w.GetProperty("transitions").EnumerateArray().Select(t => (object)new
        {
            from = t.GetProperty("from").GetInt64(), to = t.GetProperty("to").GetInt64(),
            groupIds = t.GetProperty("from").GetInt64() == a.Done ? new[] { group } : Array.Empty<long>()
        })));
        Stored(a).Find(a.Done, r.Closed)!.GroupIds.Should().Equal(group);
        Stored(a).Find(r.Open, a.Done)!.Auto.Should().NotBeNull();
    }

    [Fact]
    public async Task TB2_11_WorkflowDependencies_400()
    {
        var a = await _rig.SetupAsync();
        var wf = await WorkflowAsync(a);
        // 把 done 標成唯讀 → 400
        var readOnly = await SaveAsync(a, wf, state: s => s.GetProperty("optionId").GetInt64() == a.Done
            ? new { optionId = a.Done, readOnly = true } : JsonSerializer.Deserialize<object>(s.GetRawText())!);
        (await StatusBodyAsync(readOnly, HttpStatusCode.BadRequest)).Should().Contain("自動轉移");
        // 刪狀態機 → 400
        (await StatusBodyAsync(await T.Admin.DeleteAsync($"{Base}/modules/{a.R.Tgt}/workflow"), HttpStatusCode.BadRequest)).Should().Contain("自動轉移");
        Stored(a).AutoTransitions.Should().ContainSingle();
    }

    [Fact]
    public async Task TB2_11_FieldDependencies_400_AndDeleteCheckListsAutoTransition()
    {
        var a = await _rig.SetupAsync();
        var r = a.R;
        // 停用條件欄位與比較欄位 → 400 FieldUsedByAutoTransition
        foreach (var id in new[] { r.GotId, r.QtyId })
        {
            var res = await T.Admin.PutAsJsonAsync($"{Base}/fields/{id}/status", new { status = "Inactive" });
            (await StatusBodyAsync(res, HttpStatusCode.BadRequest)).Should().Contain("被自動轉移引用");
        }
        // 刪除預檢列出 autoTransition
        var check = await JsonOf(await T.Admin.GetAsync($"{Base}/fields/{r.QtyId}/delete-check"));
        check.GetProperty("blockers").EnumerateArray().Select(b => b.GetProperty("kind").GetString()).Should().Contain("autoTransition", check.ToString());
        await OkAsync(await T.Admin.PostAsync($"{Base}/modules/{r.TgtLine}/deactivate", null));
        var moduleCheck = await JsonOf(await T.Admin.GetAsync($"{Base}/modules/{r.TgtLine}/delete-check"));
        moduleCheck.GetProperty("blockers").EnumerateArray().Select(b => b.GetProperty("kind").GetString()).Should().Contain("autoTransition", moduleCheck.ToString());
    }

    [Fact]
    public async Task TB1_2_DesignerEvent_TriggeredByAutoPair_400()
    {
        var a = await _rig.SetupAsync();
        var r = a.R;
        foreach (var (from, to) in new[] { (r.Open, a.Done), (a.Done, r.Open) })
        {
            var res = await T.Admin.PostAsJsonAsync($"{Base}/events", new
            {
                key = "ev-" + Guid.NewGuid().ToString("N")[..8], name = new Dictionary<string, string> { ["zh-TW"] = "e" }, sourceModuleKey = r.Tgt, active = true,
                definition = new
                {
                    trigger = new { on = "transition", fromStates = new[] { from }, toState = to },
                    effects = new object[] { new { code = "mk", kind = "create", targetModuleKey = r.Job, set = new object[] { new { to = r.JobAmountId, @const = 1 } } } }
                }
            });
            (await StatusBodyAsync(res, HttpStatusCode.BadRequest)).Should().Contain("自動轉移");
        }
    }

    [Fact]
    public async Task TB2_12_CheckSeesAutoTransitionedState_RollsBackWhole()
    {
        var a = await _rig.SetupAsync();
        var r = a.R;
        var h = await T.TargetAsync(r, 2);
        // 「狀態是 done 的筆數 ≤ 0」：自動轉到 done 的過帳整筆 400
        var key = "chk-" + Guid.NewGuid().ToString("N")[..8];
        var created = await T.Admin.PostAsJsonAsync($"{Base}/checks", new
        {
            key, name = new Dictionary<string, string> { ["zh-TW"] = key }, moduleKey = r.Tgt, active = true,
            definition = new
            {
                where = new { all = new object[] { new { field = a.StatusFieldId, op = "eq", value = $"opt_{a.Done}" } } },
                function = "count", assert = new { op = "lte", limit = new { @const = 0 } },
                message = new Dictionary<string, string> { ["zh-TW"] = "不能完成" }
            }
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var res = await T.ShipAsync(r, r.Posted, (h.Lines[0], 2));
        (await StatusBodyAsync(res, HttpStatusCode.BadRequest)).Should().Contain("不能完成");
        (await _rig.StateAsync(a, h.Id)).Should().Be(r.Open);
        (await T.SavedAsync(r, h.Id, h.Lines[0], r.Got) ?? 0).Should().Be(0);
    }
}
