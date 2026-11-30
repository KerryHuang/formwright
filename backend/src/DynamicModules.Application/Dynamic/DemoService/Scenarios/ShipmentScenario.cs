using System.Globalization;
using DynamicModules.Application.Dynamic.ConversionService.Commands.ConvertRecord;
using DynamicModules.Application.Dynamic.ConversionService.Data;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;

namespace DynamicModules.Application.Dynamic.DemoService.Scenarios;

/// <summary>
/// 訂單到出貨的虛構資料（pb3 設計 D-15），排在採購、庫存、生產之後：業務建立並確認銷售訂單，倉管以庫存對銷售的整合轉換轉出貨單（出庫倉選主倉）並過帳。
/// 先做 6 張出貨示範：兩張分兩批出完後業務改「已出貨」、一張只出一部分、一張出貨後被主管取消（沖回庫存）再重轉、一張含服務列只轉實物列、一張送晨曦機械台中廠；
/// 出完之後才建走查用的單據（草稿訂單、未轉出貨的訂單、只出一部分的訂單、庫存不足的草稿出貨單、已確認與草稿採購單各一張），走查看到的庫存只受走查自己影響。
/// 庫存由 <see cref="InventoryScenario"/> 的期初盤點先備好。訂單的備註各不相同，用來辨認每一張示範什麼。公司、地址全是虛構。
/// </summary>
public sealed class ShipmentScenario : IDemoScenario
{
    public string Key => "shipment";
    public int Seed => 20261130;

    private const string Sales = "sales01";
    private const string Keeper = "keeper01";
    private const string Manager = "ops01";
    private const string Buyer = "buyer01";

    public void Plan(DemoPlan plan)
    {
        var today = plan.Today;
        var warehouses = plan.Records.GetValueOrDefault("inv-warehouse", []);
        if (warehouses.Count == 0) return;
        var main = warehouses[0];
        var customers = MasterScenario.ForApp(plan, DemoCatalog.SalesAppId).ToDictionary(c => (string)c.Facts["name"]!);
        var taichung = plan.Records[MasterScenario.AddressModule].Single(a => (string?)a.Facts["name"] == "台中廠");
        DateTime After(DateTime t, int days = 1) => plan.At(DateOnly.FromDateTime(t).AddDays(days), t);

        // 業務建立訂單；confirm 為 true 時隔天確認。At 是最後一步的時間，後續步驟從這之後排
        (DemoRecord Order, DateTime At) Order(int daysAgo, string customer, string remark, (string Item, int Qty)[] lines,
            bool confirm = true, DemoRecord? address = null)
        {
            var date = today.AddDays(-daysAgo);
            var at = plan.At(date);
            var order = plan.Create("shipment-order", at, Sales, $"出貨示範訂單「{remark}」建立", ctx =>
            {
                var values = ctx.Sales!.Values("order", ("customer", customers[customer].Id), ("orderDate", Iso(date)),
                    ("dueDate", Iso(date.AddDays(14))), ("status", ctx.Sales.Opt("order", "draft")), ("owner", Sales), ("remark", remark));
                if (address is not null) values[ctx.Sales.Key("order.shipAddress")] = System.Text.Json.JsonSerializer.SerializeToElement(address.Id);
                return new CreateRecordRequest(ctx.Sales.Ids.ModuleKeys["order"], values, Details: new()
                {
                    [ctx.Sales.Ids.ModuleKeys["order-line"]] = lines.Select(l => new DetailRowInput(null,
                        ctx.Sales.Values("order-line", ("item", MasterScenario.ItemByNo(plan, l.Item).Id), ("qty", (decimal)l.Qty)), null)).ToList()
                });
            });
            if (!confirm) return (order, at);
            at = After(at);
            plan.Update(order, at, Sales, $"出貨示範訂單「{remark}」確認", OrderStatus("confirmed"));
            return (order, at);
        }

        // 倉管由訂單轉出貨單（草稿）；qtys 依訂單明細順序，0 的列（含服務列）不轉
        (DemoRecord Shipment, DateTime At) Convert(DemoRecord order, DateTime after, string label, int[] qtys)
        {
            var at = After(after);
            var date = DateOnly.FromDateTime(at);
            var shipment = plan.Convert("inv-shipment", at, Keeper, $"{label} 轉出貨單", ctx =>
            {
                var rows = order.DetailRows[ctx.Sales!.Ids.ModuleKeys["order-line"]];
                var take = qtys.Select((q, k) => (q, k)).Where(x => x.q > 0).Select(x => new ConvertLineInput(rows[x.k].Id, x.q)).ToList();
                return new ConvertRecordRequest(order.Id, "inv-order-to-shipment", null,
                    ctx.Inventory!.Values("shipment", ("warehouse", main.Id), ("shipDate", Iso(date))), take);
            });
            return (shipment, at);
        }

        // 轉出貨單並過帳
        (DemoRecord Shipment, DateTime At) Ship(DemoRecord order, DateTime after, string label, params int[] qtys)
        {
            var (shipment, at) = Convert(order, after, label, qtys);
            at = After(at, 0);
            plan.Update(shipment, at, Keeper, $"{label} 出貨過帳", ShipmentStatus("shipped"));
            return (shipment, at);
        }

        // 全部出完後業務把訂單改成已出貨（轉出貨與取消都會動到訂單的版本，先重讀）
        void MarkShipped(DemoRecord order, DateTime after, string label)
        {
            var at = After(after);
            plan.Refresh(order, at, Sales, $"{label} 改已出貨前重讀");
            at = After(at, 0);
            plan.Update(order, at, Sales, $"{label} 改已出貨", OrderStatus("shipped"));
        }

        // ---- 出貨示範 ----
        foreach (var (daysAgo, customer, remark, lines, first, second) in new (int, string, string, (string, int)[], int[], int[])[]
        {
            (34, "遠見電子", "分兩批出貨（第一單）", [("FG-001", 4), ("P-2001", 10)], [2, 5], [2, 5]),
            (30, "新航物流", "分兩批出貨（第二單）", [("FG-101", 20), ("FG-102", 20)], [12, 12], [8, 8])
        })
        {
            var (order, at) = Order(daysAgo, customer, remark, lines);
            (_, at) = Ship(order, at, $"{remark} 第一批", first);
            (_, at) = Ship(order, After(at), $"{remark} 第二批", second);
            MarkShipped(order, at, remark);
        }

        var (partial, partialAt) = Order(26, "綠野食品", "部分出貨，餘量待出", [("P-2004", 30)]);
        Ship(partial, partialAt, "部分出貨", 10);

        var (redo, redoAt) = Order(23, "遠見電子", "出貨後取消、重新出貨", [("P-2003", 6)]);
        var (voided, voidedAt) = Ship(redo, redoAt, "出貨後取消", 6);
        var cancelAt = After(voidedAt);
        plan.Refresh(voided, cancelAt, Manager, "出貨取消前重讀");
        cancelAt = After(cancelAt, 0);
        plan.Update(voided, cancelAt, Manager, "出貨取消（沖回庫存）", ShipmentStatus("cancelled"));
        Ship(redo, cancelAt, "重新出貨", 6);

        var (service, serviceAt) = Order(19, "新航物流", "含安裝服務，只出實物", [("P-2002", 2), ("SV-001", 1)]);
        Ship(service, serviceAt, "只出實物", 2);

        var (toTaichung, taichungAt) = Order(16, MasterScenario.ShowcaseCompany, "指定送台中廠", [(MasterScenario.ShowcaseItemNo, 20)], address: taichung);
        Ship(toTaichung, taichungAt, "送台中廠", 20);

        // ---- 走查用單據：上面的出貨都做完之後才建 ----
        var (partly, partlyAt) = Order(6, "綠野食品", "A-100 先出 3 個", [(MasterScenario.ShowcaseItemNo, 5)]);
        Ship(partly, partlyAt, "A-100 先出 3 個", 3);

        var (shortage, shortageAt) = Order(5, "遠見電子", "法蘭墊片庫存不足", [(MasterScenario.ShortageItemNo, 3)]);
        Convert(shortage, shortageAt, "法蘭墊片庫存不足", [3]);

        Order(4, MasterScenario.ShowcaseCompany, "含安裝服務，尚未轉出貨", [(MasterScenario.ShowcaseItemNo, 5), ("SV-001", 1)]);
        Order(4, MasterScenario.ShowcaseCompany, "指定送台中廠，尚未轉出貨", [(MasterScenario.ShowcaseItemNo, 2)], address: taichung);
        Order(3, "綠野食品", "尚未確認，不能轉出貨", [(MasterScenario.ShowcaseItemNo, 2)], confirm: false);

        // 採購單轉進貨用：一張已確認（小額，送出即確認）、一張草稿
        var supplier = MasterScenario.ForApp(plan, DemoCatalog.PurchaseAppId).First(p => (string?)p.Facts["role"] == "supplier");
        (DemoRecord Po, DateTime At) PurchaseOrder(int daysAgo, string label, (string Item, int Qty)[] lines)
        {
            var date = today.AddDays(-daysAgo);
            var at = plan.At(date);
            var po = plan.Create("shipment-po", at, Buyer, $"{label} 建立", ctx => new CreateRecordRequest(
                ctx.Purchase!.Ids.ModuleKeys["po"],
                ctx.Purchase.Values("po", ("supplier", supplier.Id), ("orderDate", Iso(date)),
                    ("expectedDate", Iso(date.AddDays(14))), ("status", ctx.Purchase.Opt("po", "draft"))),
                Details: new()
                {
                    [ctx.Purchase.Ids.ModuleKeys["po-line"]] = lines.Select(l => new DetailRowInput(null,
                        ctx.Purchase.Values("po-line", ("item", MasterScenario.ItemByNo(plan, l.Item).Id), ("qty", (decimal)l.Qty)), null)).ToList()
                }));
            return (po, at);
        }

        var (toReceive, toReceiveAt) = PurchaseOrder(3, "待進貨採購單", [(MasterScenario.ShowcaseItemNo, 10), ("SV-001", 1)]);
        plan.Run(After(toReceiveAt, 0), Buyer, "待進貨採購單 送出", (ctx, ct) =>
            DemoApprovalSteps.Submit(ctx, toReceive, ctx.Purchase!.Ids.OptionIds["po.confirmed"], null, ct));
        PurchaseOrder(2, "草稿採購單", [(MasterScenario.ShowcaseItemNo, 8)]);
    }

    private static Func<DemoContext, DemoRecord, UpdateRecordRequest> OrderStatus(string code) =>
        (ctx, r) => new UpdateRecordRequest(r.Id, ctx.Sales!.Values("order", ("status", ctx.Sales.Opt("order", code))), r.RowVersion);

    private static Func<DemoContext, DemoRecord, UpdateRecordRequest> ShipmentStatus(string code) =>
        (ctx, r) => new UpdateRecordRequest(r.Id, ctx.Inventory!.Values("shipment", ("status", ctx.Inventory.Opt("shipment", code))), r.RowVersion);

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
