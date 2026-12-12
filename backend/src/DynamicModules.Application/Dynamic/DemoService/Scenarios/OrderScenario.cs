using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using static DynamicModules.Application.Dynamic.DemoService.DemoText;

namespace DynamicModules.Application.Dynamic.DemoService.Scenarios;

/// <summary>
/// 銷售訂單 40 張（今天前 1–79 天，每兩天一張）：由客戶的負責人（sales01 或 sales02）建立，manager01 確認、取消與完成；
/// 已出貨、已完成的訂單每一列都有實際的已出貨量（s2e-b1），「已出貨」由系統依出貨量自動切換。客戶沿用生產的八家客戶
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
        var orders = new DemoRecord[Count];
        for (var i = 0; i < Count; i++)
        {
            var date = dates[i];
            var status = statuses[i];
            var customer = customers[rnd.Next(1, 9) - 1];
            if (i == ShowcaseDraft) customer = customers.Single(c => (string)c.Facts["name"]! == MasterScenario.ShowcaseCompany);
            // 業務的訂單範圍是「本人」、依客戶負責人（hr1b，HRM 設計 §8.5）：由客戶的負責人建立
            var creator = MasterScenario.OwnerOf(customer);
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
                        ("price", (decimal)l.Price));
                    if (InMaster.Contains(l.ItemNo))
                        values[ctx.Sales.Key("order-line.item")] = System.Text.Json.JsonSerializer.SerializeToElement(MasterScenario.ItemByNo(plan, l.ItemNo).Id);
                    else   // 手打品名的列沒有品項可帶單位，明確選單位
                        values[ctx.Sales.Key("order-line.unit")] = System.Text.Json.JsonSerializer.SerializeToElement(MasterScenario.UnitOf(plan, l.Unit).Id);
                    return new DetailRowInput(null, values, null);
                }).ToList() }));
            orders[i] = order;
            order.Facts["creator"] = creator;
            order.Facts["status"] = status;
            order.Facts["dueDate"] = due;
            order.Facts["customer"] = customer;
            var finalQty = lines.Select(l => l.Qty).ToArray();
            order.Facts["finalQty"] = finalQty;
            var editedAt = createdAt;

            // 每第 5 張在 +1 天由建立者改一列明細的數量（留下明細歷程）
            if (i % 5 == 4)
            {
                var row = rnd.Next(lines.Count);
                var qty = lines[row].Qty % 50 + 1;
                finalQty[row] = qty;
                editedAt = plan.At(date.AddDays(1), createdAt);
                plan.Update(order, editedAt, creator, $"{label} 改明細數量", (ctx, r) =>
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
            // 確認排在改數量之後：生產開著時確認會建工令、訂單跟著鎖住（s2e-b2），之後不能再改數量
            var confirmedAt = plan.At(date.AddDays(1), editedAt);
            plan.Update(order, confirmedAt, Manager, $"{label} 確認", SetStatus("confirmed"));
            order.Facts["confirmedAt"] = confirmedAt;
            if (status == "confirmed") continue;

            if (status == "cancelled")
            {
                var reason = CancelReasons[Array.IndexOf(Cancelled, i)];
                var cancelAt = plan.At(date.AddDays(2), confirmedAt);
                // 生產開著時確認會自動建工令（s2e-b2）：生管先取消它們；排在訂單取消前一刻，不多取亂數
                plan.Run(cancelAt.AddSeconds(-30), MesProductionScenario.Planner, $"{label} 取消前先取消自動建出的工令",
                    (ctx, ct) => MesProductionScenario.CancelAutoWorkordersAsync(ctx, order, ct));
                plan.Refresh(order, cancelAt.AddSeconds(-20), Manager, $"{label} 取消前重讀");
                plan.Update(order, cancelAt, Manager, $"{label} 取消", (ctx, r) =>
                    new UpdateRecordRequest(r.Id, ctx.Sales!.Values("order", ("status", ctx.Sales.Opt("order", "cancelled")), ("cancelReason", reason)), r.RowVersion));
                continue;
            }

            // 履約（s2e-b1）：不再手動改「已出貨」，每一列都補實際的已出貨量，全部足量時系統自動轉「已出貨」。
            // 手打品名的列由建立者手記；連到共用主檔實物品項的列記在 Facts，由出貨劇本轉出貨單過帳（庫存沒開時改手記）
            var shippedAt = plan.At(date.AddDays(3), confirmedAt);
            var rows = lines.Select((l, k) => (Row: k, Qty: finalQty[k], l.ItemNo)).ToList();
            order.Facts["shipRows"] = rows.Where(x => InMaster.Contains(x.ItemNo)).Select(x => (x.Row, x.Qty)).ToList();
            order.Facts["owner"] = creator;
            order.Facts["shippedAt"] = shippedAt;
            order.Facts["shipAfter"] = plan.At(date.AddDays(2), confirmedAt);
            var manual = rows.Where(x => !InMaster.Contains(x.ItemNo)).Select(x => (x.Row, x.Qty)).ToList();
            if (manual.Count > 0) RecordDelivered(plan, order, shippedAt, creator, $"{label} 手記已出貨量", manual);
            if (status != "completed") continue;
            var completedAt = plan.At(due, shippedAt);
            plan.Refresh(order, completedAt, Manager, $"{label} 完成前重讀");   // 出貨、手記與自動轉移都換過訂單的版本
            plan.Update(order, completedAt, Manager, $"{label} 完成", SetStatus("completed"));
        }
        PlanAmendments(plan, orders, statuses);
        PlanUnitOrder(plan, customers[1]);
    }

    /// <summary>刻意不混進 order：生產等劇本只讀那 40 張。</summary>
    public const string UnitOrderModule = "sales-unit-order";
    public const string UnitOrderRemark = "以箱、打下單（單位換算示範）";

    /// <summary>
    /// 單位換算走查用的草稿訂單（s2g1）：氣泡水一列用預設銷售單位「箱」、一列改「打」，單價都由品項依比例帶出。
    /// 時間固定、不抽亂數；有備註，不算在上面那批訂單裡。
    /// </summary>
    private static void PlanUnitOrder(DemoPlan plan, DemoRecord customer)
    {
        var date = plan.Today.AddDays(-2);
        var owner = MasterScenario.OwnerOf(customer);
        plan.Create(UnitOrderModule, date.ToDateTime(new TimeOnly(14, 0)), owner, "單位換算示範訂單 建立", ctx =>
        {
            var water = MasterScenario.ItemByNo(plan, MasterScenario.WaterItemNo);
            RecordService.Commands.UpdateRecord.DetailRowInput Line(string? unit, int qty)
            {
                var values = ctx.Sales!.Values("order-line", ("item", water.Id), ("qty", (decimal)qty));
                if (unit is not null)
                    values[ctx.Sales.Key("order-line.unit")] = System.Text.Json.JsonSerializer.SerializeToElement(MasterScenario.UnitOf(plan, unit).Id);
                return new(null, values, null);
            }
            return new CreateRecordRequest(ctx.Sales!.Ids.ModuleKeys["order"],
                ctx.Sales.Values("order", ("customer", customer.Id), ("orderDate", Iso(date)), ("dueDate", Iso(date.AddDays(14))),
                    ("status", ctx.Sales.Opt("order", "draft")), ("owner", owner), ("remark", UnitOrderRemark)),
                Details: new() { [ctx.Sales.Ids.ModuleKeys["order-line"]] = [Line(null, 5), Line("打", 3)] });
        });
    }

    /// <summary>
    /// 訂單變更（s2f）：最後一張已確認的訂單停在變更中、原因「客戶追加一項」、多一列自製品（未再確認）；在它之前最後一張有自製成品列（pickRows）的已確認訂單變更兩次
    /// （第 1 次延交期、第 2 次自製品列加 2，那列的工令已由 MES 劇本發放 → 通知生管；沒有這樣的單時取倒數第二張），
    /// 時間固定在今天前 2、1 天，不多抽亂數（其他劇本的亂數序列不變）。
    /// </summary>
    private static void PlanAmendments(DemoPlan plan, DemoRecord[] orders, string[] statuses)
    {
        var confirmed = Enumerable.Range(0, Count).Where(i => statuses[i] == "confirmed").ToList();
        if (confirmed.Count < 2) return;
        // 變更兩次的單要有自製成品列：生產開著時那列確認時建了工令，MES 劇本才能發放它、示範再確認時通知生管
        var twiceAt = confirmed.SkipLast(1).LastOrDefault(i => orders[i].Facts.GetValueOrDefault("pickRows") is List<(int Row, string ItemNo, int Qty)> { Count: > 0 },
            confirmed[^2]);
        var (twice, open) = (orders[twiceAt], orders[confirmed[^1]]);
        // 業務的訂單範圍是「本人」（依客戶負責人，hr1b）：由建立者（客戶負責人）自己變更
        string CreatorOf(int i) => (string)orders[i].Facts["creator"]!;
        var (twiceBy, openBy) = (CreatorOf(twiceAt), CreatorOf(confirmed[^1]));
        twice.Facts["amendments"] = 2;
        // 第 2 次加量的列：生產開著時，MES 劇本在兩次變更之間發放這張單第一個有自動工令的列，執行時把列位置記在 releaseRow；
        // 再確認時工令已發放、不自動改，通知生管。生產沒開時沒有這個事實，加在第一列
        twice.Facts["amendRelease"] = true;
        int Row(DemoRecord r) => r.Facts.GetValueOrDefault("releaseRow") as int? ?? 0;
        open.Facts["amending"] = AmendOpenReason;
        var day = plan.Today.AddDays(-2).ToDateTime(new TimeOnly(10, 0));
        var label = $"訂單第 {twiceAt + 1} 張";
        plan.Refresh(twice, day, Manager, $"{label} 變更前重讀");
        plan.Update(twice, day.AddMinutes(1), twiceBy, $"{label} 第 1 次變更", Enter("客戶要求延後交期"));
        plan.Update(twice, day.AddMinutes(2), twiceBy, $"{label} 延交期", (ctx, r) =>
            new UpdateRecordRequest(r.Id, ctx.Sales!.Values("order", ("dueDate", Iso(((DateOnly)r.Facts["dueDate"]!).AddDays(7)))), r.RowVersion));
        plan.Update(twice, day.AddMinutes(3), Manager, $"{label} 第 1 次再確認", SetStatus("confirmed"));
        var next = day.AddDays(1);
        plan.Refresh(twice, next, Manager, $"{label} 第 2 次變更前重讀");
        plan.Update(twice, next.AddMinutes(1), twiceBy, $"{label} 第 2 次變更", Enter("客戶追加數量"));
        plan.Update(twice, next.AddMinutes(2), twiceBy, $"{label} 自製品列加 2", (ctx, r) =>
        {
            var lineKey = ctx.Sales!.Ids.ModuleKeys["order-line"];
            var row = Row(r);
            var (id, rowVersion) = r.DetailRows[lineKey][row];
            return new UpdateRecordRequest(r.Id, [], r.RowVersion, new()
            {
                [lineKey] = [new DetailRowInput(id, ctx.Sales.Values("order-line", ("qty", (decimal)((int[])r.Facts["finalQty"]!)[row] + 2)), rowVersion)]
            });
        });
        plan.Update(twice, next.AddMinutes(3), Manager, $"{label} 第 2 次再確認", SetStatus("confirmed"));

        var openLabel = $"訂單第 {confirmed[^1] + 1} 張";
        plan.Refresh(open, next.AddMinutes(10), Manager, $"{openLabel} 變更前重讀");
        plan.Update(open, next.AddMinutes(11), openBy, $"{openLabel} 進入變更", Enter(AmendOpenReason));
        plan.Update(open, next.AddMinutes(12), openBy, $"{openLabel} 追加一列自製品", (ctx, r) =>
        {
            var lineKey = ctx.Sales!.Ids.ModuleKeys["order-line"];
            var values = ctx.Sales.Values("order-line", ("itemNo", "BS-02"), ("itemName", "軸承座"), ("qty", 5m), ("price", 150m));
            values[ctx.Sales.Key("order-line.item")] = System.Text.Json.JsonSerializer.SerializeToElement(MasterScenario.ItemByNo(plan, "BS-02").Id);
            return new UpdateRecordRequest(r.Id, [], r.RowVersion, new() { [lineKey] = [new DetailRowInput(null, values, null)] });
        });
    }

    public const string AmendOpenReason = "客戶追加一項";

    private static Func<DemoContext, DemoRecord, UpdateRecordRequest> Enter(string reason) => (ctx, r) =>
        new UpdateRecordRequest(r.Id, ctx.Sales!.Values("order", ("status", ctx.Sales.Opt("order", "changing"))), r.RowVersion) { AmendReason = reason };

    /// <summary>
    /// 業務在訂單明細手記已出貨量（s2e §4.12：沒有適用的出貨來源的列，例如手打品名、服務品項、或庫存沒開）。
    /// 先重讀訂單再寫（前面的轉換、改數量都會換掉明細列的版本）。
    /// </summary>
    internal static void RecordDelivered(DemoPlan plan, DemoRecord order, DateTime at, string userId, string label, IReadOnlyList<(int Row, int Qty)> rows)
    {
        plan.Refresh(order, at, userId, $"{label}前重讀");
        plan.Update(order, at, userId, label, (ctx, r) =>
        {
            var lineKey = ctx.Sales!.Ids.ModuleKeys["order-line"];
            return new UpdateRecordRequest(r.Id, [], r.RowVersion, new()
            {
                [lineKey] = rows.Select(x => new DetailRowInput(r.DetailRows[lineKey][x.Row].Id,
                    ctx.Sales.Values("order-line", ("deliveredQty", (decimal)x.Qty)), r.DetailRows[lineKey][x.Row].RowVersion)).ToList()
            });
        });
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
}
