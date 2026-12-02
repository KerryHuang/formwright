using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Entities.Dynamic;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic.AutoTransition;

/// <summary>
/// 自動轉移的夾具（s2e 設計 §9.3 T-B2，與業務無關）：沿用 <see cref="TraceTotalRig"/>（被追溯單 tgt 開立／結案、明細 got 由 ship 過帳計入），
/// tgt 多一個狀態「完成」，並宣告自動轉移 open ⇄ done（每一列 got ≥ qty）。狀態機只存正向 open → done，沒有 done → open（複審 R1）；
/// 另有 done → closed（手動）、closed → open（重開）。設計器不能宣告 auto，直接改庫（等同積木包宣告的結果）。
/// </summary>
public sealed class AutoTransitionRig(TestApp app)
{
    public TraceTotalRig Trace { get; } = new(app);
    public HttpClient Admin => Trace.Admin;

    public sealed record Auto(TraceTotalRig.Rig R, long Done, long TgtModuleId, long StatusFieldId);

    public async Task<Auto> SetupAsync(string match = AutoTransitionRule.All, string op = AutoTransitionRule.Gte, decimal? constant = null)
    {
        var r = await Trace.SetupAsync();
        var statusId = long.Parse(r.TgtStatus[2..]);
        var done = (await JsonOf(await Admin.PostAsJsonAsync($"{Base}/fields/{statusId}/options",
            new { label = new Dictionary<string, string> { ["zh-TW"] = "完成" }, color = (string?)null }))).GetProperty("id").GetInt64();
        var tgtId = Trace.Query(db => db.Set<Module>().Single(m => m.Key == r.Tgt).Id);
        Trace.Db(db =>
        {
            var wf = db.Set<Workflow>().Single(w => w.ModuleId == tgtId);
            wf.States = [.. wf.States, new WorkflowState(done)];
            var rule = new AutoTransitionRule(r.TgtLineModuleId, match, r.GotId, op, constant is null ? r.QtyId : null, constant);
            wf.Transitions =
            [
                new WorkflowTransition(r.Open, done, [], null, rule),
                new WorkflowTransition(r.Open, r.Closed, []), new WorkflowTransition(done, r.Closed, []), new WorkflowTransition(r.Closed, r.Open, [])
            ];
        });
        return new Auto(r, done, tgtId, statusId);
    }

    public async Task<long?> StateAsync(Auto a, long headerId)
    {
        var v = (await Trace.GetAsync(headerId)).GetProperty("values").GetProperty(a.R.TgtStatus).GetString();
        return v is null ? null : long.Parse(v[4..]);
    }

    public async Task<JsonElement[]> HistoryAsync(long id) =>
        (await JsonOf(await Admin.GetAsync($"{Base}/records/{id}/history?currentPage=1&pagesSize=100"))).GetProperty("items").EnumerateArray().ToArray();

    /// <summary>header 的狀態欄位歷程列（新到舊）。</summary>
    public async Task<JsonElement[]> StatusHistoryAsync(Auto a, long id) =>
        (await HistoryAsync(id)).Where(h => h.TryGetProperty("fieldKey", out var k) && k.GetString() == a.R.TgtStatus).ToArray();
}
