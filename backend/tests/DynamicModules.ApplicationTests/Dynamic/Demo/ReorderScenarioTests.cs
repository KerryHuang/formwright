using DynamicModules.Application.Dynamic.DemoService.Scenarios;
using DynamicModules.Application.Dynamic.PlanService;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.ApplicationTests.Dynamic.Demo;

/// <summary>
/// Demo 的安全庫存補貨（s4p4 設計 §16、T-P42）：採購人員手動檢查，螺絲包補 500、氣泡水補 2 棧板，產生一張請購單草稿；
/// 自製品不建議、預設採購單位停用改用庫存單位；排程指定倉管時權限不足，留一筆失敗紀錄。
/// </summary>
[Collection(DemoGeneratedCollection.Name)]
public class ReorderScenarioTests(DemoGeneratedFixture fx)
{
    private const string Run = "pur-reorder-run", Line = "pur-reorder-line", Pr = "pur-pr", PrLine = "pur-pr-line";

    private async Task<DynamicRecordResponse> Full(long id, string user = "admin") =>
        (DynamicRecordResponse)(await fx.As(user, new GetRecordRequest(id))).Data!;

    private async Task<DynamicRecordResponse> RunOf(string trigger)
    {
        var (key, option) = (await fx.Key(Run, "觸發方式"), await fx.Opt(Run, "觸發方式", trigger));
        return await Full((await fx.Records(Run)).Single(r => DemoGeneratedFixture.Text(r, key) == option).Id);
    }

    private async Task<decimal?> Number(DynamicRecordResponse row, string label) =>
        row.Values.GetValueOrDefault(await fx.Key(Line, label))?.GetDecimal();

    [Fact]
    public async Task TP42_ManualRun_SuggestsScrewsAndTwoPallets_IntoOneDraft()
    {
        fx.Generated();
        var run = await RunOf("手動");
        run.CreatedUserId.Should().Be("buyer01");
        DemoGeneratedFixture.Text(run, await fx.Key(Run, "備註")).Should().Be(ReorderScenario.RunRemark);
        DemoGeneratedFixture.Text(run, await fx.Key(Run, "狀態")).Should().Be(await fx.Opt(Run, "狀態", "成功"));

        var item = await fx.Key(Line, "品項");
        DynamicRecordResponse LineOf(string name) => run.Details![Line].Single(l => l.References[item].Title!.Contains(name));
        var (result, notes, unit) = (await fx.Key(Line, "處理結果"), await fx.Key(Line, "說明"), await fx.Key(Line, "建議單位"));
        var suggested = await fx.Opt(Line, "處理結果", "已建議");

        var screws = LineOf("螺絲包");
        (await Number(screws, "可用量")).Should().Be(0);
        (await Number(screws, "建議量（庫存單位）")).Should().Be(500, "最低 200、一次補 500");
        DemoGeneratedFixture.Text(screws, result).Should().Be(suggested);

        var water = LineOf("氣泡水");
        (await Number(water, "建議量（庫存單位）")).Should().Be(2880, "可用量 {0}、供給合計 {1}", await Number(water, "可用量"), await Number(water, "供給合計"));
        (await Number(water, "建議數量")).Should().Be(2);
        water.References[unit].Title.Should().Contain("棧板");

        var tape = LineOf("封箱膠帶");
        (await Number(tape, "建議數量")).Should().Be(30, "預設採購單位（箱）停用，改用庫存單位");
        tape.Values[notes]!.Value.EnumerateArray().Select(v => v.GetString()).Should().Equal(await fx.Opt(Line, "說明", "預設採購單位已停用，改用庫存單位"));

        var stand = LineOf("展示架");
        DemoGeneratedFixture.Text(stand, result).Should().Be(await fx.Opt(Line, "處理結果", "自製品，這版不產生建議"));
        (await Number(stand, "建議數量")).Should().BeNull();

        var output = run.PlanOutputs.Should().ContainSingle().Subject;
        var pr = await Full(output.RecordId);
        pr.CreatedUserId.Should().Be("buyer01");
        DemoGeneratedFixture.Text(pr, await fx.Key(Pr, "狀態")).Should().Be(await fx.Opt(Pr, "狀態", "草稿"));
        pr.Details![PrLine].Should().HaveCount(run.Details![Line].Count(l => DemoGeneratedFixture.Text(l, result) == suggested));
    }

    [Fact]
    public async Task TP42_ScheduledRun_AsKeeper_LeavesAFailedRun_ThenScheduleIsReassignedAndOff()
    {
        fx.Generated();
        var run = await RunOf("排程");
        DemoGeneratedFixture.Text(run, await fx.Key(Run, "狀態")).Should().Be(await fx.Opt(Run, "狀態", "失敗"));
        DemoGeneratedFixture.Text(run, await fx.Key(Run, "失敗原因")).Should().StartWith("執行這個計畫需要").And.Contain("權限");
        run.Details!.GetValueOrDefault(Line, []).Should().BeEmpty();
        (run.PlanOutputs ?? []).Should().BeEmpty();
        (await fx.Host.Db.Context.Set<Notification>().AsNoTracking().Where(n => n.Kind == NotificationKinds.PlanRunFailed).Select(n => n.UserId).ToListAsync())
            .Should().Contain(["admin", "keeper01"]);

        var plan = ((PlanSettingsResponse)(await fx.As("admin", new ListPlanSettingsRequest())).Data!).Plans.Single(p => p.Key == ReorderScenario.PlanKey);
        plan.Active.Should().BeFalse();
        plan.RunAsUserId.Should().Be("buyer01");
    }

    /// <summary>倉管自己按「立即檢查」也被擋，不留執行紀錄。</summary>
    [Fact]
    public async Task TP42_KeeperCannotRunIt()
    {
        fx.Generated();
        var module = (await fx.Module(Run)).Key;
        var before = (await fx.Records(Run)).Count;
        (await fx.As("keeper01", new CreateRecordRequest(module, []))).IsSuccess.Should().BeFalse();
        (await fx.Records(Run)).Should().HaveCount(before);
    }
}
