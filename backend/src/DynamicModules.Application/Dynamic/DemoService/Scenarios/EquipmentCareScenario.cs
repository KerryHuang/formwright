using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;

namespace DynamicModules.Application.Dynamic.DemoService.Scenarios;

/// <summary>
/// 今天前 180 天：maint01 在共用主檔設備建 12 台設備（類別、型號、放置地點是主檔基本欄位；保養週期、運轉時數是設備保養貢獻在主檔上的欄位，pb4 TD-05），最後一台在昨天停用；manager01 替生產的 8 家客戶（<see cref="MasterScenario"/> 建在共用主檔往來對象）
/// 補上銷售貢獻的信用等級與網站（pb2 起由銷售貢獻）。
/// 之後每台設備每隔一個保養週期一筆設備保養的保養紀錄（含更換零件），每筆保養後 maint01 更新設備的上次保養日與累計運轉時數。
/// 規劃順序排在報修之前：報修要參照這裡建的設備記錄。
/// </summary>
public sealed class EquipmentCareScenario : IDemoScenario
{
    public string Key => "equipment-care";
    public int Seed => 20261103;

    private const string Maint = "maint01";
    private const string Manager = "manager01";
    private const int HistoryDays = 180;

    /// <summary>設備主檔模組的符號（基本欄位用 <see cref="DemoContext.Masters"/> 解析，設備保養貢獻的欄位用 <see cref="DemoContext.Maintenance"/> 解析）。</summary>
    public const string EquipmentSymbol = "equipment/equipment";

    /// <summary>第 n 台設備最後一筆保養的下次保養日 = 今天 + δ。</summary>
    private static readonly int[] Deltas = [-10, -3, 0, 2, 4, 6, 9, 15, 20, 25, 30, 40];

    /// <summary>12 台設備（虛構），依序對應 <see cref="Deltas"/>。</summary>
    public static readonly (string No, string Name)[] Equipment =
    [
        ("EQ-0001", "CNC 車床 A"), ("EQ-0002", "CNC 車床 B"), ("EQ-0003", "立式加工中心"), ("EQ-0004", "臥式加工中心"), ("EQ-0005", "平面研磨機"),
        ("EQ-0006", "雷射切割機"), ("EQ-0007", "折彎機"), ("EQ-0008", "焊接機器人"), ("EQ-0009", "空壓機"),
        ("EQ-0010", "三次元量測儀"), ("EQ-0011", "包裝機"), ("EQ-0012", "堆高機")
    ];

    /// <summary>依序對應 <see cref="Equipment"/> 的類別代號、型號、放置地點（虛構通用值）。</summary>
    private static readonly (string Category, string Model, string Location)[] Specs =
    [
        ("machine", "LT-500", "一廠 A 區"), ("machine", "LT-500", "一廠 A 區"), ("machine", "MC-850", "一廠 B 區"), ("machine", "MC-630", "一廠 B 區"),
        ("machine", "GR-300", "一廠 B 區"), ("machine", "LC-3015", "二廠 加工區"), ("machine", "PB-100", "二廠 加工區"), ("machine", "WR-6", "二廠 組裝區"),
        ("machine", "AC-200", "一廠 A 區"), ("instrument", "CMM-700", "品管室"), ("machine", "PK-80", "出貨區"), ("vehicle", "FL-25", "倉庫")
    ];

    /// <summary>
    /// 週期依序輪流。最後一筆保養日 = 今天 + δ − 週期，要 ≤ 昨天，所以週期必須大於 δ；
    /// 這個輪流順序剛好讓 δ 30、40 的設備分到 60、90 天，每支都滿足，不必另外調整。
    /// </summary>
    private static readonly int[] Cycles = [30, 45, 60, 90];

    private static readonly string[] Categories = ["clean", "parts", "calibrate", "lubricate", "inspect"];

    private static readonly (string Name, int MinCost, int MaxCost)[] Parts =
    [
        ("軸承", 200, 800), ("彈簧", 50, 200), ("密封圈", 80, 300), ("傳動皮帶", 800, 3000), ("線性滑軌", 2000, 8000), ("油管接頭", 150, 600)
    ];

    private static readonly string[] Notes = ["主軸周邊有輕微油污，已清除", "冷卻液流量偏低，下次保養複查", "運轉順暢，無異音"];

    public void Plan(DemoPlan plan)
    {
        var today = plan.Today;
        var rnd = plan.Random;
        var start = today.AddDays(-HistoryDays);

        // ---- 生產的客戶：往來對象本身由共用主檔情境建立，這裡補銷售貢獻的欄位 ----
        var customers = MasterScenario.ForApp(plan, DemoCatalog.ProductionAppId);
        for (var c = 0; c < customers.Count; c++)
        {
            var credit = new[] { "a", "b", "c" }[c % 3];
            var site = $"https://c{c + 1:000}.example.com";
            plan.Update(customers[c], plan.At(today.AddDays(-87 + c)), Manager, $"客戶 {customers[c].Facts["name"]} 設定信用等級與網站", (ctx, r) =>
                new UpdateRecordRequest(r.Id, ctx.Sales!.Values(MasterScenario.PartnerSymbol,
                    ("creditLevel", ctx.Sales.Opt(MasterScenario.PartnerSymbol, credit)), ("website", site)), r.RowVersion));
        }

        for (var m = 0; m < Deltas.Length; m++)
        {
            var (code, name) = Equipment[m];
            var (category, model, location) = Specs[m];
            var cycle = Cycles[m % Cycles.Length];
            var hours = rnd.Next(500, 20_001);
            var initialHours = hours;
            var createdAt = plan.At(start);
            var info = plan.Create("equipment", createdAt, Maint, $"設備 {code} 建立", ctx =>
            {
                var values = ctx.Masters!.Values(EquipmentSymbol, ("no", code), ("name", name),
                    ("category", ctx.Masters.Opt(EquipmentSymbol, category)), ("model", model), ("location", location));
                foreach (var (key, value) in ctx.Maintenance!.Values(EquipmentSymbol, ("cycleDays", cycle), ("runHours", initialHours))) values[key] = value;
                return new CreateRecordRequest(ctx.Masters.Ids.ModuleKeys[EquipmentSymbol], values);
            });

            // 最後一筆往前每隔一個週期一筆，不早於今天前 180 天；由舊到新規劃
            var dates = new List<DateOnly>();
            for (var d = today.AddDays(Deltas[m] - cycle); d >= start; d = d.AddDays(-cycle)) dates.Insert(0, d);

            var previous = createdAt;
            for (var k = 0; k < dates.Count; k++)
            {
                var at = plan.At(dates[k], previous);
                previous = at;
                var careDate = DateOnly.FromDateTime(at);
                var label = $"保養 {code} 第 {k + 1} 筆";
                var categories = Categories.OrderBy(_ => rnd.Next()).Take(rnd.Next(1, 4)).ToArray();
                var startTime = new TimeOnly(8, 0).AddMinutes(30 * rnd.Next(16)).ToString("HH:mm", CultureInfo.InvariantCulture);
                var cost = rnd.Next(5, 201) * 100;
                var note = rnd.NextDouble() < 0.3 ? Notes[rnd.Next(Notes.Length)] : null;

                var care = plan.Create("care", at, Maint, label, ctx =>
                {
                    var m = ctx.Maintenance!;
                    var values = m.Values("care",
                        ("equipment", info.Id), ("categories", m.Opts("care", categories)), ("technician", Maint),
                        ("careDate", Iso(careDate)), ("startTime", startTime), ("cycleDays", cycle), ("cost", (decimal)cost));
                    if (note is not null) values[m.Key("care.note")] = JsonSerializer.SerializeToElement(note);
                    return new CreateRecordRequest(m.Ids.ModuleKeys["care"], values);
                });

                if (categories.Contains("parts"))
                {
                    var count = rnd.Next(1, 4);
                    for (var p = 0; p < count; p++)
                    {
                        var part = Parts[rnd.Next(Parts.Length)];
                        var qty = rnd.Next(1, 5);
                        var unitCost = rnd.Next(part.MinCost, part.MaxCost + 1);
                        plan.Create("part", at, Maint, $"{label} 更換零件 {p + 1}", ctx => new CreateRecordRequest(
                            ctx.Maintenance!.Ids.ModuleKeys["part"],
                            ctx.Maintenance.Values("part", ("care", care.Id), ("partName", part.Name), ("qty", qty), ("unitCost", (decimal)unitCost))));
                    }
                }

                hours += rnd.Next(100, 801);
                var total = hours;
                plan.Update(info, at, Maint, $"{label} 更新設備", (ctx, r) => new UpdateRecordRequest(r.Id,
                    ctx.Maintenance!.Values(EquipmentSymbol, ("lastCareDate", Iso(careDate)), ("runHours", total)), r.RowVersion));
            }

            // 一台停用示範（pb4 D-16）：放在最後一台保養完之後，不影響前面各台抽到的亂數
            if (m == Deltas.Length - 1)
                plan.Update(info, plan.At(today.AddDays(-1), previous), Maint, $"設備 {code} 停用", (ctx, r) =>
                    new UpdateRecordRequest(r.Id, ctx.Masters!.Values(EquipmentSymbol, ("active", false)), r.RowVersion));
        }
    }

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
