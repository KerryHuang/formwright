using DynamicModules.Application.Dynamic.ConversionService.Commands.ConvertRecord;
using DynamicModules.Application.Dynamic.ConversionService.Data;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetPagedRecords;
using static DynamicModules.Application.Dynamic.DemoService.DemoText;

namespace DynamicModules.Application.Dynamic.DemoService.Scenarios;

/// <summary>
/// 「庫存」應用程式的虛構資料：2 個倉庫（品項、供應商、4 家客戶與送貨地址由 <see cref="MasterScenario"/> 建在共用主檔）；每個實物品項期初盤點入庫（庫存不足走查用的 <see cref="MasterScenario.ShortageItemNo"/> 只在主倉入 2）；<see cref="PurchaseScenario"/> 的 9 張採購單裡核准的那幾張，
/// 到貨單由倉管從採購單轉出（庫存對採購的整合轉換，轉換時選入庫倉）並過帳（另有一張過帳後被主管取消、一張停在草稿），
/// 全數到貨的由採購人員結案；2 張不經訂單的出貨單（過帳後庫存減少，其中一張出貨後被主管取消，沖回庫存；訂單轉出貨在 <see cref="ShipmentScenario"/>）；一張盤點差異調整。
/// 轉換核心的示範（pb1 D-19）：第 4 張的第二批到貨過帳後取消（採購單剩餘量回來）、第 5 張含一列服務（轉進貨只列實物）、
/// 第 8 張轉出一張進貨草稿（改超過剩餘量會被擋）。沒開採購時不做到貨。
/// 庫存異動由套件的事件在過帳、取消時自動寫入，全部走一般的建立、更新、轉換指令，權限與狀態機照常生效。
/// 期初庫存每品每倉 500（上述品項除外），出貨量遠低於庫存，所以不會出現負庫存。公司、人名、電話、Email 全是虛構（Email 一律 example.com）。
/// </summary>
public sealed class InventoryScenario : IDemoScenario
{
    public string Key => "inventory";
    public int Seed => 20261110;

    private const string Manager = "ops01";
    private const string Buyer = "buyer01";
    private const string Keeper = "keeper01";

    /// <summary>成品倉的名稱；生產的完工入庫以 Facts["name"] 認它（不靠建立順序）。</summary>
    internal const string FinishedGoodsWarehouse = "成品倉";
    private static readonly string[] Warehouses = ["主倉", FinishedGoodsWarehouse];

    public void Plan(DemoPlan plan)
    {
        var today = plan.Today;
        DateTime After(DateTime t, int days = 1) => plan.At(DateOnly.FromDateTime(t).AddDays(days), t);

        // ---- 倉庫（主管建立）；品項是共用主檔（MasterScenario 建立），服務品項不進庫存 ----
        var start = plan.At(today.AddDays(-90));
        var stockItems = MasterScenario.ItemsForApp(plan, DemoCatalog.InventoryAppId)
            .Where(i => (string?)i.Facts["itemType"] == "goods").ToList();
        // 庫存不足走查用的品項不備 500，另外只入少量
        var openingItems = stockItems.Where(i => (string?)i.Facts["no"] != MasterScenario.ShortageItemNo).ToList();
        var warehouses = new List<DemoRecord>();
        for (var i = 0; i < Warehouses.Length; i++)
        {
            var n = i;
            var warehouse = plan.Create("inv-warehouse", After(start, 0), Manager, $"倉庫 {Warehouses[i]} 建立", ctx => Create(ctx, "warehouse",
                ("code", $"WH-{(char)('A' + n)}"), ("name", Warehouses[n]), ("location", $"示範市工業區 {n + 1} 號廠房"), ("active", true)));
            warehouse.Facts["name"] = Warehouses[n];
            warehouses.Add(warehouse);
        }
        // 客戶：共用主檔往來對象（MasterScenario 建立；送貨地址在送貨地址主檔，也由 MasterScenario 建立）
        var customers = MasterScenario.ForApp(plan, DemoCatalog.InventoryAppId).Where(p => (string?)p.Facts["role"] == "customer").ToList();

        // ---- 期初盤點：每品每倉 500，由倉管建立並過帳 ----
        var openingAt = plan.At(today.AddDays(-88));
        for (var w = 0; w < warehouses.Count; w++)
        {
            var wh = warehouses[w];
            var adjust = plan.Create("inv-adjust", After(openingAt, 0), Keeper, $"{Warehouses[w]} 期初盤點 建立", ctx => new CreateRecordRequest(
                ctx.Inventory!.Ids.ModuleKeys["adjust"],
                ctx.Inventory.Values("adjust", ("warehouse", wh.Id), ("adjustDate", Iso(today.AddDays(-88))),
                    ("reason", ctx.Inventory.Opt("adjust", "opening")), ("status", ctx.Inventory.Opt("adjust", "draft"))),
                Details: new()
                {
                    [ctx.Inventory.Ids.ModuleKeys["adjust-line"]] = openingItems.Select(it => new DetailRowInput(null,
                        ctx.Inventory.Values("adjust-line", ("item", it.Id), ("qty", 500m)), null)).ToList()
                }));
            plan.Update(adjust, After(openingAt), Keeper, $"{Warehouses[w]} 期初盤點 過帳", Status("adjust", "posted"));
        }

        // 庫存不足走查用的品項：主倉只有 2（ShipmentScenario 另轉一張數量 3 的出貨單，過帳會被擋）
        if (stockItems.SingleOrDefault(i => (string?)i.Facts["no"] == MasterScenario.ShortageItemNo) is { } shortage)
        {
            var adjust = plan.Create("inv-adjust", After(openingAt, 0), Keeper, "法蘭墊片 期初盤點 建立", ctx => new CreateRecordRequest(
                ctx.Inventory!.Ids.ModuleKeys["adjust"],
                ctx.Inventory.Values("adjust", ("warehouse", warehouses[0].Id), ("adjustDate", Iso(today.AddDays(-88))),
                    ("reason", ctx.Inventory.Opt("adjust", "opening")), ("status", ctx.Inventory.Opt("adjust", "draft"))),
                Details: new()
                {
                    [ctx.Inventory.Ids.ModuleKeys["adjust-line"]] =
                        [new DetailRowInput(null, ctx.Inventory.Values("adjust-line", ("item", shortage.Id), ("qty", 2m)), null)]
                }));
            plan.Update(adjust, After(openingAt), Keeper, "法蘭墊片 期初盤點 過帳", Status("adjust", "posted"));
        }

        // ---- 到貨：採購單（PurchaseScenario 建立並核准）由倉管轉進貨單，入庫倉選主倉 ----
        var pos = plan.Records.GetValueOrDefault(PurchaseScenario.PoModule, []);
        for (var i = 0; i < pos.Count; i++)
        {
            var spec = PurchaseScenario.Pos[i];
            var po = pos[i];
            if (po.Facts.GetValueOrDefault(PurchaseScenario.ReadyAtFact) is not DateTime at) continue;
            var label = $"採購單第 {i + 1} 張";
            var wh = warehouses[0];
            // 一批到貨：重讀採購單後照比例轉出進貨單（草稿）
            DemoRecord Receive(int[] percents)
            {
                at = After(at, 3);
                plan.Refresh(po, at, Keeper, $"{label} 轉到貨單前重讀");
                at = After(at, 0);
                return plan.Convert("inv-receipt", at, Keeper, $"{label} 轉到貨單", ctx =>
                {
                    var rows = po.DetailRows[ctx.Purchase!.Ids.ModuleKeys["po-line"]];
                    var take = percents.Select((p, k) => (p, k)).Where(x => x.p > 0 && x.k < rows.Count)
                        .Select(x => new ConvertLineInput(rows[x.k].Id, Math.Max(1, spec.Lines[x.k].Qty * x.p / 100))).ToList();
                    return new ConvertRecordRequest(po.Id, "inv-po-to-receipt", null, ctx.Inventory!.Values("receipt", ("warehouse", wh.Id)), take);
                });
            }
            void Post(DemoRecord receipt)
            {
                at = After(at, 0);
                plan.Update(receipt, at, Keeper, $"{label} 到貨過帳", Status("receipt", "posted"));
            }
            DemoRecord? firstReceipt = null;
            foreach (var percents in spec.Receipts)
            {
                var receipt = Receive(percents);
                Post(receipt);
                firstReceipt ??= receipt;
            }
            if (firstReceipt is not null) firstReceipt.Facts["label"] = $"{label} 第 1 批到貨";   // 會計情境以它認出要轉進項發票的進貨單（s3c6）
            if (spec.Voided is { } voided)
            {
                var receipt = Receive(voided);
                Post(receipt);
                at = After(at);
                plan.Refresh(receipt, at, Manager, $"{label} 到貨取消前重讀");
                at = After(at, 0);
                plan.Update(receipt, at, Manager, $"{label} 到貨取消（沖回庫存）", Status("receipt", "cancelled"));
            }
            if (spec.Draft is { } draft) Receive(draft);
            if (spec.End == "closed")
            {
                at = After(at);
                plan.Refresh(po, at, Buyer, $"{label} 結案前重讀");
                at = After(at, 0);
                plan.Update(po, at, Buyer, $"{label} 結案", (ctx, r) => new UpdateRecordRequest(r.Id,
                    ctx.Purchase!.Values("po", ("status", ctx.Purchase.Opt("po", "closed"))), r.RowVersion));
            }
            // 採購退回（s2g2）：第 1 張採購單結案後，第 1 批到貨的第 1 列退 5 給供應商並過帳（已結案的採購單照常可退，D-10）；
            // 採購單已進貨量回寫 295。走查同一張進貨單再退超過剩餘量會被擋
            if (i == 0 && firstReceipt is { } source)
            {
                at = After(at);
                var ret = plan.Convert("inv-preturn", at, Keeper, $"{label} 轉採購退回單", ctx => new ConvertRecordRequest(source.Id, "inv-receipt-to-preturn", null,
                    ctx.Inventory!.Values("preturn", ("reason", ctx.Inventory.Opt("preturn", "quality")), ("returnDate", Iso(DateOnly.FromDateTime(at))),
                        ("remark", PurchaseReturnRemark)),
                    [new ConvertLineInput(source.DetailRows[ctx.Inventory.Ids.ModuleKeys["receipt-line"]][0].Id, 5)]));
                at = After(at, 0);
                plan.Update(ret, at, Keeper, $"{label} 採購退回過帳", Status("preturn", "posted"));
            }
        }

        // 棧板採購單（單位換算示範）：先收 1 棧板過帳（異動 1440 瓶；批號與效期 s2g5：兩批各 720，效期 120、210 天後），
        // 另 1 棧板停在草稿（轉單帶來的單位改不了）。到貨在預留示範的出貨之前，批號建議才挑得到
        if (plan.Records.GetValueOrDefault(PurchaseScenario.PalletPoModule, []) is [var palletPo])
        {
            var day = today.AddDays(-15);
            DemoRecord ReceivePallet(DateTime at, string label)
            {
                plan.Refresh(palletPo, at, Keeper, $"{label}前重讀");
                return plan.Convert("inv-receipt", at.AddMinutes(1), Keeper, label, ctx => new ConvertRecordRequest(palletPo.Id, "inv-po-to-receipt", null,
                    ctx.Inventory!.Values("receipt", ("warehouse", warehouses[0].Id)),
                    [new ConvertLineInput(palletPo.DetailRows[ctx.Purchase!.Ids.ModuleKeys["po-line"]][0].Id, 1)]));
            }
            var first = ReceivePallet(day.ToDateTime(new TimeOnly(10, 0)), "棧板採購單 第 1 棧板到貨");
            plan.Update(first, day.ToDateTime(new TimeOnly(10, 3)), Keeper, "棧板採購單 輸入批號與效期", (ctx, r) => new UpdateRecordRequest(r.Id, [], r.RowVersion,
                Details: new()
                {
                    [ctx.Inventory!.Ids.ModuleKeys["receipt-line"]] =
                    [
                        new DetailRowInput(r.DetailRows[ctx.Inventory.Ids.ModuleKeys["receipt-line"]][0].Id, [], r.DetailRows[ctx.Inventory.Ids.ModuleKeys["receipt-line"]][0].RowVersion,
                            Details: new()
                            {
                                [ctx.Inventory.Ids.ModuleKeys["receipt-lot"]] =
                                [
                                    ReceiptLot(ctx, "L2612A", today.AddDays(120), 720m),
                                    ReceiptLot(ctx, "L2612B", today.AddDays(210), 720m)
                                ]
                            })
                    ]
                }));
            plan.Update(first, day.ToDateTime(new TimeOnly(10, 5)), Keeper, "棧板採購單 到貨過帳", Status("receipt", "posted"));
            ReceivePallet(day.ToDateTime(new TimeOnly(15, 0)), "棧板採購單 第 2 棧板到貨（草稿）");
        }

        PlanLotDemos(plan, warehouses[0]);

        // 手動出貨的單價要自己填（不自動帶參考售價）
        // ---- 出貨單：2 張不經訂單、手動建立（由訂單轉的在 ShipmentScenario），過帳後庫存減少；第 2 張過帳後被主管取消（沖回庫存）----
        var shipments = new (int DaysAgo, int Customer, (string Item, int Qty, int Price)[] Lines, bool Cancel)[]
        {
            (40, 0, [("PT-001", 20, 234), ("PT-002", 20, 195)], false), (30, 1, [("FG-001", 2, 6800), ("PT-003", 10, 830)], true)
        };
        for (var i = 0; i < shipments.Length; i++)
        {
            var s = shipments[i];
            var date = today.AddDays(-s.DaysAgo);
            var label = $"出貨單第 {i + 1} 張";
            var customer = customers[s.Customer];
            var wh = warehouses[i == 1 ? 1 : 0];
            var at = plan.At(date);
            var shipment = plan.Create("inv-shipment", at, Keeper, $"{label} 建立", ctx => new CreateRecordRequest(
                ctx.Inventory!.Ids.ModuleKeys["shipment"],
                ctx.Inventory.Values("shipment", ("customer", customer.Id), ("warehouse", wh.Id), ("shipDate", Iso(date)),
                    ("status", ctx.Inventory.Opt("shipment", "draft"))),
                Details: new()
                {
                    [ctx.Inventory.Ids.ModuleKeys["shipment-line"]] = s.Lines.Select(l => new DetailRowInput(null,
                        ctx.Inventory.Values("shipment-line", ("item", MasterScenario.ItemByNo(plan, l.Item).Id), ("qty", (decimal)l.Qty),
                            ("price", (decimal)l.Price)), null)).ToList()
                }));
            at = After(at, 0);
            plan.Update(shipment, at, Keeper, $"{label} 出貨過帳", Status("shipment", "shipped"));
            if (!s.Cancel) continue;
            at = After(at, 2);
            plan.Refresh(shipment, at, Manager, $"{label} 取消前重讀");
            at = After(at, 0);
            plan.Update(shipment, at, Manager, $"{label} 取消（沖回庫存）", Status("shipment", "cancelled"));
        }

        // ---- 盤點差異調整：主倉的潤滑油盤少 3 L，拋光砂紙盤多 2 包 ----
        var countAt = plan.At(today.AddDays(-6));
        var count = plan.Create("inv-adjust", countAt, Keeper, "盤點差異 建立", ctx => new CreateRecordRequest(
            ctx.Inventory!.Ids.ModuleKeys["adjust"],
            ctx.Inventory.Values("adjust", ("warehouse", warehouses[0].Id), ("adjustDate", Iso(today.AddDays(-6))),
                ("reason", ctx.Inventory.Opt("adjust", "count")), ("status", ctx.Inventory.Opt("adjust", "draft"))),
            Details: new()
            {
                [ctx.Inventory.Ids.ModuleKeys["adjust-line"]] =
                [
                    new DetailRowInput(null, ctx.Inventory.Values("adjust-line", ("item", MasterScenario.ItemByNo(plan, "CS-001").Id), ("qty", -3m), ("note", "盤點短少")), null),
                    new DetailRowInput(null, ctx.Inventory.Values("adjust-line", ("item", MasterScenario.ItemByNo(plan, "CS-002").Id), ("qty", 2m), ("note", "盤點多出")), null)
                ]
            }));
        plan.Update(count, After(countAt, 0), Keeper, "盤點差異 過帳", Status("adjust", "posted"));

        // 排在最後且時刻固定：不動前面的亂數序列
        PlanPeriodCloseDemo(plan, warehouses[0], customers);
    }

    /// <summary>
    /// 庫存月結的示範單（s3b2，s3b 設計 §14）：<see cref="DemoPeriodLocks"/> 在產生的最後把庫存月結鎖到「今天往前兩個月」的月底，
    /// 所以那個月的 15 日備一張過帳的進貨、出貨、調整單（鎖定後看得到「已鎖定」，也示範被擋）；
    /// 上個月 15 日另留一張草稿進貨單（鎖到上個月底會被鎖前檢查擋下並列出它）。日期都相對今天，時刻固定。
    /// </summary>
    private static void PlanPeriodCloseDemo(DemoPlan plan, DemoRecord warehouse, List<DemoRecord> customers)
    {
        var today = plan.Today;
        var supplier = MasterScenario.ForApp(plan, DemoCatalog.InventoryAppId).FirstOrDefault(p => (string?)p.Facts["role"] == "supplier");
        if (supplier is null || customers.Count == 0) return;
        var item = MasterScenario.ItemByNo(plan, "PT-001");
        var locked = PeriodCloseDay(today, -2);
        var open = PeriodCloseDay(today, -1);

        DemoRecord Receipt(DateOnly date, string remark) => plan.Create("inv-receipt", date.ToDateTime(new TimeOnly(10, 0)), Keeper, $"{remark} 建立", ctx => new CreateRecordRequest(
            ctx.Inventory!.Ids.ModuleKeys["receipt"],
            ctx.Inventory.Values("receipt", ("supplier", supplier.Id), ("warehouse", warehouse.Id), ("receiptDate", Iso(date)),
                ("status", ctx.Inventory.Opt("receipt", "draft")), ("remark", remark)),
            Details: new()
            {
                [ctx.Inventory.Ids.ModuleKeys["receipt-line"]] =
                    [new DetailRowInput(null, ctx.Inventory.Values("receipt-line", ("item", item.Id), ("qty", 10m), ("price", 120m)), null)]
            }));

        plan.Update(Receipt(locked, PeriodCloseReceiptRemark), locked.ToDateTime(new TimeOnly(10, 5)), Keeper, $"{PeriodCloseReceiptRemark} 過帳", Status("receipt", "posted"));
        var shipment = plan.Create("inv-shipment", locked.ToDateTime(new TimeOnly(11, 0)), Keeper, $"{PeriodCloseShipmentRemark} 建立", ctx => new CreateRecordRequest(
            ctx.Inventory!.Ids.ModuleKeys["shipment"],
            ctx.Inventory.Values("shipment", ("customer", customers[0].Id), ("warehouse", warehouse.Id), ("shipDate", Iso(locked)),
                ("status", ctx.Inventory.Opt("shipment", "draft")), ("remark", PeriodCloseShipmentRemark)),
            Details: new()
            {
                [ctx.Inventory.Ids.ModuleKeys["shipment-line"]] =
                    [new DetailRowInput(null, ctx.Inventory.Values("shipment-line", ("item", item.Id), ("qty", 2m), ("price", 234m)), null)]
            }));
        plan.Update(shipment, locked.ToDateTime(new TimeOnly(11, 5)), Keeper, $"{PeriodCloseShipmentRemark} 出貨過帳", Status("shipment", "shipped"));
        var adjust = plan.Create("inv-adjust", locked.ToDateTime(new TimeOnly(14, 0)), Keeper, $"{PeriodCloseAdjustRemark} 建立", ctx => new CreateRecordRequest(
            ctx.Inventory!.Ids.ModuleKeys["adjust"],
            ctx.Inventory.Values("adjust", ("warehouse", warehouse.Id), ("adjustDate", Iso(locked)), ("reason", ctx.Inventory.Opt("adjust", "count")),
                ("status", ctx.Inventory.Opt("adjust", "draft")), ("remark", PeriodCloseAdjustRemark)),
            Details: new()
            {
                [ctx.Inventory.Ids.ModuleKeys["adjust-line"]] =
                    [new DetailRowInput(null, ctx.Inventory.Values("adjust-line", ("item", item.Id), ("qty", 1m), ("note", "月結前盤點多出")), null)]
            }));
        plan.Update(adjust, locked.ToDateTime(new TimeOnly(14, 5)), Keeper, $"{PeriodCloseAdjustRemark} 過帳", Status("adjust", "posted"));

        Receipt(open, PeriodCloseDraftRemark);
    }

    /// <summary>今天往前 <paramref name="months"/>（負數）個月的 15 日：那個月的單據日期。</summary>
    internal static DateOnly PeriodCloseDay(DateOnly today, int months)
    {
        var month = today.AddMonths(months);
        return new DateOnly(month.Year, month.Month, 15);
    }

    /// <summary>庫存月結示範單的備註（走查辨認用）。</summary>
    public const string PeriodCloseReceiptRemark = "庫存月結示範：已鎖定月份的進貨單",
        PeriodCloseShipmentRemark = "庫存月結示範：已鎖定月份的出貨單",
        PeriodCloseAdjustRemark = "庫存月結示範：已鎖定月份的盤點調整單",
        PeriodCloseDraftRemark = "庫存月結示範：上個月留的草稿進貨單（鎖到上月底會被擋）";

    private static DetailRowInput ReceiptLot(DemoContext ctx, string lotNo, DateOnly expiry, decimal qty) =>
        new(null, ctx.Inventory!.Values("receipt-lot", ("lotNo", lotNo), ("expiry", Iso(expiry)), ("qty", qty)), null);

    /// <summary>
    /// 批號與效期的其他示範（s2g5，氣泡水；時刻固定、不動亂數序列）：
    /// 22 天前氣泡水開批號與效期控管（之前的期初盤點算期初未分批）；20 天前手動進貨一批快到期的 L2611N（12 天後到期）與一批已過期的 L2510Z（15 天前到期）；
    /// 14 天前進貨 24 瓶 L2612C 後全數品質不良退回供應商（採退預填原批號）；3 天前把已過期的 L2510Z 報廢（過期批號不能出貨，只能報廢）。
        /// </summary>
    private static void PlanLotDemos(DemoPlan plan, DemoRecord warehouse)
    {
        var today = plan.Today;
        var supplier = MasterScenario.ForApp(plan, DemoCatalog.InventoryAppId).FirstOrDefault(p => (string?)p.Facts["role"] == "supplier");
        if (supplier is null) return;
        var water = MasterScenario.ItemByNo(plan, MasterScenario.WaterItemNo);

        DemoRecord Receive(int daysAgo, string label, params (string LotNo, int ExpiryDays, decimal Qty)[] lots)
        {
            var date = today.AddDays(-daysAgo);
            var at = date.ToDateTime(new TimeOnly(11, 0));
            var receipt = plan.Create("inv-receipt", at, Keeper, $"{label} 建立", ctx => new CreateRecordRequest(
                ctx.Inventory!.Ids.ModuleKeys["receipt"],
                ctx.Inventory.Values("receipt", ("supplier", supplier.Id), ("warehouse", warehouse.Id), ("receiptDate", Iso(date)),
                    ("status", ctx.Inventory.Opt("receipt", "draft")), ("remark", label)),
                Details: new()
                {
                    [ctx.Inventory.Ids.ModuleKeys["receipt-line"]] =
                    [
                        new DetailRowInput(null, ctx.Inventory.Values("receipt-line", ("item", water.Id), ("qty", lots.Sum(l => l.Qty)), ("price", 18m)), null,
                            Details: new() { [ctx.Inventory.Ids.ModuleKeys["receipt-lot"]] = lots.Select(l => ReceiptLot(ctx, l.LotNo, today.AddDays(l.ExpiryDays), l.Qty)).ToList() })
                    ]
                }));
            plan.Update(receipt, at.AddMinutes(5), Keeper, $"{label} 過帳", Status("receipt", "posted"));
            return receipt;
        }

        // 開批號與效期控管：之前的庫存（期初盤點）全部算「期初未分批」，之後的入庫都要有批號
        var enableAt = today.AddDays(-22).ToDateTime(new TimeOnly(9, 0));
        plan.Refresh(water, enableAt.AddMinutes(-1), Manager, "氣泡水 開批號控管前重讀");
        plan.Update(water, enableAt, Manager, "氣泡水 開批號控管與效期控管", (ctx, r) => new UpdateRecordRequest(r.Id,
            ctx.Inventory!.Values("item/item", ("lotControlled", true), ("expiryControlled", true), ("expiryWarnDays", 30)), r.RowVersion));

        Receive(20, LotNearExpiryRemark, ("L2611N", 12, 48m), ("L2510Z", -15, 6m));
        var returned = Receive(14, LotReturnReceiptRemark, ("L2612C", 150, 24m));

        var returnAt = today.AddDays(-13).ToDateTime(new TimeOnly(9, 0));
        var preturn = plan.Convert("inv-preturn", returnAt, Keeper, "採退示範 轉採購退回單", ctx => new ConvertRecordRequest(returned.Id, "inv-receipt-to-preturn", null,
            ctx.Inventory!.Values("preturn", ("reason", ctx.Inventory.Opt("preturn", "quality")), ("returnDate", Iso(today.AddDays(-13))), ("remark", LotReturnRemark)),
            [new ConvertLineInput(returned.DetailRows[ctx.Inventory.Ids.ModuleKeys["receipt-line"]][0].Id, 24)]));
        plan.Update(preturn, returnAt.AddMinutes(5), Keeper, "採退示範 過帳", Status("preturn", "posted"));

        // 報廢已過期的批號：報廢不自動分配，要自己指定批號（過期批號只能經報廢出庫）
        var scrapAt = today.AddDays(-3).ToDateTime(new TimeOnly(14, 0));
        var scrap = plan.Adopt("inv-misc", scrapAt, Keeper, "過期批號報廢 建立", async (ctx, ct) =>
        {
            var inv = ctx.Inventory!;
            var lots = await inv.Sender.Send(new GetPagedRecordsRequest(inv.Ids.ModuleKeys["lot"], 1, PagedRequest.MaxPagesSize, null, [], [], null), ct);
            if (!lots.IsSuccess) return lots;
            var key = inv.Key("lot.lotNo");
            var lot = ((PagedResponse<DynamicRecordResponse>)lots.Data!).Items.FirstOrDefault(r => r.Values.TryGetValue(key, out var v) && v?.GetString() == "L2510Z");
            if (lot is null) return ServiceResult.NotFound(MessageRef.Literal("找不到批號 L2510Z"));
            return await inv.Sender.Send(new CreateRecordRequest(inv.Ids.ModuleKeys["misc"],
                inv.Values("misc", ("type", inv.Opt("misc", "scrap")), ("reason", inv.Opt("misc", "expired")), ("warehouse", warehouse.Id),
                    ("entryDate", Iso(today.AddDays(-3))), ("status", inv.Opt("misc", "draft")), ("remark", LotScrapRemark)),
                Details: new()
                {
                    [inv.Ids.ModuleKeys["misc-line"]] =
                    [
                        new DetailRowInput(null, inv.Values("misc-line", ("item", water.Id), ("qty", 6m)), null,
                            Details: new() { [inv.Ids.ModuleKeys["misc-lot"]] = [new DetailRowInput(null, inv.Values("misc-lot", ("lot", lot.Id), ("qty", 6m)), null)] })
                    ]
                }), ct);
        });
        plan.Update(scrap, scrapAt.AddMinutes(5), Keeper, "過期批號報廢 過帳", Status("misc", "posted"));
    }

    /// <summary>批號示範單的備註（走查辨認用）。</summary>
    public const string LotNearExpiryRemark = "批號示範：快到期 L2611N 與已過期 L2510Z",
        LotReturnReceiptRemark = "批號示範：進貨 24 瓶 L2612C（之後品質不良全數退回）",
        LotReturnRemark = "批號示範：品質不良，原批 L2612C 全數退回",
        LotScrapRemark = "批號示範：已過期 L2510Z 報廢 6 瓶";

    /// <summary>採購退回示範單的備註（走查辨認用）。</summary>
    public const string PurchaseReturnRemark = "採退示範：品質不良退 5";

    private static CreateRecordRequest Create(DemoContext ctx, string module, params (string Code, object? Value)[] items) =>
        new(ctx.Inventory!.Ids.ModuleKeys[module], ctx.Inventory.Values(module, items));

    private static Func<DemoContext, DemoRecord, UpdateRecordRequest> Status(string module, string code) =>
        (ctx, r) => new UpdateRecordRequest(r.Id, ctx.Inventory!.Values(module, ("status", ctx.Inventory.Opt(module, code))), r.RowVersion);
}
