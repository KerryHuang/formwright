using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;

namespace DynamicModules.Application.Dynamic.DemoService.Scenarios;

/// <summary>
/// 故障報修 50 筆（今天前 1–90 天均勻分布）：floor01、floor02 輪流提報，第 10、20…50 筆由 maint01 提報；
/// maint01 處理，建立者結案。文中「第 n 筆」從 1 起算。
/// </summary>
public sealed class RepairScenario : IDemoScenario
{
    public const int Count = 50;

    public string Key => "repair";
    public int Seed => 20261102;

    private const string Maint = "maint01";

    /// <summary>relatedRepair 指向同設備較早一筆的報修（第 n 筆）。</summary>
    private static readonly int[] Related = [7, 23, 41];

    private static readonly string[] Categories = ["leak", "crack", "wear", "stuck"];

    private static readonly Dictionary<string, string[]> Descriptions = new()
    {
        ["leak"] = ["油壓管接頭滲油", "冷卻液管路滲漏，地面有積液"],
        ["crack"] = ["防護罩出現細裂紋", "夾治具座周圍龜裂"],
        ["wear"] = ["主軸磨耗，加工面粗糙度變差", "導軌磨耗，運轉有異音"],
        ["stuck"] = ["送料機構卡料停機", "夾頭卡住無法鬆開"],
        ["other"] = ["溫控器顯示異常", "定位感測器鬆脫"]
    };

    private static readonly string[] OtherNotes = ["周邊設備連動異常", "外部廠商反映", "原因待查"];

    private static readonly string[] Resolutions =
        ["更換密封圈並試車確認", "研磨修補後試車正常", "更換軸承與彈簧", "清理管路並更換接頭", "調整導軌間隙後試車正常"];

    /// <summary>報修在設備保養積木包，模組代號與欄位都用它的對照。</summary>
    private static DemoContext M(DemoContext ctx) => ctx.Maintenance!;

    public void Plan(DemoPlan plan)
    {
        var today = plan.Today;
        var rnd = plan.Random;
        if (!plan.Records.TryGetValue("equipment", out var equipment) || equipment.Count == 0)
            throw new InvalidOperationException("設備保養情境必須排在報修之前：報修要挑的設備資料還沒有規劃");
        var planned = new List<(int N, string Creator, DemoRecord Equipment, DemoRecord Record)>();
        var toggle = false;

        for (var n = 1; n <= Count; n++)
        {
            var date = today.AddDays(-(90 - (int)Math.Round((n - 1) * 89.0 / (Count - 1))));
            var days = today.DayNumber - date.DayNumber;
            var creator = n % 10 == 0 ? Maint : n % 2 == 1 ? "floor01" : "floor02";
            var machine = equipment[rnd.Next(equipment.Count)];
            DemoRecord? related = null;
            if (Related.Contains(n))
            {
                // 建立者看得到的較早一筆（現場人員的範圍不含 maint01 建的），設備改成同一台
                var candidates = planned.Where(p => p.Creator != Maint).ToList();
                var target = candidates[rnd.Next(candidates.Count)];
                related = target.Record;
                machine = target.Equipment;
            }
            var category = rnd.NextDouble() < 0.1 ? "other" : Categories[rnd.Next(Categories.Length)];
            var otherNote = category == "other" ? OtherNotes[rnd.Next(OtherNotes.Length)] : null;
            var urgent = rnd.NextDouble() < 0.2;
            var occurredAt = $"{Iso(date)}T07:{rnd.Next(60):00}:00+08:00";
            var description = Descriptions[category][rnd.Next(Descriptions[category].Length)];
            var status = days switch
            {
                > 14 => "closed",
                >= 5 => (toggle = !toggle) ? "verify" : "working",
                _ => "pending"
            };
            var label = $"報修第 {n} 筆";

            var createdAt = plan.At(date);
            var record = plan.Create("repair", createdAt, creator, $"{label} 提報", ctx =>
            {
                var values = M(ctx).Values("repair",
                    ("equipment", machine.Id), ("requester", creator), ("reportDate", Iso(date)), ("occurredAt", occurredAt),
                    ("urgent", urgent), ("category", M(ctx).Opt("repair", category)),
                    ("status", M(ctx).Opt("repair", "pending")), ("description", description));
                if (otherNote is not null) values[M(ctx).Key("repair.otherNote")] = Json(otherNote);
                if (related is not null) values[M(ctx).Key("repair.relatedRepair")] = Json(related.Id);
                return new CreateRecordRequest(M(ctx).Ids.ModuleKeys["repair"], values);
            });
            record.Facts["status"] = status;
            planned.Add((n, creator, machine, record));

            if (status == "pending") continue;
            var workingAt = plan.At(date.AddDays(rnd.Next(2)), createdAt);
            plan.Update(record, workingAt, Maint, $"{label} 處理中", (ctx, r) => new UpdateRecordRequest(r.Id,
                M(ctx).Values("repair", ("status", M(ctx).Opt("repair", "working")), ("handler", Maint)), r.RowVersion));
            if (status == "working") continue;

            var resolution = Resolutions[rnd.Next(Resolutions.Length)];
            var finish = date.AddDays(rnd.Next(1, 6));
            if (finish >= today) finish = today.AddDays(-1);
            var downtime = Math.Round(0.5m + (decimal)rnd.NextDouble() * 15.5m, 1);
            var verifyAt = plan.At(date.AddDays(2), workingAt);
            plan.Update(record, verifyAt, Maint, $"{label} 待驗收", (ctx, r) => new UpdateRecordRequest(r.Id,
                M(ctx).Values("repair", ("status", M(ctx).Opt("repair", "verify")), ("resolution", resolution),
                    ("finishDate", Iso(finish)), ("downtime", downtime)), r.RowVersion));
            if (status == "verify") continue;

            plan.Update(record, plan.At(date.AddDays(3), verifyAt), creator, $"{label} 結案", (ctx, r) => new UpdateRecordRequest(r.Id,
                M(ctx).Values("repair", ("status", M(ctx).Opt("repair", "closed"))), r.RowVersion));
        }
    }

    private static JsonElement? Json(object value) => JsonSerializer.SerializeToElement(value);

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
