using DynamicModules.Application.Dynamic.DemoService.Scenarios;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic.Demo;

/// <summary>
/// Demo 的簡化 MRP（s4p5 設計 §16、T-P42）：訂單 10 張餐桌自動開工令後，桌面板建議工令 7 片、請購草稿三列；
/// 沒填供應方式、停用的品項不建議；生管改過工令後重跑，工令保留、請購重建；生管自己執行被擋。
/// </summary>
[Collection(DemoGeneratedCollection.Name)]
public class MrpScenarioTests(DemoGeneratedFixture fx)
{
    private const string Run = MrpScenario.RunModule, Line = "prod-mrp-line", Wo = "prod-workorder", PrLine = "pur-pr-line";

    private async Task<DynamicRecordResponse> Full(long id, string user = "admin") => (DynamicRecordResponse)(await fx.As(user, new GetRecordRequest(id))).Data!;

    private async Task<DynamicRecordResponse> RunOf(string remark)
    {
        var key = await fx.Key(Run, "備註");
        return await Full((await fx.Records(Run)).Single(r => DemoGeneratedFixture.Text(r, key) == remark).Id);
    }

    private static decimal? Number(DynamicRecordResponse r, string key) => r.Values.GetValueOrDefault(key)?.GetDecimal();

    /// <summary>結果明細：品名 → 淨需求、建議數量、處理結果的中文。</summary>
    private async Task<Dictionary<string, (decimal? Net, decimal? Qty, string Result)>> RowsOf(DynamicRecordResponse run)
    {
        var (item, net, qty, result) = (await fx.Key(Line, "品項"), await fx.Key(Line, "淨需求"), await fx.Key(Line, "建議數量"), await fx.Key(Line, "處理結果"));
        var names = new Dictionary<string, string>();
        foreach (var label in new[] { "已建議", "不缺", "供應方式未設定", "品項已停用，未建議", "有單據算不出庫存數量，未建議", "單位已停用未建議", "採購未開啟，未產生請購" })
            names[(await fx.Opt(Line, "處理結果", label))!] = label;
        return run.Details![Line].ToDictionary(l => l.References[item].Title!, l => (Number(l, net), Number(l, qty), names[DemoGeneratedFixture.Text(l, result)!]));
    }

    [Fact]
    public async Task TP42_FirstRun_SuggestsSevenTops_AndThreePurchaseLines()
    {
        fx.Generated();
        var run = await RunOf(MrpScenario.FirstRemark);
        run.CreatedUserId.Should().Be("ops01");
        var rows = await RowsOf(run);
        rows.Where(r => r.Value.Result == "已建議").ToDictionary(r => r.Key, r => (r.Value.Net, r.Value.Qty)).Should().BeEquivalentTo(new Dictionary<string, (decimal?, decimal?)>
        {
            ["桌面板"] = (7m, 7m), ["加固桌腳"] = (20m, 20m), ["實木板材"] = (2.85m, 2.85m), ["塗料"] = (1.4m, 1m)
        });
        rows["木作餐桌"].Result.Should().Be("不缺", "訂單確認已經自動開工令");
        rows["法蘭墊片"].Result.Should().Be("供應方式未設定");
        rows["舊式角鐵"].Result.Should().Be("品項已停用，未建議");
        rows.Where(r => r.Value.Result is not ("已建議" or "不缺")).Should().HaveCount(2);
        foreach (var label in new[] { "建議工令數", "產生單據張數" }) Number(run, await fx.Key(Run, label)).Should().Be(label == "建議工令數" ? 1 : 2);
    }

    [Fact]
    public async Task TP42_Rerun_KeepsTheTouchedWorkorder_RebuildsTheRequisition()
    {
        fx.Generated();
        var (first, again) = (await RunOf(MrpScenario.FirstRemark), await RunOf(MrpScenario.RerunRemark));
        Number(again, await fx.Key(Run, "回收張數")).Should().Be(1);
        (await RowsOf(again))["桌面板"].Result.Should().Be("不缺", "改過的工令保留並算進供給");
        var wo = (first.PlanOutputs ?? []).Should().ContainSingle("請購草稿已回收").Subject;
        wo.ModuleKey.Should().Be(Wo);
        DemoGeneratedFixture.Text(await Full(wo.RecordId), await fx.Key(Wo, "備註")).Should().Be(MrpScenario.TouchedRemark);
        var pr = await Full(again.PlanOutputs.Should().ContainSingle().Subject.RecordId);
        pr.Details![PrLine].Should().HaveCount(3);
        var supplier = await fx.Key(PrLine, "供應商");
        pr.Details[PrLine].Select(l => l.References[supplier].Title).Distinct().Should().HaveCount(2, "轉採購會拆成兩張");
    }

    /// <summary>生管自己按「執行 MRP」被擋，訊息一次列出缺的權限，不留紀錄。</summary>
    [Fact]
    public async Task TP42_PlannerCannotRunIt()
    {
        fx.Generated();
        var before = (await fx.Records(Run)).Count;
        var res = await fx.As("planner01", new CreateRecordRequest((await fx.Module(Run)).Key, []));
        res.IsSuccess.Should().BeFalse();
        res.Message.Should().Contain("採購單").And.Contain("請購單").And.Contain("庫存異動");
        (await fx.Records(Run)).Should().HaveCount(before);
    }
}
