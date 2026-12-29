using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.PlanService;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;

namespace DynamicModules.Application.Dynamic.DemoService.Scenarios;

/// <summary>
/// 安全庫存補貨（s4p4，設計 §16）：補貨專用的三個品項，加上既有的氣泡水補設最低量、補貨量與主要供應商。時刻固定、不抽亂數，其他劇本的資料不變。
/// 成功路徑：採購人員昨天傍晚按「立即檢查」，螺絲包（最低 200、補貨量 500）與氣泡水（補貨量一棧板）進一張請購單草稿，氣泡水換成 2 棧板。
/// 失敗分支：低於最低量的自製品（展示架）標「不產生建議」；封箱膠帶的預設採購單位（箱）已停用，改用庫存單位；
/// 昨天早上的排程指定了倉管，權限不足而失敗，留一筆失敗紀錄並通知，管理員隨後改成採購人員、把排程關著（走查時可以自己開）。
/// 採購與庫存都開著才做。
/// </summary>
public sealed class ReorderScenario : IDemoScenario
{
    public string Key => "reorder";
    public int Seed => 20261229;

    /// <summary>補貨檢查在 <see cref="DemoPlan.Records"/> 的鍵。</summary>
    public const string RunModule = "pur-reorder-run";

    public const string PlanKey = "purchase.pur-reorder";
    public const string ScrewItemNo = "RP-001", TapeItemNo = "RP-002", StandItemNo = "RP-003";
    public const string RunRemark = "補貨示範：螺絲包與氣泡水";
    private const string Manager = "ops01", Buyer = "buyer01", Keeper = "keeper01", Admin = "admin";

    /// <summary>氣泡水現有約兩棧板，最低量設得比現有量高一棧板多，才示範得出「補 2 棧板」。</summary>
    private const decimal WaterMin = 5000m, WaterLot = 1440m;

    private sealed record Spec(string No, string Name, string Category, string Unit, int Price, int Cost, bool Make, decimal Min, decimal? Lot, string? Supplier, (string Unit, int Ratio)? Pack);

    private static readonly Spec[] Items =
    [
        new(ScrewItemNo, "螺絲包", "part", "pack", 60, 35, false, 200, 500, MasterScenario.HardwareSupplier, null),
        new(TapeItemNo, "封箱膠帶", "consumable", "個", 45, 25, false, 30, null, null, ("箱", 24)),
        new(StandItemNo, "展示架", "finished", "個", 1800, 1100, true, 10, null, null, null)
    ];

    public void Plan(DemoPlan plan)
    {
        if (plan.Records.GetValueOrDefault("inv-warehouse", []).Count == 0 || !plan.Records.ContainsKey(PurchaseScenario.PoModule)) return;
        const string itemSymbol = "item/item", lineSymbol = "item/item-uom";
        static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);
        long SupplierId(string name) => MasterScenario.ForApp(plan, DemoCatalog.PurchaseAppId).Single(p => (string?)p.Facts["name"] == name).Id;
        void Reorder(DemoContext purchase, Dictionary<string, JsonElement?> values, decimal min, decimal? lot, string? supplier)
        {
            values[purchase.Key($"{itemSymbol}.reorderMin")] = Json(min);
            if (lot is { } l) values[purchase.Key($"{itemSymbol}.reorderQty")] = Json(l);
            if (supplier is not null) values[purchase.Key($"{itemSymbol}.mainSupplier")] = Json(SupplierId(supplier));
        }

        var created = plan.Today.AddDays(-40).ToDateTime(new TimeOnly(9, 0));
        foreach (var (spec, i) in Items.Select((s, i) => (s, i)))
        {
            var item = plan.Create(MasterScenario.ItemModule, created.AddMinutes(i), Manager, $"品項 {spec.No} 建立", ctx =>
            {
                var m = ctx.Masters!;
                var values = m.Values(itemSymbol, ("no", spec.No), ("name", spec.Name), ("itemType", m.Opt(itemSymbol, "goods")),
                    ("category", m.Opt(itemSymbol, spec.Category)), ("supplyType", m.Opt(itemSymbol, spec.Make ? "make" : "buy")),
                    ("stockUnit", MasterScenario.UnitOf(plan, spec.Unit).Id), ("price", (decimal)spec.Price), ("cost", (decimal)spec.Cost), ("active", true));
                Reorder(ctx.Purchase!, values, spec.Min, spec.Lot, spec.Supplier);
                if (spec.Pack is not { } pack) return new CreateRecordRequest(m.Ids.ModuleKeys[itemSymbol], values);
                var unit = MasterScenario.UnitOf(plan, pack.Unit).Id;
                values[m.Key($"{itemSymbol}.purchaseUnit")] = Json(unit);
                return new CreateRecordRequest(m.Ids.ModuleKeys[itemSymbol], values, Details: new()
                {
                    [m.Ids.ModuleKeys[lineSymbol]] = [new DetailRowInput(null, m.Values(lineSymbol, ("unit", unit), ("ratio", (decimal)pack.Ratio), ("active", true)), null)]
                });
            });
            item.Facts["no"] = spec.No;
            item.Facts["name"] = spec.Name;
            item.Facts["apps"] = Array.Empty<string>();
            item.Facts["itemType"] = "goods";
            item.Facts["category"] = spec.Category;
            if (spec.Pack is null) continue;
            plan.Update(item, created.AddDays(20), Manager, $"品項 {spec.No} 停用換算單位", (ctx, r) =>
            {
                var m = ctx.Masters!;
                var row = r.DetailRows[m.Ids.ModuleKeys[lineSymbol]].Single();
                return new UpdateRecordRequest(r.Id, [], r.RowVersion, Details: new()
                {
                    [m.Ids.ModuleKeys[lineSymbol]] = [new DetailRowInput(row.Id, m.Values(lineSymbol, ("active", false)), row.RowVersion)]
                });
            });
        }

        var yesterday = plan.Today.AddDays(-1);
        DateTime Clock(int hour, int minute) => yesterday.ToDateTime(new TimeOnly(hour, minute));
        // 排程失敗：前天傍晚指定了倉管，昨天早上（關機錯過 06:00，開機後補跑）執行時缺權限
        SetSchedule(plan, plan.Today.AddDays(-2).ToDateTime(new TimeOnly(17, 0)), "計畫排程 指定倉管", true, Keeper);
        plan.Run(Clock(8, 5), Keeper, "計畫排程 倉管權限不足而失敗", (ctx, ct) => ctx.Sender.Send(new RehearsePlanFailureRequest(PlanKey), ct));
        SetSchedule(plan, Clock(9, 0), "計畫排程 改成採購人員並關閉", false, Buyer);

        var water = MasterScenario.ItemByNo(plan, MasterScenario.WaterItemNo);
        plan.Refresh(water, Clock(17, 40), Manager, "氣泡水 設定最低量前重讀");
        plan.Update(water, Clock(17, 41), Manager, "氣泡水 設定最低量、補貨量與主要供應商", (ctx, r) =>
        {
            var values = new Dictionary<string, JsonElement?>();
            Reorder(ctx.Purchase!, values, WaterMin, WaterLot, "精工材料");
            return new UpdateRecordRequest(r.Id, values, r.RowVersion);
        });
        plan.Create(RunModule, Clock(17, 55), Buyer, "補貨檢查 立即檢查", ctx =>
            new CreateRecordRequest(ctx.Purchase!.Ids.ModuleKeys["reorder-run"], ctx.Purchase.Values("reorder-run", ("note", RunRemark))));
    }

    private static void SetSchedule(DemoPlan plan, DateTime at, string label, bool active, string runAs) =>
        plan.Run(at, Admin, label, async (ctx, ct) =>
        {
            var list = await ctx.Sender.Send(new ListPlanSettingsRequest(), ct);
            if (!list.IsSuccess) return list;
            var version = ((PlanSettingsResponse)list.Data!).Plans.Single(p => p.Key == PlanKey).RowVersion;
            return await ctx.Sender.Send(new SavePlanScheduleRequest(PlanKey, new PlanScheduleBody(active, null, runAs, version)), ct);
        });
}
