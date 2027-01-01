using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetPagedRecords;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord;

namespace DynamicModules.Application.Dynamic.DemoService.Scenarios;

/// <summary>
/// 簡化 MRP（s4p5，設計 §16）：新的一張木作餐桌訂單 10 張確認、自動開工令後執行 MRP。桌面板、加固桌腳、實木板材、塗料的現有量
/// 剛好多加既有工令還沒領的量，所以建議是桌面板工令 7 片，與請購草稿三列（加固桌腳 20、實木板材 2.85 公斤、塗料 1 桶）；其他品項備足。
/// 失敗分支：法蘭墊片沒填供應方式、舊式角鐵已停用，缺了也不建議；生管改過桌面板工令之後重跑，工令保留、只有請購草稿刪掉重建。
/// 排在最後、時刻固定、不抽亂數，其他劇本挑不到這裡的資料。生產、銷售、採購、庫存都開著才做。
/// </summary>
public sealed class MrpScenario : IDemoScenario
{
    public string Key => "mrp";
    public int Seed => 20270101;

    /// <summary>MRP 執行在 <see cref="DemoPlan.Records"/> 的鍵。</summary>
    public const string RunModule = "prod-mrp-run";

    public const string OldBracketItemNo = "TB-10";
    public const string OrderRemark = "MRP 示範：木作餐桌 10 張";
    public const string FirstRemark = "MRP 示範：第一次執行", RerunRemark = "MRP 示範：生管改過工令後重跑", TouchedRemark = "MRP 示範：生管已排定，先做這批";
    private const string Manager = "ops01", Keeper = "keeper01", Planner = MesProductionScenario.Planner;

    public void Plan(DemoPlan plan)
    {
        if (plan.Records.GetValueOrDefault("inv-warehouse", []).Count == 0 || plan.Records.GetValueOrDefault("prod-bom", []).Count == 0
            || !plan.Records.ContainsKey(PurchaseScenario.PoModule) || !plan.Records.ContainsKey("shipment-order")) return;
        const string itemSymbol = "item/item", lineSymbol = "item/item-uom", unitSymbol = "item/unit";
        static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);
        static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var day = plan.Today.AddDays(-1);
        DateTime At(int hour, int minute) => day.ToDateTime(new TimeOnly(hour, minute));
        DemoRecord Item(string no) => MasterScenario.ItemByNo(plan, no);
        long SupplierId(string name) => MasterScenario.ForApp(plan, DemoCatalog.PurchaseAppId).Single(p => (string?)p.Facts["name"] == name).Id;
        void EditItem(DemoRecord item, int minute, string label, Func<DemoContext, Dictionary<string, JsonElement?>> values, Func<DemoContext, Dictionary<string, List<DetailRowInput>>>? details = null)
        {
            plan.Refresh(item, At(17, 30 + minute), Manager, $"{label} 前重讀");
            plan.Update(item, At(17, 30 + minute), Manager, label, (ctx, r) => new UpdateRecordRequest(r.Id, values(ctx), r.RowVersion, details?.Invoke(ctx)));
        }

        // ---- 品項：主要供應商、塗料用桶採購、兩種沒有建議的品項 ----
        void Supplier(string no, int minute, string supplier) => EditItem(Item(no), minute, $"品項 {no} 設定主要供應商",
            ctx => new() { [ctx.Purchase!.Key($"{itemSymbol}.mainSupplier")] = Json(SupplierId(supplier)) });
        Supplier(MasterScenario.StrongLegItemNo, 0, "精工材料");
        Supplier(MasterScenario.BoardItemNo, 1, MasterScenario.HardwareSupplier);
        var barrel = plan.Create("demo-mrp-unit", At(17, 32), Manager, "單位 桶 建立", ctx => new CreateRecordRequest(ctx.Masters!.Ids.ModuleKeys[unitSymbol],
            ctx.Masters.Values(unitSymbol, ("code", "BRL"), ("name", "桶"), ("decimals", 0), ("active", true))));
        EditItem(Item(MasterScenario.PaintItemNo), 3, "塗料 設定以桶採購與主要供應商", ctx => new()
        {
            [ctx.Masters!.Key($"{itemSymbol}.purchaseUnit")] = Json(barrel.Id),
            [ctx.Purchase!.Key($"{itemSymbol}.mainSupplier")] = Json(SupplierId(MasterScenario.HardwareSupplier))
        }, ctx => new()
        {
            [ctx.Masters!.Ids.ModuleKeys[lineSymbol]] = [new DetailRowInput(null, ctx.Masters.Values(lineSymbol, ("unit", barrel.Id), ("ratio", 18m), ("active", true)), null)]
        });
        EditItem(Item(MasterScenario.ShortageItemNo), 4, "法蘭墊片 供應方式還沒決定", ctx => new() { [ctx.Masters!.Key($"{itemSymbol}.supplyType")] = null });
        var oldBracket = plan.Create("demo-mrp-item", At(17, 35), Manager, $"品項 {OldBracketItemNo} 建立", ctx =>
        {
            var m = ctx.Masters!;
            return new CreateRecordRequest(m.Ids.ModuleKeys[itemSymbol], m.Values(itemSymbol, ("no", OldBracketItemNo), ("name", "舊式角鐵"), ("itemType", m.Opt(itemSymbol, "goods")),
                ("category", m.Opt(itemSymbol, "part")), ("supplyType", m.Opt(itemSymbol, "buy")), ("stockUnit", MasterScenario.UnitOf(plan, "pcs").Id), ("price", 40m), ("cost", 25m), ("active", true)));
        });
        plan.Create("demo-mrp-workorder", At(17, 36), Planner, "展示架工令（用到舊式角鐵）建立", ctx => new CreateRecordRequest(ctx.Ids.ModuleKeys["workorder"],
            ctx.Values("workorder", ("item", Item(ReorderScenario.StandItemNo).Id), ("itemName", "展示架"), ("qty", 2m), ("dueDate", Iso(plan.Today.AddDays(12))),
                ("priority", ctx.Opt("workorder", "normal")), ("remark", "MRP 示範：用到已停用的舊式角鐵")),
            Details: new() { [ctx.Ids.ModuleKeys["wo-material"]] = [new DetailRowInput(null, ctx.Values("wo-material", ("item", oldBracket.Id), ("qty", 8m)), null)] }));
        EditItem(oldBracket, 7, "舊式角鐵 停用", ctx => ctx.Masters!.Values(itemSymbol, ("active", false)));

        // ---- 訂單：客戶負責人建立並確認，系統自動開木作餐桌工令（帶 V2 的製程與用料）----
        var customer = MasterScenario.ForApp(plan, DemoCatalog.SalesAppId).Single(p => (string?)p.Facts["name"] == "新航物流");
        var rep = MasterScenario.OwnerOf(customer);
        var order = plan.Create("demo-mrp-order", At(17, 40), rep, $"訂單「{OrderRemark}」建立", ctx =>
        {
            var s = ctx.Sales!;
            var due = Iso(plan.Today.AddDays(14));
            return new CreateRecordRequest(s.Ids.ModuleKeys["order"], s.Values("order", ("customer", customer.Id), ("orderDate", Iso(day)), ("dueDate", due),
                ("status", s.Opt("order", "draft")), ("owner", rep), ("remark", OrderRemark)), Details: new()
            {
                [s.Ids.ModuleKeys["order-line"]] = [new DetailRowInput(null, s.Values("order-line", ("item", Item(MasterScenario.TableItemNo).Id), ("qty", 10m), ("dueDate", due)), null)]
            });
        });
        plan.Update(order, At(17, 42), rep, $"訂單「{OrderRemark}」確認", (ctx, r) => new UpdateRecordRequest(r.Id, ctx.Sales!.Values("order", ("status", ctx.Sales.Opt("order", "confirmed"))), r.RowVersion));

        // ---- 備料：現有量讓建議剛好是設計的例子 ----
        var warehouse = plan.Records["inv-warehouse"][0];
        var stock = plan.Adopt("demo-mrp-adjust", At(17, 50), Keeper, "MRP 示範 盤點入庫 建立", async (ctx, ct) =>
        {
            // 餐桌共用的零件：既有工令還沒領的量，加上要示範的現有量
            var wanted = new Dictionary<long, decimal>
            {
                [Item(MasterScenario.TopItemNo).Id] = 24, [Item(MasterScenario.LegItemNo).Id] = 20, [Item(MasterScenario.StrongLegItemNo).Id] = 44, [Item(MasterScenario.BracketItemNo).Id] = 80,
                [Item(MasterScenario.BoardItemNo).Id] = 1, [Item(MasterScenario.DrawerItemNo).Id] = 30, [Item(MasterScenario.FrameItemNo).Id] = 30
            };
            var keep = wanted.Keys.Append(Item(MasterScenario.TableItemNo).Id).Append(Item(MasterScenario.PaintItemNo).Id).Append(Item(MasterScenario.ShortageItemNo).Id)
                .Append(Item(MasterScenario.WaterItemNo).Id).ToHashSet();   // 氣泡水的庫存本來就夠，效期批號也不從盤點加
            // 其他實物品項：已確認訂單還沒出的量全部備足，只會出現「不缺」
            var goods = plan.Records[MasterScenario.ItemModule].Where(i => (string?)i.Facts.GetValueOrDefault("itemType") == "goods").Select(i => i.Id).ToHashSet();
            var failed = await AddOpenOrderLinesAsync(ctx, wanted, goods, keep, ct);
            if (failed is not null) return failed;
            var inv = ctx.Inventory!;
            // 批號控管的成品（第一張完工批號工令的品項）：加到它自己的完工批號
            var lotControlled = plan.Records.GetValueOrDefault("prod-workorder", []).Where(w => w.Facts.GetValueOrDefault("lotControlled") is true).Select(w => ((DemoRecord)w.Facts["item"]!).Id).ToHashSet();
            var lots = await ctx.Sender.Send(new GetPagedRecordsRequest(inv.Ids.ModuleKeys["lot"], 1, PagedRequest.MaxPagesSize, null, [], [], null), ct);
            if (!lots.IsSuccess) return lots;
            var lotOf = ((PagedResponse<DynamicRecordResponse>)lots.Data!).Items.Where(l => l.Values.GetValueOrDefault(inv.Key("lot.item")) is { ValueKind: JsonValueKind.Number })
                .GroupBy(l => l.Values[inv.Key("lot.item")]!.Value.GetInt64()).ToDictionary(g => g.Key, g => g.Min(l => l.Id));
            if (lotControlled.FirstOrDefault(i => wanted.ContainsKey(i) && !lotOf.ContainsKey(i)) is var missing and not 0)
                return ServiceResult.Conflict(MessageRef.Literal($"MRP 示範找不到品項 {missing} 的完工批號"));
            DetailRowInput Line(long item, decimal qty) => new(null, inv.Values("adjust-line", ("item", item), ("qty", qty)), null,
                Details: lotControlled.Contains(item) ? new() { [inv.Ids.ModuleKeys["adjust-lot"]] = [new DetailRowInput(null, inv.Values("adjust-lot", ("lot", lotOf[item]), ("qty", qty)), null)] } : null);
            return await ctx.Sender.Send(new CreateRecordRequest(inv.Ids.ModuleKeys["adjust"], inv.Values("adjust", ("warehouse", warehouse.Id), ("adjustDate", Iso(day)),
                ("reason", inv.Opt("adjust", "opening")), ("status", inv.Opt("adjust", "draft"))), Details: new()
            {
                [inv.Ids.ModuleKeys["adjust-line"]] = [.. wanted.Select(w => Line(w.Key, w.Value))]
            }), ct);
        });
        plan.Update(stock, At(17, 51), Keeper, "MRP 示範 盤點入庫 過帳", (ctx, r) => new UpdateRecordRequest(r.Id, ctx.Inventory!.Values("adjust", ("status", ctx.Inventory.Opt("adjust", "posted"))), r.RowVersion));

        // ---- 執行、生管改工令、重跑 ----
        CreateRecordRequest Request(DemoContext ctx, string remark) => new(ctx.Ids.ModuleKeys["mrp-run"], ctx.Values("mrp-run", ("note", remark)));
        var first = plan.Create(RunModule, At(17, 53), Manager, "MRP 第一次執行", ctx => Request(ctx, FirstRemark));
        plan.Run(At(17, 56), Planner, "生管改桌面板的建議工令", async (ctx, ct) =>
        {
            var run = await ctx.Sender.Send(new GetRecordRequest(first.Id), ct);
            if (!run.IsSuccess) return run;
            var top = ctx.Ids.ModuleKeys["workorder"];
            if (((DynamicRecordResponse)run.Data!).PlanOutputs?.FirstOrDefault(o => o.ModuleKey == top) is not { } made)
                return ServiceResult.Conflict(MessageRef.Literal("MRP 示範沒有建出桌面板工令"));
            var wo = await ctx.Sender.Send(new GetRecordRequest(made.RecordId), ct);
            return wo.IsSuccess ? await ctx.Sender.Send(new UpdateRecordRequest(made.RecordId, ctx.Values("workorder", ("remark", TouchedRemark)), ((DynamicRecordResponse)wo.Data!).RowVersion), ct) : wo;
        });
        plan.Adopt(RunModule, At(17, 59), Manager, "MRP 重跑", async (ctx, ct) =>
        {
            var asked = await ctx.Sender.Send(Request(ctx, RerunRemark), ct);
            if (asked.Params is null || JsonSerializer.SerializeToElement(asked.Params).TryGetProperty("warnings", out var keys) is false)
                return asked.IsSuccess ? ServiceResult.Conflict(MessageRef.Literal("MRP 重跑應該先要求確認")) : asked;
            ctx.Acknowledgement!.AddHeader(keys.GetString());
            try { return await ctx.Sender.Send(Request(ctx, RerunRemark), ct); }
            finally { ctx.Acknowledgement.Clear(); }
        });
    }

    /// <summary>已確認、變更中的訂單明細還沒出的庫存單位量，只算 <paramref name="goods"/>，依品項加總；<paramref name="keep"/> 的品項不動。失敗時回那個結果。</summary>
    private static async Task<ServiceResult?> AddOpenOrderLinesAsync(DemoContext ctx, Dictionary<long, decimal> wanted, IReadOnlySet<long> goods, IReadOnlySet<long> keep, CancellationToken ct)
    {
        var s = ctx.Sales!;
        var (status, item, open) = (s.Key("order.status"), s.Key("order-line.item"), s.Key("order-line.openStockQty"));
        var counted = new[] { s.Opt("order", "confirmed").GetString(), s.Opt("order", "changing").GetString() };
        using var _ = Common.Acting.ActingScope.Begin("admin");
        for (var no = 1; ; no++)
        {
            var page = await ctx.Sender.Send(new GetPagedRecordsRequest(s.Ids.ModuleKeys["order"], no, PagedRequest.MaxPagesSize, null, [], [], null), ct);
            if (!page.IsSuccess) return page;
            var orders = (PagedResponse<DynamicRecordResponse>)page.Data!;
            foreach (var o in orders.Items.Where(o => o.Values.GetValueOrDefault(status) is { } v && counted.Contains(v.GetString())))
            {
                var full = await ctx.Sender.Send(new GetRecordRequest(o.Id), ct);
                if (!full.IsSuccess) return full;
                foreach (var line in ((DynamicRecordResponse)full.Data!).Details!.GetValueOrDefault(s.Ids.ModuleKeys["order-line"], []))
                    if (line.Values.GetValueOrDefault(item) is { ValueKind: JsonValueKind.Number } i && goods.Contains(i.GetInt64()) && !keep.Contains(i.GetInt64())
                        && line.Values.GetValueOrDefault(open) is { ValueKind: JsonValueKind.Number } q && q.GetDecimal() > 0)
                        wanted[i.GetInt64()] = wanted.GetValueOrDefault(i.GetInt64()) + q.GetDecimal();
            }
            if (orders.Items.Count < PagedRequest.MaxPagesSize) return null;
        }
    }
}
