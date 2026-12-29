using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.WebAPITests.Dynamic.AutoTransition;
using FluentAssertions;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 履約與自動轉移碰到上游狀態時，訊息不透露看不到的狀態與欄位（vg1 設計 §7.6，VG-21、VG-30）。
/// 其他入口：追溯守衛與轉換見 <see cref="TraceGuardTests"/>，手動動作與佔用見 <see cref="AllocationSourceTests"/>，參照見 <see cref="RefGuardTests"/>。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class VisibilityStatusTests(TestApp app) : IClassFixture<TestApp>
{
    private const string NotEditable = "此記錄目前不可修改", Warehouse = ConversionQuantityRig.WarehouseGroup, Keeper = ConversionQuantityRig.KeeperUser;

    /// <summary>
    /// 上游已結案（鎖定下游）時，下游減少它的履約量、改掛到別的上游、取消。看得到時照舊列出上游；狀態看不到、上游在範圍外、
    /// 或（會寫出履約欄位名稱的那種）履約欄位看不到時是通用 409。
    /// </summary>
    [Theory]
    [InlineData("reduce", "status")]
    [InlineData("reduce", "scope")]
    [InlineData("reduce", "field")]
    [InlineData("relink", "status")]
    [InlineData("cancel", "status")]
    [InlineData("cancel", "scope")]
    public async Task VG21_LockedUpstream_ReduceRelinkCancel(string act, string hidden)
    {
        var rig = new TraceTotalRig(app);
        var r = await rig.SetupAsync();
        rig.Db(db =>
        {
            var tgt = db.Set<Module>().Single(m => m.Key == r.Tgt).Id;
            var wf = db.Set<Workflow>().Single(w => w.ModuleId == tgt);
            wf.States = [.. wf.States.Select(s => s.OptionId == r.Closed ? s with { LocksDownstream = true } : s)];
        });
        var closed = await rig.TargetAsync(r, 10);
        var open = await rig.TargetAsync(r, 10);
        var ship = await rig.ShipOkAsync(r, r.Posted, (closed.Lines[0], 5));
        var row = (await rig.GetAsync(ship)).GetProperty("details").GetProperty(r.ShipLine)[0].GetProperty("id").GetInt64();
        await TraceTotalRig.OkAsync(await rig.SetAsync(closed.Id, new() { [r.TgtStatus] = $"opt_{r.Closed}" }));
        var keeper = app.AsUser(Keeper);
        async Task<string> Act() => await VisibilityTestKit.OutcomeAsync(act switch
        {
            "reduce" => await rig.SetLinesAsAsync(keeper, ship, r.ShipLine, (row, new() { [r.ShipQty] = 3 })),
            "relink" => await rig.SetLinesAsAsync(keeper, ship, r.ShipLine, (row, new() { [r.ShipTrace] = open.Lines[0] })),
            _ => await rig.SetAsync(ship, new() { [r.ShipStatus] = $"opt_{r.Void}" }, keeper)
        });

        (await Act()).Should().StartWith("409").And.Contain("上游單據已結案：");

        if (hidden == "scope") VisibilityTestKit.OwnOnly(app, r.Tgt, Warehouse);
        else VisibilityTestKit.HideField(app, hidden == "field" ? r.GotId : long.Parse(r.TgtStatus[2..]), Warehouse);
        var outcome = await Act();
        outcome.Should().StartWith("409").And.Contain(NotEditable).And.NotContain("TraceUpstreamLocked").And.NotContain("上游").And.NotContain("params");
        (await rig.SavedAsync(r, closed.Id, closed.Lines[0], r.Got)).Should().Be(5, "整筆回滾");
    }

    /// <summary>VG-30：自動轉移的上游正在簽核。看不到狀態時是通用 409、沒有代碼；只有標題看不到時沿用不點名的現行句子。</summary>
    [Fact]
    public async Task VG30_AutoTransition_UpstreamUnderApproval_HiddenState_GenericConflict()
    {
        var auto = new AutoTransitionRig(app);
        var a = await auto.SetupAsync();
        var (rig, r) = (auto.Trace, a.R);
        var h = await rig.TargetAsync(r, 2);
        rig.Db(db => db.Set<ApprovalInstance>().Add(new ApprovalInstance
        {
            RecordId = h.Id, ModuleId = a.TgtModuleId, FromOptionId = r.Open, ToOptionId = r.Closed, Status = ApprovalInstanceStatus.Pending,
            TitleSnapshot = "T", SubmittedTime = DateTime.Now, RowVersion = "x", OperationId = Guid.NewGuid().ToString()
        }));
        var ship = await rig.ShipOkAsync(r, r.Draft, (h.Lines[0], 2));
        async Task<string> Post() => await VisibilityTestKit.OutcomeAsync(await rig.SetAsync(ship, new() { [r.ShipStatus] = $"opt_{r.Posted}" }, app.AsUser(Keeper)));

        (await Post()).Should().StartWith("409").And.Contain("T正在簽核");
        VisibilityTestKit.HideField(app, long.Parse(r.TgtTitle[2..]), Warehouse);
        (await Post()).Should().StartWith("409").And.Contain("上游單據正在簽核");
        VisibilityTestKit.HideField(app, a.StatusFieldId, Warehouse);
        (await Post()).Should().StartWith("409").And.Contain(NotEditable).And.NotContain("簽核").And.NotContain("\"code\"");
        (await auto.StateAsync(a, h.Id)).Should().Be(r.Open);
    }
}
