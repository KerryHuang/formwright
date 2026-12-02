using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;

namespace DynamicModules.Application.Dynamic.DemoService.Scenarios;

/// <summary>
/// 品質異常 30 筆（今天前 1–60 天均勻分布）：第 3、6…30 筆由 floor01、floor02 輪流建立（不選重大、不填不良率），
/// 其他 20 筆由 qa01 建立（其中 6 筆重大）；qa01 在 +1 天處置、+5 天結案。文中「第 n 筆」從 1 起算。
/// 模組在品質管理積木包（pb4），訂單、工令是品質管理對銷售、生產的整合欄位。
/// 每筆都填品項；第 2、5…29 筆另填工令（發放過的工令，品項與訂單跟著工令；發現日期早於工令建立日時改成建立日＋1 天），
/// 所以規劃順序排在 <see cref="MesProductionScenario"/> 之後。
/// </summary>
public sealed class QualityScenario : IDemoScenario
{
    public const int Count = 30;

    public string Key => "quality";
    public int Seed => 20261104;

    private const string Qa = "qa01";
    private const int CriticalCount = 6;

    /// <summary>重大且未結案（距今 20 天內）至少要有的筆數。</summary>
    private const int CriticalOpenCount = 2;

    private static readonly string[] Kinds = ["appearance", "dimension", "function", "material", "other"];

    /// <summary>不良原因（人員、設備、材料、方法、環境、其他），和異常類型各自獨立。</summary>
    private static readonly string[] Causes = ["man", "machine", "cause-material", "method", "environment", "cause-other"];

    private static readonly string[] Actions = ["rework", "scrap", "sort", "concession", "return"];

    private static readonly string[] Units = ["加工課", "設備課", "組裝課", "外包廠商"];

    public void Plan(DemoPlan plan)
    {
        var today = plan.Today;
        var rnd = plan.Random;
        var orders = plan.Records.GetValueOrDefault("order") ?? [];
        var dates = Enumerable.Range(1, Count)
            .ToDictionary(n => n, n => today.AddDays(-(60 - (int)Math.Round((n - 1) * 59.0 / (Count - 1)))));
        var released = (plan.Records.GetValueOrDefault("prod-workorder") ?? []).Where(w => w.Facts.GetValueOrDefault("released") is true).ToList();
        if (released.Count == 0)
            throw new InvalidOperationException("生產情境必須排在品質異常之前：品質異常要挑的工令還沒有規劃");
        var workOrders = new Dictionary<int, DemoRecord>();
        foreach (var n in dates.Keys.Where(n => n % 3 == 2).ToList())
        {
            var earlier = released.Where(w => w.Date < dates[n]).ToList();
            var wo = earlier.Count > 0 ? earlier[rnd.Next(earlier.Count)] : released.MinBy(w => w.Date)!;
            if (dates[n] <= wo.Date) dates[n] = wo.Date.AddDays(1);
            workOrders[n] = wo;
        }
        var byQa = dates.Keys.Where(n => n % 3 != 0).ToList();
        // 6 筆重大：先從距今 20 天內的挑 2 筆（未結案），其餘從剩下的 qa01 記錄挑
        var recent = byQa.Where(n => today.DayNumber - dates[n].DayNumber <= 20).OrderBy(_ => rnd.Next()).Take(CriticalOpenCount).ToList();
        var critical = recent.Concat(byQa.Except(recent).OrderBy(_ => rnd.Next()).Take(CriticalCount - CriticalOpenCount)).ToHashSet();

        for (var n = 1; n <= Count; n++)
        {
            var date = dates[n];
            var days = today.DayNumber - date.DayNumber;
            var creator = n % 3 != 0 ? Qa : n / 3 % 2 == 1 ? "floor01" : "floor02";
            var candidates = orders.Where(o => o.Date <= date.AddDays(-1) && o.Facts["status"] is not ("draft" or "cancelled")).ToList();
            var wo = workOrders.GetValueOrDefault(n);
            // 備庫工令沒有來源訂單：照沒填工令的一樣從訂單裡挑
            var order = wo?.Facts.GetValueOrDefault("order") as DemoRecord ?? candidates[rnd.Next(candidates.Count)];
            var item = wo is null
                ? MasterScenario.ItemByNo(plan, MesProductionScenario.ItemNos[rnd.Next(MesProductionScenario.ItemNos.Length)])
                : (DemoRecord)wo.Facts["item"]!;
            var kind = Kinds[rnd.Next(Kinds.Length)];
            var cause = Causes[rnd.Next(Causes.Length)];
            var severity = critical.Contains(n) ? "critical" : rnd.Next(2) == 0 ? "minor" : "normal";
            var status = days switch { > 20 => "closed", >= 7 => "handling", _ => "open" };
            var label = $"品質異常第 {n} 筆";

            var createdAt = plan.At(date);
            var issue = plan.Create("quality", createdAt, creator, $"{label} 開立", ctx =>
            {
                var values = ctx.Quality!.Values("quality",
                    ("item", item.Id), ("order", order.Id), ("reportDate", Iso(date)), ("kind", ctx.Quality.Opt("quality", kind)),
                    ("cause", ctx.Quality.Opt("quality", cause)), ("severity", ctx.Quality.Opt("quality", severity)),
                    ("status", ctx.Quality.Opt("quality", "open")));
                if (wo is not null) values[ctx.Quality.Key("quality.workOrder")] = JsonSerializer.SerializeToElement(wo.Id);
                return new CreateRecordRequest(ctx.Quality.Ids.ModuleKeys["quality"], values);
            });
            // 訂單後面還有推進步驟，重讀一次拿最新的 RowVersion（這一步也固定了時間軸的順序）
            plan.Refresh(order, createdAt, "admin", $"{label} 重讀訂單");

            if (status == "open") continue;
            var actions = Actions.OrderBy(_ => rnd.Next()).Take(rnd.Next(1, 3)).ToArray();
            var rate = Math.Round(0.5m + (decimal)rnd.NextDouble() * 11.5m, 1);
            var unit = Units[rnd.Next(Units.Length)];
            var handlingAt = plan.At(date.AddDays(1), createdAt);
            plan.Update(issue, handlingAt, Qa, $"{label} 處置中", (ctx, r) => new UpdateRecordRequest(r.Id,
                ctx.Quality!.Values("quality",
                    ("status", ctx.Quality.Opt("quality", "handling")), ("actions", ctx.Quality.Opts("quality", actions)),
                    ("defectRate", rate), ("responsibleUnit", unit)), r.RowVersion));
            if (status == "handling") continue;

            plan.Update(issue, plan.At(date.AddDays(5), handlingAt), Qa, $"{label} 結案", (ctx, r) => new UpdateRecordRequest(r.Id,
                ctx.Quality!.Values("quality", ("status", ctx.Quality.Opt("quality", "closed"))), r.RowVersion));
        }
    }

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
