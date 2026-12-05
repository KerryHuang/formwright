using System.Globalization;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;

namespace DynamicModules.Application.Dynamic.DemoService.Scenarios;

/// <summary>
/// 調撥、雜項出入庫、領退料的虛構資料（s2g3）：倉管建單。已過帳的成功路徑是調撥一張、雜項出（樣品）與報廢各一張、
/// 工令領料 10 與退料 4；被擋的分支留草稿給走查按過帳：調出倉庫存不足、退料超過已領（再退 7）。
/// 調出調入同倉存不了，不落資料，走查時手動建。沒開庫存時整段不做；沒開生產時領退料不填工令。
/// </summary>
public sealed class StockDocScenario : IDemoScenario
{
    public string Key => "stock-doc";
    public int Seed => 20261204;

    private const string Keeper = "keeper01";

    public const string TransferRemark = "調撥示範：主倉到成品倉 20", TransferShortRemark = "調撥示範：庫存不足，過帳會被擋";
    public const string SampleRemark = "雜項示範：樣品 3", ScrapRemark = "雜項示範：損壞報廢 2";
    public const string IssueRemark = "領料示範：工令領 10", ReturnRemark = "退料示範：退 4", OverReturnRemark = "退料示範：再退 7，過帳會被擋";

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
    }

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
