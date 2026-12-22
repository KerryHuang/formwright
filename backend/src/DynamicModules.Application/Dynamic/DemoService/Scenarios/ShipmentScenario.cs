using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.ConversionService.Commands.ConvertRecord;
using DynamicModules.Application.Dynamic.ConversionService.Commands.SaveConversion;
using DynamicModules.Application.Dynamic.ConversionService.Data;
using DynamicModules.Application.Dynamic.ConversionService.Queries.GetConversions;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord;
using static DynamicModules.Application.Dynamic.DemoService.DemoText;

namespace DynamicModules.Application.Dynamic.DemoService.Scenarios;

/// <summary>
/// 訂單到出貨的虛構資料（pb3 設計 D-15），排在採購、庫存、生產之後：業務建立並確認銷售訂單，倉管以庫存對銷售的整合轉換轉出貨單（出庫倉選主倉）並過帳。
/// 先替訂單劇本的已出貨、已完成訂單補實物列的出貨（s2e-b1：全部足量時訂單自動轉「已出貨」），再做 7 張出貨示範：兩張分兩批出完（自動轉已出貨）、
/// 一張只出一部分、一張出貨後被主管取消（沖回庫存）再重轉、一張含服務列（實物出貨、服務開票）、一張送晨曦機械中部廠、一張短交結案（訂 10、出 6）；
/// 出完之後才建走查用的單據（草稿訂單、未轉出貨的訂單、只出一部分的訂單、庫存不足的草稿出貨單、已確認與草稿採購單各一張），走查看到的庫存只受走查自己影響。
/// 超收示範（超轉容許設計 D-10）：管理者把「採購單轉進貨單」設成允許超轉 5%，另建一張已確認、尚未轉進貨、數量 100 的採購單（備註開頭「超收示範」）。
/// 庫存由 <see cref="InventoryScenario"/> 的期初盤點先備好。訂單的備註各不相同，用來辨認每一張示範什麼。公司、地址全是虛構。
/// </summary>
public sealed class ShipmentScenario : IDemoScenario
{
    public string Key => "shipment";
    public int Seed => 20261130;

    private const string Keeper = "keeper01";
    private const string Manager = "ops01";
    private const string Buyer = "buyer01";
    private const string Admin = "admin";

    public void Plan(DemoPlan plan)
    {
        var today = plan.Today;
        var warehouses = plan.Records.GetValueOrDefault("inv-warehouse", []);
        // 一般訂單（OrderScenario）連到實物品項的列：庫存沒開時沒有出貨來源，由業務手記（s2e-b1）
        // （訂單劇本與客戶開發劇本轉出的訂單；Facts 的 shipRows 是要出的列與數量、shipAfter 之後才出）
        var fulfil = plan.Records.Values.SelectMany(r => r).Distinct()
            .Where(o => o.Facts.GetValueOrDefault("shipRows") is List<(int Row, int Qty)> { Count: > 0 }).ToList();
        if (warehouses.Count == 0)
        {
            foreach (var o in fulfil)
                OrderScenario.RecordDelivered(plan, o, plan.At(DateOnly.FromDateTime((DateTime)o.Facts["shipAfter"]!).AddDays(1), (DateTime)o.Facts["shipAfter"]!),
                    (string)o.Facts["owner"]!, "訂單手記已出貨量（庫存未開）", (List<(int Row, int Qty)>)o.Facts["shipRows"]!);
            return;
        }
        var main = warehouses[0];
        var customers = MasterScenario.ForApp(plan, DemoCatalog.SalesAppId).ToDictionary(c => (string)c.Facts["name"]!);
        var central = plan.Records[MasterScenario.AddressModule].Single(a => (string?)a.Facts["name"] == "中部廠");
        DateTime After(DateTime t, int days = 1) => plan.At(DateOnly.FromDateTime(t).AddDays(days), t);

        // 業務建立訂單；confirm 為 true 時隔天確認。At 是最後一步的時間，後續步驟從這之後排
        (DemoRecord Order, DateTime At) Order(int daysAgo, string customer, string remark, (string Item, int Qty)[] lines,
            bool confirm = true, DemoRecord? address = null, DemoRecord? shipFrom = null)
        {
            var date = today.AddDays(-daysAgo);
            var at = plan.At(date);
            // 業務的訂單範圍是「本人」、依客戶負責人（hr1b，HRM 設計 §8.5）：由客戶的負責人建立與確認
            var rep = MasterScenario.OwnerOf(customers[customer]);
            var order = plan.Create("shipment-order", at, rep, $"出貨示範訂單「{remark}」建立", ctx =>
            {
                var values = ctx.Sales!.Values("order", ("customer", customers[customer].Id), ("orderDate", Iso(date)),
                    ("dueDate", Iso(date.AddDays(14))), ("status", ctx.Sales.Opt("order", "draft")), ("owner", rep), ("remark", remark));
                if (address is not null) values[ctx.Sales.Key("order.shipAddress")] = System.Text.Json.JsonSerializer.SerializeToElement(address.Id);
                if (shipFrom is not null) values[ctx.Sales.Key("order.shipWarehouse")] = System.Text.Json.JsonSerializer.SerializeToElement(shipFrom.Id);
                return new CreateRecordRequest(ctx.Sales.Ids.ModuleKeys["order"], values, Details: new()
                {
                    [ctx.Sales.Ids.ModuleKeys["order-line"]] = lines.Select(l => new DetailRowInput(null,
                        ctx.Sales.Values("order-line", ("item", MasterScenario.ItemByNo(plan, l.Item).Id), ("qty", (decimal)l.Qty)), null)).ToList()
                });
            });
            order.Facts["rep"] = rep;
            if (!confirm) return (order, at);
            at = After(at);
            plan.Update(order, at, rep, $"出貨示範訂單「{remark}」確認", OrderStatus("confirmed"));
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
            shipment.Facts["label"] = label;   // 會計情境以它認出要開發票的出貨單（s3c4）
            at = After(at, 0);
            plan.Update(shipment, at, Keeper, $"{label} 出貨過帳", ShipmentStatus("shipped"));
            return (shipment, at);
        }

        // ---- 一般訂單的實物列：倉管轉出貨單過帳（s2e-b1）；全部足量時訂單自動轉「已出貨」，已完成的由訂單劇本在交期那天結案 ----
        foreach (var o in fulfil)
        {
            var rows = (List<(int Row, int Qty)>)o.Facts["shipRows"]!;
            var qtys = new int[rows.Max(x => x.Row) + 1];
            foreach (var (row, qty) in rows) qtys[row] = qty;
            Ship(o, (DateTime)o.Facts["shipAfter"]!, "訂單實物列", qtys);
        }

        // ---- 出貨示範 ----
        DemoRecord? twoLineShip = null;   // 第一單的第一批（兩列），給下面的多選銷退示範
        DateTime twoLineShipAt = default;
        foreach (var (daysAgo, customer, remark, lines, first, second) in new (int, string, string, (string, int)[], int[], int[])[]
        {
            (34, "遠見電子", "分兩批出貨（第一單）", [("FG-001", 4), ("P-2001", 10)], [2, 5], [2, 5]),
            (30, "新航物流", "分兩批出貨（第二單）", [("FG-101", 20), ("FG-102", 20)], [12, 12], [8, 8])
        })
        {
            var (order, at) = Order(daysAgo, customer, remark, lines);
            (var firstShip, at) = Ship(order, at, $"{remark} 第一批", first);
            if (twoLineShip is null) (twoLineShip, twoLineShipAt) = (firstShip, at);
            Ship(order, After(at), $"{remark} 第二批", second);   // 全數出完 → 訂單自動轉「已出貨」
        }

        var (partial, partialAt) = Order(26, "綠野食品", "部分出貨，餘量待出", [("P-2004", 30)]);
        var (partialShip, partialShipAt) = Ship(partial, partialAt, "部分出貨", 10);
        // 簽收單回收（fl1 T-AN19）：已出貨後隔兩天，倉管補勾「簽收單已回收」並填簽收日期（入帳後仍可補）；其他出貨單留著未回，
        // 出廠檢視「簽收單未回收」列得出來。失敗分支（改出貨數量被擋、已取消的出貨單不能補）在走查時操作
        var signAt = After(partialShipAt, 2);
        plan.Refresh(partialShip, signAt, Keeper, "簽收單回收前重讀");
        plan.Update(partialShip, After(signAt, 0), Keeper, "部分出貨 簽收單回收", (ctx, r) => new UpdateRecordRequest(r.Id,
            ctx.Inventory!.Values("shipment", ("signReturned", true), ("signDate", Iso(DateOnly.FromDateTime(signAt)))), r.RowVersion));

        var (redo, redoAt) = Order(23, "遠見電子", "出貨後取消、重新出貨", [("P-2003", 6)]);
        var (voided, voidedAt) = Ship(redo, redoAt, "出貨後取消", 6);
        var cancelAt = After(voidedAt);
        plan.Refresh(voided, cancelAt, Manager, "出貨取消前重讀");
        cancelAt = After(cancelAt, 0);
        plan.Update(voided, cancelAt, Manager, "出貨取消（沖回庫存）", ShipmentStatus("cancelled"));
        Ship(redo, cancelAt, "重新出貨", 6);

        var (service, serviceAt) = Order(19, "新航物流", "含安裝服務，實物出貨、服務開票", [("P-2002", 2), ("SV-001", 1)]);
        var (_, serviceShipped) = Ship(service, serviceAt, "只出實物", 2);
        // 服務列的交付由開票計算（s3c4，會計開著時不能手記）：管理者從訂單轉服務發票、會計主管開立 → 全部足量，訂單自動轉「已出貨」
        AccountingScenario.InvoiceServiceLine(plan, service, After(serviceShipped), 1);

        // 短交結案（s2e-b1）：訂 10、出 6，客戶不要了，主管短交結案（已確認 → 已完成）
        var (shortClose, shortCloseAt) = Order(17, "綠野食品", "短交結案：訂 10、出 6", [("P-2004", 10)]);
        var (_, shortShipped) = Ship(shortClose, shortCloseAt, "短交前出貨", 6);
        var closeAt = After(shortShipped);
        plan.Refresh(shortClose, closeAt, "manager01", "短交結案前重讀");
        plan.Update(shortClose, closeAt, "manager01", "短交結案", OrderStatus("completed"));

        var (toCentral, centralAt) = Order(16, MasterScenario.ShowcaseCompany, "指定送中部廠", [(MasterScenario.ShowcaseItemNo, 20)], address: central);
        Ship(toCentral, centralAt, "送中部廠", 20);

        // ---- 銷貨退回（s2g2）----
        // 倉管由出貨單轉銷貨退回單（草稿）：原單第 1 列退 qty，入庫倉沿用原出貨倉
        (DemoRecord Return, DateTime At) Return(DemoRecord shipment, DateTime after, string label, int qty, string reason, string remark)
        {
            var at = After(after);
            var ret = plan.Convert("inv-sreturn", at, Keeper, $"{label} 轉銷貨退回單", ctx => new ConvertRecordRequest(shipment.Id, "inv-shipment-to-sreturn", null,
                ctx.Inventory!.Values("sreturn", ("reason", ctx.Inventory.Opt("sreturn", reason)), ("returnDate", Iso(DateOnly.FromDateTime(at))), ("remark", remark)),
                [new ConvertLineInput(shipment.DetailRows[ctx.Inventory.Ids.ModuleKeys["shipment-line"]][0].Id, qty)]));
            ret.Facts["label"] = label;
            return (ret, at);
        }

        // 成功：出 8、退 3 過帳 → 訂單已出貨量 5、自動退回已確認、可再轉出貨 3；走查同一張出貨單再退 6 會被擋（只剩 5 可退）
        var (returned, returnedAt) = Order(15, "遠見電子", ReturnOrderRemark, [("P-2003", 8)]);
        var (returnedShip, returnedShipAt) = Ship(returned, returnedAt, "銷退示範出貨", 8);
        var (sreturn, sreturnAt) = Return(returnedShip, returnedShipAt, "銷退示範", 3, "quality", "銷退示範：品質不良退 3");
        plan.Update(sreturn, After(sreturnAt, 0), Keeper, "銷退示範 過帳", (ctx, r) => new UpdateRecordRequest(r.Id,
            ctx.Inventory!.Values("sreturn", ("status", ctx.Inventory.Opt("sreturn", "posted"))), r.RowVersion));

        // 多選帶入（s3c3 K-07）：倉管新建銷退單、按「從「原出貨明細」帶入」一次勾兩列，數量預填原出貨量後改成各退 1；留草稿。
        // 只列同客戶、已出貨的出貨明細；選別家客戶的出貨明細會被擋（「不能選為原出貨明細」）。原出貨明細的「已退回量」在過帳後才累計
        var multiAt = After(twoLineShipAt);
        plan.Create("inv-sreturn", multiAt, Keeper, "多選銷退示範 建立", ctx =>
        {
            var inv = ctx.Inventory!;
            var shipped = twoLineShip!.DetailRows[inv.Ids.ModuleKeys["shipment-line"]];
            return new CreateRecordRequest(inv.Ids.ModuleKeys["sreturn"],
                inv.Values("sreturn", ("customer", customers["遠見電子"].Id), ("warehouse", main.Id), ("reason", inv.Opt("sreturn", "quality")),
                    ("returnDate", Iso(DateOnly.FromDateTime(multiAt))), ("status", inv.Opt("sreturn", "draft")), ("remark", MultiReturnRemark)),
                Details: new()
                {
                    [inv.Ids.ModuleKeys["sreturn-line"]] = shipped.Take(2).Select(l => new DetailRowInput(null,
                        inv.Values("sreturn-line", ("sourceLine", l.Id), ("qty", 1m)), null)).ToList()
                });
        });

        // 擋下：訂單已完成（鎖定下游）時銷退留在草稿；走查由倉管過帳會被擋，要先由主管重開訂單
        var (closed, closedAt) = Order(14, "綠野食品", ReturnClosedOrderRemark, [("P-2004", 5)]);
        var (closedShip, closedShipAt) = Ship(closed, closedAt, "已完成訂單出貨", 5);
        var completeAt = After(closedShipAt);
        plan.Refresh(closed, completeAt, (string)closed.Facts["rep"]!, "已完成訂單 結案前重讀");
        plan.Update(closed, completeAt, (string)closed.Facts["rep"]!, "已完成訂單 結案", OrderStatus("completed"));
        Return(closedShip, completeAt, "已完成訂單", 2, "wrong", "銷退示範：訂單已完成，過帳前要先重開訂單");

        // ---- 預留與可用量（s2g4）----
        // 成功：氣泡水訂 10 箱，確認時預留 240 瓶；出貨 8 箱釋放 192 瓶；銷退 1 箱後已出貨 7 箱、已預留 2 箱、缺量 1 箱
        // （銷退不自動補預留；走查由業務在訂單頁按「重新預留」補到 3 箱）
        // 氣泡水的棧板到貨較晚，主倉先由倉管盤點入 20 箱給這段示範用；台中倉只入 2 箱
        var water = MasterScenario.ItemByNo(plan, MasterScenario.WaterItemNo);
        void Stock(DemoRecord warehouse, string name, DateTime at, decimal bottles)
        {
            var adjust = plan.Create("inv-adjust", at, Keeper, $"{name} 氣泡水盤點 建立", ctx => new CreateRecordRequest(
                ctx.Inventory!.Ids.ModuleKeys["adjust"],
                ctx.Inventory.Values("adjust", ("warehouse", warehouse.Id), ("adjustDate", Iso(DateOnly.FromDateTime(at))),
                    ("reason", ctx.Inventory.Opt("adjust", "opening")), ("status", ctx.Inventory.Opt("adjust", "draft"))),
                Details: new()
                {
                    [ctx.Inventory.Ids.ModuleKeys["adjust-line"]] = [new DetailRowInput(null, ctx.Inventory.Values("adjust-line", ("item", water.Id), ("qty", bottles)), null)]
                }));
            plan.Update(adjust, at, Keeper, $"{name} 氣泡水盤點 過帳", (ctx, r) => new UpdateRecordRequest(r.Id,
                ctx.Inventory!.Values("adjust", ("status", ctx.Inventory.Opt("adjust", "posted"))), r.RowVersion));
        }
        // 期初未分批（s2g5）：這兩筆盤點入庫早於氣泡水開批號控管（InventoryScenario 在 22 天前開），沒有批號
        Stock(main, "主倉", plan.At(today.AddDays(-24)), 480m);
        var (reserved, reservedAt) = Order(12, "遠見電子", ReserveOrderRemark, [(MasterScenario.WaterItemNo, 10)]);
        var (reservedShip, reservedShipAt) = Ship(reserved, reservedAt, "預留示範出貨", 8);
        var (reserveReturn, reserveReturnAt) = Return(reservedShip, reservedShipAt, "預留示範", 1, "quality", "預留示範：銷退 1 箱");
        // 氣泡水是批號控管品項：轉換預填的是整張出貨的批號分配（192 瓶），只退 1 箱（24 瓶）時留第一批 24 瓶、其餘列刪掉（s2g5）
        plan.Run(reserveReturnAt.AddSeconds(10), Keeper, "預留示範銷退 批號分配改成 24 瓶", async (ctx, ct) =>
        {
            var inv = ctx.Inventory!;
            var got = await ctx.Sender.Send(new GetRecordRequest(reserveReturn.Id), ct);
            if (!got.IsSuccess) return got;
            var record = (DynamicRecordResponse)got.Data!;
            var (lineKey, lotKey) = (inv.Ids.ModuleKeys["sreturn-line"], inv.Ids.ModuleKeys["sreturn-lot"]);
            var line = record.Details![lineKey][0];
            var rows = line.Details![lotKey];
            var lots = rows.Select((r, i) => i == 0
                ? new DetailRowInput(r.Id, inv.Values("sreturn-lot", ("qty", 24m)), r.RowVersion)
                : new DetailRowInput(r.Id, null, r.RowVersion, Delete: true)).ToList();
            return await ctx.Sender.Send(new UpdateRecordRequest(record.Id, [], record.RowVersion, Details: new()
            {
                [lineKey] = [new DetailRowInput(line.Id, [], line.RowVersion, Details: new() { [lotKey] = lots })]
            }), ct);
        });
        plan.Refresh(reserveReturn, reserveReturnAt.AddSeconds(20), Keeper, "預留示範銷退 改批號後重讀");
        plan.Update(reserveReturn, After(reserveReturnAt, 0), Keeper, "預留示範銷退 過帳", (ctx, r) => new UpdateRecordRequest(r.Id,
            ctx.Inventory!.Values("sreturn", ("status", ctx.Inventory.Opt("sreturn", "posted"))), r.RowVersion));

        // 失敗分支（可用量不足）：台中倉只有氣泡水 2 箱，指定台中倉出貨的訂單訂 10 箱 → 部分預留 2 箱、缺量 8 箱
        var taichungAt = plan.At(today.AddDays(-24));
        var taichung = plan.Create("inv-warehouse", taichungAt, Manager, $"倉庫 {ShortWarehouse} 建立", ctx => new CreateRecordRequest(
            ctx.Inventory!.Ids.ModuleKeys["warehouse"],
            ctx.Inventory.Values("warehouse", ("code", "WH-TC"), ("name", ShortWarehouse), ("location", "示範市中區倉儲路 8 號"), ("active", true))));
        taichung.Facts["name"] = ShortWarehouse;
        Stock(taichung, ShortWarehouse, After(taichungAt, 0), 48m);
        Order(10, "綠野食品", ShortReserveOrderRemark, [(MasterScenario.WaterItemNo, 10)], shipFrom: taichung);

        // ---- 走查用單據：上面的出貨都做完之後才建 ----
        // 客戶要是 sales01 負責的（走查以 sales01 看這張單；業務的訂單範圍依客戶負責人，hr1b）
        var (partly, partlyAt) = Order(6, "新航物流", "A-100 先出 3 個", [(MasterScenario.ShowcaseItemNo, 5)]);
        Ship(partly, partlyAt, "A-100 先出 3 個", 3);

        var (shortage, shortageAt) = Order(5, "遠見電子", "法蘭墊片庫存不足", [(MasterScenario.ShortageItemNo, 3)]);
        Convert(shortage, shortageAt, "法蘭墊片庫存不足", [3]);

        Order(4, MasterScenario.ShowcaseCompany, "含安裝服務，尚未轉出貨", [(MasterScenario.ShowcaseItemNo, 5), ("SV-001", 1)]);
        Order(4, MasterScenario.ShowcaseCompany, "指定送中部廠，尚未轉出貨", [(MasterScenario.ShowcaseItemNo, 2)], address: central);
        Order(3, "綠野食品", "尚未確認，不能轉出貨", [(MasterScenario.ShowcaseItemNo, 2)], confirm: false);
        // 停用的送貨地址（#178）：訂單確認後管理者才停用東部倉，走查轉出貨單時送貨地址留白並提示
        var east = plan.Records[MasterScenario.AddressModule].Single(a => (string?)a.Facts["name"] == "東部倉");
        var (_, eastAt) = Order(3, MasterScenario.ShowcaseCompany, "指定送東部倉，地址之後停用", [(MasterScenario.ShowcaseItemNo, 2)], address: east);
        plan.Update(east, After(eastAt, 0), Admin, "送貨地址 東部倉 停用", (ctx, r) => new UpdateRecordRequest(r.Id,
            ctx.Masters!.Values(MasterScenario.AddressSymbol, ("status", ctx.Masters.Opt(MasterScenario.AddressSymbol, "inactive"))), r.RowVersion));

        // 採購單轉進貨用：一張已確認（小額，送出即確認）、一張草稿
        var supplier = MasterScenario.ForApp(plan, DemoCatalog.PurchaseAppId).First(p => (string?)p.Facts["role"] == "supplier");
        (DemoRecord Po, DateTime At) PurchaseOrder(int daysAgo, string label, (string Item, int Qty)[] lines, string? remark = null, DemoRecord? from = null)
        {
            var date = today.AddDays(-daysAgo);
            var at = plan.At(date);
            var po = plan.Create("shipment-po", at, Buyer, $"{label} 建立", ctx =>
            {
                var values = ctx.Purchase!.Values("po", ("supplier", (from ?? supplier).Id), ("orderDate", Iso(date)),
                    ("expectedDate", Iso(date.AddDays(14))), ("status", ctx.Purchase.Opt("po", "draft")));
                if (remark is not null) values[ctx.Purchase.Key("po.remark")] = System.Text.Json.JsonSerializer.SerializeToElement(remark);
                return new CreateRecordRequest(ctx.Purchase.Ids.ModuleKeys["po"], values, Details: new()
                {
                    [ctx.Purchase.Ids.ModuleKeys["po-line"]] = lines.Select(l => new DetailRowInput(null,
                        ctx.Purchase.Values("po-line", ("item", MasterScenario.ItemByNo(plan, l.Item).Id), ("qty", (decimal)l.Qty)), null)).ToList()
                });
            });
            return (po, at);
        }

        var (toReceive, toReceiveAt) = PurchaseOrder(3, "待進貨採購單", [(MasterScenario.ShowcaseItemNo, 10), ("SV-001", 1)]);
        plan.Run(After(toReceiveAt, 0), Buyer, "待進貨採購單 送出", (ctx, ct) =>
            DemoApprovalSteps.Submit(ctx, toReceive, ctx.Purchase!.Ids.OptionIds["po.confirmed"], null, ct));
        PurchaseOrder(2, "草稿採購單", [(MasterScenario.ShowcaseItemNo, 8)]);

        // 超收示範：管理者在設計器把採購轉進貨的允許超轉比例設成 5%（積木包出廠是 0%）；數量 100 的小額單，送出即確認，走查轉 105 成功、106 被擋
        plan.Run(plan.At(today.AddDays(-2)), Admin, "採購單轉進貨單 允許超轉 5%",
            (ctx, ct) => SetTolerance(ctx, "inv-po-to-receipt", 5, ct));
        var (over, overAt) = PurchaseOrder(2, "超收示範採購單", [("CS-002", 100)], "超收示範：訂 100，採購單轉進貨單允許超轉 5%，最多可收 105");
        plan.Run(After(overAt, 0), Buyer, "超收示範採購單 送出", (ctx, ct) =>
            DemoApprovalSteps.Submit(ctx, over, ctx.Purchase!.Ids.OptionIds["po.confirmed"], null, ct));

        // 供應商比例優先（s2f §8）：精工材料設了超收容許 3%，明細帶入 3%、優先於轉換設定的 5%，走查轉 103 成功、104 被擋
        if (MasterScenario.ForApp(plan, DemoCatalog.PurchaseAppId).FirstOrDefault(p => (string?)p.Facts["name"] == MasterScenario.ToleranceSupplier) is { } preferred)
        {
            var (byPartner, byPartnerAt) = PurchaseOrder(2, "供應商超收示範採購單", [("CS-002", 100)],
                $"{SupplierToleranceRemark}：訂 100，{MasterScenario.ToleranceSupplier}設超收容許 3%、優先於轉換設定的 5%，最多可收 103", preferred);
            plan.Run(After(byPartnerAt, 0), Buyer, "供應商超收示範採購單 送出", (ctx, ct) =>
                DemoApprovalSteps.Submit(ctx, byPartner, ctx.Purchase!.Ids.OptionIds["po.confirmed"], null, ct));
        }
    }

    public const string SupplierToleranceRemark = "供應商超收示範";

    /// <summary>預留示範訂單的備註、可用量不足示範的倉庫與訂單備註（走查辨認用）。</summary>
    public const string ReserveOrderRemark = "預留示範：訂 10 箱、出 8、退 1", ShortWarehouse = "台中倉",
        ShortReserveOrderRemark = "預留示範：台中倉可用量不足，部分預留";

    /// <summary>銷退示範訂單的備註（走查辨認用）。</summary>
    public const string ReturnOrderRemark = "銷退示範：出 8、退 3", ReturnClosedOrderRemark = "銷退示範：已完成訂單要先重開";

    /// <summary>多選銷退示範的備註（s3c3 K-07，走查辨認用）。</summary>
    public const string MultiReturnRemark = "多選銷退示範：一次帶入兩列出貨明細";

    /// <summary>同設計器：讀出轉換現值、只改允許超轉比例、整份存回。</summary>
    private static async Task<ServiceResult> SetTolerance(DemoContext ctx, string key, decimal percent, CancellationToken ct)
    {
        var read = await ctx.Sender.Send(new GetConversionsRequest(key), ct);
        if (!read.IsSuccess) return read;
        var c = (ConversionResponse)read.Data!;
        return await ctx.Sender.Send(new UpdateConversionRequest(key,
            new ConversionInput(c.Key, c.Name, c.SourceModuleKey, c.TargetModuleKey, c.Active, c.Definition.WithTolerance(percent))), ct);
    }

    private static Func<DemoContext, DemoRecord, UpdateRecordRequest> OrderStatus(string code) =>
        (ctx, r) => new UpdateRecordRequest(r.Id, ctx.Sales!.Values("order", ("status", ctx.Sales.Opt("order", code))), r.RowVersion);

    private static Func<DemoContext, DemoRecord, UpdateRecordRequest> ShipmentStatus(string code) =>
        (ctx, r) => new UpdateRecordRequest(r.Id, ctx.Inventory!.Values("shipment", ("status", ctx.Inventory.Opt("shipment", code))), r.RowVersion);
}
