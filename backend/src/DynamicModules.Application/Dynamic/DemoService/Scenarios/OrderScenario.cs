using System.Globalization;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;

namespace DynamicModules.Application.Dynamic.DemoService.Scenarios;

/// <summary>
/// 銷售訂單 40 張（今天前 1–79 天，每兩天一張）：sales01、sales02 交替建立，manager01 推進狀態。客戶沿用生產的八家客戶
/// （工令與品質異常會引用這些訂單）。文中「第 n 張」從 1 起算，對應 i = n − 1。
/// </summary>
public sealed class OrderScenario : IDemoScenario
{
    public const int Count = 40;

    public string Key => "order";
    public int Seed => 20261101;

    private const string Manager = "manager01";

    private static readonly (string No, string Name, string Unit)[] Items =
    [
        ("P-1001", "驅動軸", "pcs"), ("BS-02", "軸承座", "pcs"), ("P-1003", "齒輪組", "set"),
        ("P-1004", "馬達端蓋", "pcs"), ("BR-09", "固定支架", "pcs"), ("P-1006", "聯軸器", "pcs"),
        ("P-1007", "控制面板", "pcs"), ("P-1008", "機座底板", "pcs"), ("P-1009", "電路板", "pcs"),
        ("RM-003", "鋁錠", "kg")
    ];

    /// <summary>上面的品號裡，共用主檔有建的那幾項：訂單明細連到品項；其餘維持手打品號（品項選填）。</summary>
    private static readonly string[] InMaster = ["BS-02", "BR-09", "RM-003"];

    private static readonly string[] CancelReasons = ["客戶調整產品規格，整單重下", "客戶預算凍結，暫停採購"];

    /// <summary>第 3、17 張改成取消。</summary>
    private static readonly int[] Cancelled = [2, 16];

    /// <summary>
    /// 走查用的晨曦機械草稿訂單（pb2 設計 D-19）：第 39 張，sales01 建立、距今 3 天。只換客戶，不多抽亂數。
    /// </summary>
    private const int ShowcaseDraft = Count - 2;

    private sealed record Line(string ItemNo, string ItemName, string Unit, int Qty, int Price);

    public void Plan(DemoPlan plan)
    {
        var today = plan.Today;
        var rnd = plan.Random;
        var dates = Enumerable.Range(0, Count).Select(i => today.AddDays(-1 - (Count - 1 - i) * 2)).ToArray();
        var statuses = dates.Select((d, i) => StatusOf(today.DayNumber - d.DayNumber, i)).ToArray();
        // 至少 4 張「已出貨或已確認、交期已過」：最早的 2 張已出貨、2 張已確認，交期設成訂單日期 + 7
        var overdue = Enumerable.Range(0, Count).Where(i => statuses[i] == "shipped").Take(2)
            .Concat(Enumerable.Range(0, Count).Where(i => statuses[i] == "confirmed").Take(2)).ToHashSet();

        var customers = MasterScenario.ForApp(plan, DemoCatalog.ProductionAppId);
        for (var i = 0; i < Count; i++)
        {
            var date = dates[i];
            var status = statuses[i];
            var creator = i % 2 == 0 ? "sales01" : "sales02";
            var customer = customers[rnd.Next(1, 9) - 1];
            if (i == ShowcaseDraft) customer = customers.Single(c => (string)c.Facts["name"]! == MasterScenario.ShowcaseCompany);
            var due = overdue.Contains(i) ? date.AddDays(7) : date.AddDays(rnd.Next(7, 46));
            var lines = Enumerable.Range(0, rnd.Next(1, 7)).Select(_ =>
            {
                var item = Items[rnd.Next(Items.Length)];
                return new Line(item.No, item.Name, item.Unit, rnd.Next(1, 51), rnd.Next(50, 3001));
            }).ToList();
            var label = $"訂單第 {i + 1} 張";

            var createdAt = plan.At(date);
            var order = plan.Create("order", createdAt, creator, $"{label} 建立", ctx => new CreateRecordRequest(
                ctx.Sales!.Ids.ModuleKeys["order"],
                ctx.Sales.Values("order",
                    ("customer", customer.Id), ("orderDate", Iso(date)), ("dueDate", Iso(due)),
                    ("status", ctx.Sales.Opt("order", "draft")), ("owner", creator)),
                Details: new() { [ctx.Sales.Ids.ModuleKeys["order-line"]] = lines.Select(l =>
                {
                    var values = ctx.Sales.Values("order-line", ("itemNo", l.ItemNo), ("itemName", l.ItemName), ("qty", (decimal)l.Qty),
                        ("unit", l.Unit), ("price", (decimal)l.Price));
                    if (InMaster.Contains(l.ItemNo))
                        values[ctx.Sales.Key("order-line.item")] = System.Text.Json.JsonSerializer.SerializeToElement(MasterScenario.ItemByNo(plan, l.ItemNo).Id);
                    return new DetailRowInput(null, values, null);
                }).ToList() }));
            order.Facts["status"] = status;
            order.Facts["dueDate"] = due;
            order.Facts["customer"] = customer;
            var finalQty = lines.Select(l => l.Qty).ToArray();

            // 每第 5 張在 +1 天由建立者改一列明細的數量（留下明細歷程）
            if (i % 5 == 4)
            {
                var row = rnd.Next(lines.Count);
                var qty = lines[row].Qty % 50 + 1;
                finalQty[row] = qty;
                plan.Update(order, plan.At(date.AddDays(1), createdAt), creator, $"{label} 改明細數量", (ctx, r) =>
                {
                    var lineKey = ctx.Sales!.Ids.ModuleKeys["order-line"];
                    var (id, rowVersion) = r.DetailRows[lineKey][row];
                    return new UpdateRecordRequest(r.Id, [], r.RowVersion, new()
                    {
                        [lineKey] = [new DetailRowInput(id, ctx.Sales.Values("order-line", ("qty", (decimal)qty)), rowVersion)]
                    });
                });
            }

            // 生產劇本挑來源訂單明細用（s2e-a）：連到共用主檔自製成品的明細列（列位置、品號、改數量前後較小的數量）
            order.Facts["pickRows"] = lines.Select((l, k) => (Row: k, l.ItemNo, Qty: Math.Min(l.Qty, finalQty[k])))
                .Where(x => MesProductionScenario.ItemNos.Contains(x.ItemNo) && InMaster.Contains(x.ItemNo)).ToList();
            if (status == "draft") continue;
            var confirmedAt = plan.At(date.AddDays(1), createdAt);
            plan.Update(order, confirmedAt, Manager, $"{label} 確認", SetStatus("confirmed"));
            order.Facts["confirmedAt"] = confirmedAt;
            if (status == "confirmed") continue;

            if (status == "cancelled")
            {
                var reason = CancelReasons[Array.IndexOf(Cancelled, i)];
                plan.Update(order, plan.At(date.AddDays(2), confirmedAt), Manager, $"{label} 取消", (ctx, r) =>
                    new UpdateRecordRequest(r.Id, ctx.Sales!.Values("order", ("status", ctx.Sales.Opt("order", "cancelled")), ("cancelReason", reason)), r.RowVersion));
                continue;
            }

            var shippedAt = plan.At(date.AddDays(3), confirmedAt);
            plan.Update(order, shippedAt, Manager, $"{label} 出貨", SetStatus("shipped"));
            order.Facts["shippedAt"] = shippedAt;
            if (status == "completed")
                plan.Update(order, plan.At(due, shippedAt), Manager, $"{label} 完成", SetStatus("completed"));
        }
    }

    /// <summary>依訂單日期距今的天數：大於 45 已完成（第 3、17 張取消）、20–45 已出貨、7–20 已確認、小於 7 草稿。</summary>
    private static string StatusOf(int days, int i) => days switch
    {
        > 45 => Cancelled.Contains(i) ? "cancelled" : "completed",
        >= 20 => "shipped",
        >= 7 => "confirmed",
        _ => "draft"
    };

    private static Func<DemoContext, DemoRecord, UpdateRecordRequest> SetStatus(string code) => (ctx, r) =>
        new UpdateRecordRequest(r.Id, ctx.Sales!.Values("order", ("status", ctx.Sales.Opt("order", code))), r.RowVersion);

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
