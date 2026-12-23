using DynamicModules.Application.Dynamic.ConversionService.Commands.ConvertRecord;
using DynamicModules.Application.Dynamic.ConversionService.Data;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord;
using static DynamicModules.Application.Dynamic.DemoService.DemoText;

namespace DynamicModules.Application.Dynamic.DemoService.Scenarios;

/// <summary>
/// 調撥、雜項出入庫、領退料的虛構資料（s2g3）：倉管建單。已過帳的成功路徑是調撥一張、雜項出（樣品）與報廢各一張、
/// 工令領料 10 與退料 4；被擋的分支留草稿給走查按過帳：調出倉庫存不足、退料超過已領（再退 7）。
/// 調出調入同倉存不了，不落資料，走查時手動建。沒開庫存時整段不做；沒開生產時領退料不填工令。
/// 工令用料（s4p3，設計 §16）：主倉先盤入加固桌腳、角鐵各 40；用料示範工令 6 張帶物料表 V2 的用料、手加一列法蘭墊片 6 後發放（法蘭墊片庫存只有 2，部分預留、有缺量），
/// 以「工令轉領料單」轉加固桌腳與角鐵各 24 並過帳（成功路徑）；被擋的分支：桌面板轉出的領料單留草稿（工令取消會被擋、訊息列出單號），
/// 退料單選「退回的用料」加固桌腳退 30（超過這一列已領 24，過帳會被擋）。沒開生產或沒有物料表時不做。
/// </summary>
public sealed class StockDocScenario : IDemoScenario
{
    public string Key => "stock-doc";
    public int Seed => 20261204;

    private const string Keeper = "keeper01";

    public const string TransferRemark = "調撥示範：主倉到成品倉 20", TransferShortRemark = "調撥示範：庫存不足，過帳會被擋";
    public const string SampleRemark = "雜項示範：樣品 3", ScrapRemark = "雜項示範：損壞報廢 2";
    public const string IssueRemark = "領料示範：工令領 10", ReturnRemark = "退料示範：退 4", OverReturnRemark = "退料示範：再退 7，過帳會被擋";
    public const string MaterialWorkorderRemark = "用料示範：發放預留、依物料表領料", MaterialIssueRemark = "用料示範：轉領料單領加固桌腳與角鐵",
        MaterialDraftRemark = "用料示範：轉出的草稿領料單（工令取消會被擋）", MaterialOverReturnRemark = "用料示範：退回加固桌腳 30，過帳會被擋";

    public void Plan(DemoPlan plan)
    {
        var warehouses = plan.Records.GetValueOrDefault("inv-warehouse", []);
        if (warehouses.Count < 2) return;
        var (main, finished) = (warehouses[0], warehouses[1]);
        var customer = MasterScenario.ForApp(plan, DemoCatalog.InventoryAppId).First(p => (string?)p.Facts["role"] == "customer");
        var workorder = plan.Records.GetValueOrDefault("prod-workorder", []).FirstOrDefault(w => w.Facts.GetValueOrDefault("inProgress") is true);
        var date = plan.Today.AddDays(-2);
        var at = plan.At(date);

        // 建一張單（草稿，一列），post 為 true 時接著過帳
        void Doc(string module, string remark, string itemNo, decimal qty, bool post, Func<DemoContext, (string, object?)[]> header,
            DemoRecord? order = null)
        {
            at = at.AddMinutes(10);
            var record = plan.Create($"inv-{module}", at, Keeper, $"{remark} 建立", ctx =>
            {
                var inv = ctx.Inventory!;
                var dateField = module == "misc" ? "entryDate" : $"{module}Date";
                var values = inv.Values(module, [.. header(ctx), (dateField, Iso(date)), ("status", inv.Opt(module, "draft")), ("remark", remark)]);
                if (order is not null) values[inv.Key("issue.workOrder")] = System.Text.Json.JsonSerializer.SerializeToElement(order.Id);
                return new CreateRecordRequest(inv.Ids.ModuleKeys[module], values, Details: new()
                {
                    [inv.Ids.ModuleKeys[$"{module}-line"]] =
                        [new DetailRowInput(null, inv.Values($"{module}-line", ("item", MasterScenario.ItemByNo(plan, itemNo).Id), ("qty", qty)), null)]
                });
            });
            if (!post) return;
            at = at.AddMinutes(5);
            plan.Update(record, at, Keeper, $"{remark} 過帳", (ctx, r) => new UpdateRecordRequest(r.Id,
                ctx.Inventory!.Values(module, ("status", ctx.Inventory.Opt(module, "posted"))), r.RowVersion));
        }

        Func<DemoContext, (string, object?)[]> Transfer() => _ => [("fromWarehouse", main.Id), ("toWarehouse", finished.Id)];
        Doc("transfer", TransferRemark, "PT-001", 20, true, Transfer());
        Doc("transfer", TransferShortRemark, MasterScenario.ShortageItemNo, 5, false, Transfer());

        Func<DemoContext, (string, object?)[]> Misc(string type, string reason, DemoRecord? partner = null) => ctx =>
            [("type", ctx.Inventory!.Opt("misc", type)), ("reason", ctx.Inventory.Opt("misc", reason)), ("warehouse", main.Id), ("partner", partner?.Id)];
        Doc("misc", SampleRemark, "PT-002", 3, true, Misc("misc-out", "sample", customer));
        Doc("misc", ScrapRemark, "PT-002", 2, true, Misc("scrap", "damaged"));

        Func<DemoContext, (string, object?)[]> Issue(string type) => ctx => [("type", ctx.Inventory!.Opt("issue", type)), ("warehouse", main.Id)];
        Doc("issue", IssueRemark, "PT-003", 10, true, Issue("issue"), workorder);
        Doc("issue", ReturnRemark, "PT-003", 4, true, Issue("issue-return"), workorder);
        // 沒開生產時沒有工令可檢查，不留這張
        if (workorder is not null) Doc("issue", OverReturnRemark, "PT-003", 7, false, Issue("issue-return"), workorder);
        PlanMaterials(plan, main, finished);
    }

    private static void PlanMaterials(DemoPlan plan, DemoRecord main, DemoRecord finished)
    {
        if (plan.Records.GetValueOrDefault("prod-bom", []).Count == 0
            || plan.Records.GetValueOrDefault(MasterScenario.ItemModule, []).FirstOrDefault(i => (string?)i.Facts.GetValueOrDefault("no") == MasterScenario.TableItemNo) is not { } table)
            return;
        var day = plan.Today.AddDays(-3);
        DateTime At(int addDays, int minute) => day.AddDays(addDays).ToDateTime(new TimeOnly(10, minute));
        const string planner = MesProductionScenario.Planner;
        var (strongLeg, bracket) = (MasterScenario.ItemByNo(plan, MasterScenario.StrongLegItemNo), MasterScenario.ItemByNo(plan, MasterScenario.BracketItemNo));

        // 木作餐桌的零件不在庫存的期初盤點裡：主倉先盤入加固桌腳、角鐵各 40（其他零件沒有庫存，發放時預留不到、列出缺量）
        var adjust = plan.Create("inv-adjust", At(-1, 0), Keeper, "用料示範 零件盤點入庫 建立", ctx => new CreateRecordRequest(ctx.Inventory!.Ids.ModuleKeys["adjust"],
            ctx.Inventory.Values("adjust", ("warehouse", main.Id), ("adjustDate", Iso(day.AddDays(-1))),
                ("reason", ctx.Inventory.Opt("adjust", "opening")), ("status", ctx.Inventory.Opt("adjust", "draft"))),
            Details: new()
            {
                [ctx.Inventory.Ids.ModuleKeys["adjust-line"]] = [.. new[] { strongLeg, bracket }.Select(it =>
                    new DetailRowInput(null, ctx.Inventory.Values("adjust-line", ("item", it.Id), ("qty", 40m)), null))]
            }));
        plan.Update(adjust, At(-1, 1), Keeper, "用料示範 零件盤點入庫 過帳", (ctx, r) => new UpdateRecordRequest(r.Id,
            ctx.Inventory!.Values("adjust", ("status", ctx.Inventory.Opt("adjust", "posted"))), r.RowVersion));

        // 物料表 V2（15 天前生效）的用料：桌面板 6、加固桌腳 24、角鐵 24、抽屜 6、桌框 6，依物料表明細順序；手加的法蘭墊片排最後
        var created = plan.Create("prod-workorder", At(0, 0), planner, $"{MaterialWorkorderRemark} 建立", ctx => new CreateRecordRequest(ctx.Ids.ModuleKeys["workorder"],
            ctx.Values("workorder", ("item", table.Id), ("itemName", "木作餐桌"), ("qty", 6m), ("plannedStart", Iso(day)), ("dueDate", Iso(day.AddDays(10))),
                ("priority", ctx.Opt("workorder", "normal")), ("remark", MaterialWorkorderRemark))));
        // 建立時事件依物料表帶出用料、工令版本跟著變，先重讀再加列
        var wo = plan.Adopt("prod-workorder", At(0, 5), planner, $"{MaterialWorkorderRemark} 加法蘭墊片", async (ctx, ct) =>
        {
            var current = await ctx.Sender.Send(new GetRecordRequest(created.Id), ct);
            if (!current.IsSuccess) return current;
            var row = new DetailRowInput(null, ctx.Values("wo-material", ("item", MasterScenario.ItemByNo(plan, MasterScenario.ShortageItemNo).Id), ("qty", 6m)), null);
            return await ctx.Sender.Send(new UpdateRecordRequest(created.Id, new(), ((DynamicRecordResponse)current.Data!).RowVersion,
                new() { [ctx.Ids.ModuleKeys["wo-material"]] = [row] }), ct);
        });
        wo.Facts["materialDemo"] = true;
        plan.Update(wo, At(0, 10), planner, $"{MaterialWorkorderRemark} 發放", (ctx, r) => new UpdateRecordRequest(r.Id,
            ctx.Values("workorder", ("status", ctx.Opt("workorder", "released")), ("receiptWarehouse", finished.Id)), r.RowVersion));

        DemoRecord Convert(int minute, string remark, params (int Row, decimal Qty)[] lines) =>
            plan.Convert("inv-issue", At(1, minute), Keeper, $"{remark} 轉出", ctx => new ConvertRecordRequest(wo.Id, "inv-wo-to-issue", null,
                ctx.Inventory!.Values("issue", ("warehouse", main.Id), ("issueDate", Iso(day.AddDays(1))), ("remark", remark)),
                [.. lines.Select(l => new ConvertLineInput(wo.DetailRows[ctx.Ids.ModuleKeys["wo-material"]][l.Row].Id, l.Qty))]));
        var issue = Convert(0, MaterialIssueRemark, (1, 24m), (2, 24m));
        plan.Update(issue, At(1, 5), Keeper, $"{MaterialIssueRemark} 過帳", (ctx, r) => new UpdateRecordRequest(r.Id,
            ctx.Inventory!.Values("issue", ("status", ctx.Inventory.Opt("issue", "posted"))), r.RowVersion));
        Convert(10, MaterialDraftRemark, (0, 6m));

        plan.Create("inv-issue", At(1, 20), Keeper, $"{MaterialOverReturnRemark} 建立", ctx =>
        {
            var inv = ctx.Inventory!;
            var values = inv.Values("issue", ("type", inv.Opt("issue", "issue-return")), ("warehouse", main.Id), ("issueDate", Iso(day.AddDays(1))),
                ("status", inv.Opt("issue", "draft")), ("remark", MaterialOverReturnRemark));
            values[inv.Key("issue.workOrder")] = System.Text.Json.JsonSerializer.SerializeToElement(wo.Id);
            var line = inv.Values("issue-line", ("item", strongLeg.Id), ("qty", 30m));
            line[inv.Key("issue-line.returnMaterial")] = System.Text.Json.JsonSerializer.SerializeToElement(wo.DetailRows[ctx.Ids.ModuleKeys["wo-material"]][1].Id);
            return new CreateRecordRequest(inv.Ids.ModuleKeys["issue"], values, Details: new() { [inv.Ids.ModuleKeys["issue-line"]] = [new DetailRowInput(null, line, null)] });
        });
    }
}
