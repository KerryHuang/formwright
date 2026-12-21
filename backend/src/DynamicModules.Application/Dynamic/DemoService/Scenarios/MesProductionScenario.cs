using System.Globalization;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetPagedRecords;
using static DynamicModules.Application.Dynamic.DemoService.DemoText;

namespace DynamicModules.Application.Dynamic.DemoService.Scenarios;

/// <summary>
/// 「生產」的工序到完工：生管先建九道工序，再處理 10 張工令：有來源的接手訂單確認時自動建出的草稿工令（s2e-b2），補工序與計畫；
/// 另留備庫工令（生管建立）。之後發放、現場報工、生管完工。
/// 各種結局都有：完工、短交結案、進行中、逾期未完工、暫停（缺料）、已發放未開工、草稿、取消。出貨歸庫存（pb3 D-08），生產沒有出貨單。
/// 現場每道工序報工一次（良品數 = 工令數量），第二道工序（裁切）有不良品；其中一張有一筆報錯後沖銷再重報。
/// 全部走一般的建立、更新與沖銷指令，狀態機、檢查、事件與彙總照常生效；步驟一律晚於訂單的建立，且 At ≥ 今天的步驟會被丟掉。
/// </summary>
public sealed class MesProductionScenario : IDemoScenario
{
    public string Key => "mes-production";
    public int Seed => 20261109;

    internal const string Planner = "planner01";
    private const string Floor = "floor01";
    private const string StockManager = "ops01";

    /// <summary>工序主檔（代號、名稱、標準工時）。</summary>
    private static readonly (string No, string Name, decimal Hours)[] Processes =
    [
        ("OP-10", "備料", 0.5m), ("OP-20", "裁切", 1m), ("OP-30", "粗加工", 2m), ("OP-40", "精加工", 3m), ("OP-50", "熱處理", 4m),
        ("OP-60", "表面處理", 2.5m), ("OP-70", "組裝", 1.5m), ("OP-80", "成品檢驗", 0.5m), ("OP-90", "包裝", 0.5m)
    ];
    /// <summary>工令依序走的工序（<see cref="Processes"/> 的位置），和 <see cref="Stations"/> 對齊。</summary>
    private static readonly int[] Route = [0, 1, 2, 3, 5, 6];
    private static readonly string[] Stations = ["SAW-1", "LSR-1", "MILL-2", "CNC-3", "SUR-1", "ASM-1"];
    /// <summary>工令輪流生產的品號（共用主檔的自製成品）；品質異常沒填工令的也從這裡挑品項。</summary>
    internal static readonly string[] ItemNos = ["SH-01", "BS-02", "PN-03", "BP-04", "HS-05", "GR-06", "FL-07", "HP-08", "BR-09"];

    /// <summary>備庫工令張數（不選來源訂單明細）。</summary>
    private const int StockCount = 2;

    private enum End { Done, ShortClose, Running, Overdue, Hold, Released, Draft, Cancelled }

    private static readonly End[] Ends =
    [
        End.Done, End.Done, End.ShortClose, End.Done, End.Running, End.Overdue, End.Hold, End.Released, End.Cancelled, End.Draft
    ];

    public void Plan(DemoPlan plan)
    {
        var today = plan.Today;
        var rnd = plan.Random;
        DateTime After(DateTime t, int days = 1) => plan.At(DateOnly.FromDateTime(t).AddDays(days), t);

        // 有來源的工令選訂單明細（s2e-a）：取訂單劇本已出貨／已完成、有連到共用主檔自製成品明細列的訂單，較早的先開工；
        // 最後 StockCount 張（含取消、草稿）是備庫工令（不選來源明細、自選品項）。客戶開發轉出的訂單沒有記可挑的列，不取。
        var linked = plan.Records.GetValueOrDefault("order", [])
            .Where(o => o.Facts["status"] is "shipped" or "completed" && o.Facts.ContainsKey("confirmedAt")
                && o.Facts.GetValueOrDefault("pickRows") is List<(int Row, string ItemNo, int Qty)> { Count: > 0 })
            .OrderBy(o => o.Date).Take(Ends.Length - StockCount).ToList();
        var orders = linked.Cast<DemoRecord?>().Concat(Enumerable.Repeat<DemoRecord?>(null, Ends.Length - linked.Count)).ToList();
        DateTime StockCreatedAt(int i) => plan.At(today.AddDays(-30 + i));
        // 完工入庫（s2e §4.11）：庫存也開著時，發放時指定入庫倉（庫存情境的成品倉，以名稱認）；只開生產時沒有這個欄位
        var receiptWarehouse = plan.Records.GetValueOrDefault("inv-warehouse", [])
            .FirstOrDefault(w => (string?)w.Facts.GetValueOrDefault("name") == InventoryScenario.FinishedGoodsWarehouse);

        // 工序要早於第一張工令；時刻固定，不動亂數序列
        var processDay = linked.Select(o => DateOnly.FromDateTime((DateTime)o.Facts["confirmedAt"]!))
            .Append(DateOnly.FromDateTime(StockCreatedAt(0)).AddDays(-1)).Min();
        var processes = Processes.Select((p, i) => plan.Create("prod-process", processDay.ToDateTime(new TimeOnly(8, i)), Planner, $"工序 {p.Name} 建立",
            ctx => new CreateRecordRequest(ctx.Ids.ModuleKeys["process"],
                ctx.Values("process", ("no", p.No), ("name", p.Name), ("standardHours", p.Hours), ("active", true))))).ToList();

        for (var i = 0; i < Ends.Length; i++)
        {
            var n = i;
            var order = orders[i];
            var end = Ends[i];
            var pick = order is null ? default : ((List<(int Row, string ItemNo, int Qty)>)order.Facts["pickRows"]!)[0];
            var item = MasterScenario.ItemByNo(plan, order is null ? ItemNos[i % ItemNos.Length] : pick.ItemNo);
            var qty = rnd.Next(2, 13) * 10;
            if (order is not null) qty = Math.Min(qty, pick.Qty);
            var opCount = rnd.Next(4, 7);
            var label = $"工令第 {i + 1} 張";

            // 建立排在訂單實際確認之後、轉已出貨之前（挑選只收已確認的訂單）；備庫工令不看訂單
            var confirmedAt = order is null ? (DateTime?)null : (DateTime)order.Facts["confirmedAt"]!;
            var createdAt = confirmedAt is { } c ? plan.At(DateOnly.FromDateTime(c), c) : StockCreatedAt(i);
            rnd.Next(2);
            var start = DateOnly.FromDateTime(createdAt).AddDays(2);
            var due = end == End.Overdue ? today.AddDays(-4 - rnd.Next(10)) : DateOnly.FromDateTime(createdAt).AddDays(25 + rnd.Next(15));
            if (due <= start) due = start.AddDays(5);
            List<DetailRowInput> Ops(DemoContext ctx) => Enumerable.Range(0, opCount).Select(k => new DetailRowInput(null, ctx.Values("wo-op",
                ("seq", k + 1), ("process", processes[Route[k]].Id), ("workstation", Stations[k]), ("plannedHours", 2m + k),
                ("plannedStart", Iso(start.AddDays(k * 2))), ("plannedEnd", Iso(start.AddDays(k * 2 + 1)))), null)).ToList();
            // 有來源訂單：訂單確認時「訂單確認建工令」已建出草稿工令（s2e §4.10），生管接手它補工序與計畫後發放；備庫工令自己建
            var wo = order is null
                ? plan.Create("prod-workorder", createdAt, Planner, $"{label} 建立", ctx => new CreateRecordRequest(
                    ctx.Ids.ModuleKeys["workorder"], WorkorderValues(ctx, null, 0, item, qty, start, due, n, opCount),
                    Details: new() { [ctx.Ids.ModuleKeys["wo-op"]] = Ops(ctx) }))
                : plan.Adopt("prod-workorder", createdAt, Planner, $"{label} 接手訂單建出的工令", async (ctx, ct) =>
                {
                    var line = order.DetailRows[ctx.Sales!.Ids.ModuleKeys["order-line"]][pick.Row].Id;
                    if (await AutoWorkorderAsync(ctx, line, ct) is not { } found)
                        return ServiceResult.Conflict(MessageRef.Literal($"找不到訂單明細 {line} 自動建出的工令"));
                    var values = ctx.Values("workorder", ("qty", qty), ("plannedStart", Iso(start)), ("dueDate", Iso(due)),
                        ("priority", ctx.Opt("workorder", n % 4 == 1 ? "urgent" : "normal")), ("finalSeq", opCount));
                    return await ctx.Sender.Send(new UpdateRecordRequest(found.Id, values, found.RowVersion,
                        new() { [ctx.Ids.ModuleKeys["wo-op"]] = Ops(ctx) }), ct);
                });
            wo.Facts["order"] = order;
            wo.Facts["item"] = item;
            // 完工批號（s2g5）：第一張工令的成品在訂單確認、自動建出工令之前開批號控管（工令的批號控管欄位是建立當下從品項帶來的快照），
            // 完工入庫的批號沿用預設＝工令單號；之前的期初庫存算期初未分批
            if (i == 0 && order is not null && receiptWarehouse is not null && confirmedAt is { } confirmed)
            {
                plan.Refresh(item, confirmed.AddMinutes(-2), StockManager, $"{label} 成品 開批號控管前重讀");
                plan.Update(item, confirmed.AddMinutes(-1), StockManager, $"{label} 成品 開批號控管", (ctx, r) => new UpdateRecordRequest(r.Id,
                    ctx.Inventory!.Values("item/item", ("lotControlled", true)), r.RowVersion));
                wo.Facts["lotControlled"] = true;
            }
            if (end == End.Draft) continue;

            var at = After(createdAt);
            if (end == End.Cancelled)
            {
                plan.Update(wo, at, Planner, $"{label} 取消", Status("cancelled"));
                continue;
            }
            plan.Update(wo, at, Planner, $"{label} 發放", receiptWarehouse is null ? Status("released")
                : (ctx, r) => new UpdateRecordRequest(r.Id, ctx.Values("workorder",
                    ("status", ctx.Opt("workorder", "released")), ("receiptWarehouse", receiptWarehouse.Id)), r.RowVersion));
            // 發放步驟落在今天以後會被丟掉（工令停在草稿），品質異常只挑發放得了的
            wo.Facts["released"] = DateOnly.FromDateTime(at) < today;
            // 領退料示範（StockDocScenario）只挑進行中的工令
            wo.Facts["inProgress"] = DateOnly.FromDateTime(at) < today && end is End.Released or End.Running or End.Hold or End.Overdue;
            if (end == End.Released) continue;

            // 報工：每道工序一次；Hold 在第 2 道後暫停，Running／Overdue 只做到一半
            var reportOps = end switch
            {
                End.Hold => 2,
                End.Running => opCount / 2,
                End.Overdue => opCount - 1,
                _ => opCount
            };
            var good = qty;
            for (var k = 0; k < reportOps; k++)
            {
                var seq = k + 1;
                var isFinal = seq == opCount;
                var thisGood = isFinal && end == End.ShortClose ? qty * 8 / 10 : good;
                var defect = k == 1 ? 2 : 0;
                at = After(at, k == 0 ? 1 : 2);
                var date = DateOnly.FromDateTime(at);
                var process = processes[Route[k]];
                if (i == 0 && k == 2)
                {
                    // 報錯一筆再沖銷：此工序的累計良品仍然只算重報的那一筆
                    var wrong = plan.Create("prod-report", at, Floor, $"{label} 第 {seq} 道工序報錯", ctx => Report(ctx, wo, seq, process, date, qty - 5, 0));
                    at = After(at, 0);
                    plan.Reverse(wrong, at, Floor, $"{label} 沖銷報錯的報工");
                    at = After(at, 0);
                }
                plan.Create("prod-report", at, Floor, $"{label} 第 {seq} 道工序報工", ctx => Report(ctx, wo, seq, process, date, thisGood, defect));
            }
            if (end == End.Hold)
            {
                at = After(at);
                plan.Refresh(wo, at, Planner, $"{label} 暫停前重讀");
                at = After(at, 0);
                plan.Update(wo, at, Planner, $"{label} 暫停（缺料）", (ctx, r) => new UpdateRecordRequest(r.Id,
                    ctx.Values("workorder", ("status", ctx.Opt("workorder", "hold")), ("holdReason", ctx.Opt("workorder", "shortage"))), r.RowVersion));
                continue;
            }
            if (end is End.Running or End.Overdue) continue;

            // 完工：短交結案要同時勾選「短交結案」
            at = After(at);
            plan.Refresh(wo, at, Planner, $"{label} 完工前重讀");
            at = After(at, 0);
            var shortClose = end == End.ShortClose;
            plan.Update(wo, at, Planner, $"{label} 完工", (ctx, r) => new UpdateRecordRequest(r.Id,
                shortClose
                    ? ctx.Values("workorder", ("status", ctx.Opt("workorder", "done")), ("shortClose", true))
                    : ctx.Values("workorder", ("status", ctx.Opt("workorder", "done"))), r.RowVersion));
        }
        PlanAmendRelease(plan, processes, receiptWarehouse);
        PlanBoms(plan, processes);
    }

    /// <summary>
    /// 多層物料表與版本（s4p2，設計 §16）：桌面板 P1（實木板材 0.5 公斤、損耗 10%；塗料 0.2）、木作餐桌 V1（60 天前生效，桌面板＋桌腳兩道製程）、
    /// V2（15 天前生效，加固桌腳＋角鐵＋抽屜＋桌框、三道製程）；抽屜只有草稿 D1、桌框沒有物料表，餐桌展開會標出這兩種失敗標記。生管開兩張草稿工令：預計開工在 V2 生效前的那張帶 V1（V1 因此不能改回草稿，失敗分支），
    /// 3 天後開工的帶 V2 與它的三道製程（成功路徑）。把餐桌放進桌面板的物料表再生效會被擋（循環）可在畫面上試。時刻固定，不動亂數序列。
    /// </summary>
    private static void PlanBoms(DemoPlan plan, List<DemoRecord> processes)
    {
        if (!plan.Records.TryGetValue(MasterScenario.ItemModule, out var items)
            || items.FirstOrDefault(i => (string?)i.Facts.GetValueOrDefault("no") == MasterScenario.TableItemNo) is not { } table) return;
        DemoRecord Item(string no) => MasterScenario.ItemByNo(plan, no);
        var today = plan.Today;
        DateTime At(int day, int minute) => today.AddDays(day).ToDateTime(new TimeOnly(9, minute));
        var (cut, assemble, finish) = (processes[1], processes[6], processes[5]);

        DemoRecord Bom(int day, int minute, DemoRecord output, string version, int fromDay, (DemoRecord Item, decimal Qty, decimal Scrap)[] lines,
            (int Seq, DemoRecord Process, string Station, decimal Hours)[] ops, bool activate = true)
        {
            var bom = plan.Create("prod-bom", At(day, minute), Planner, $"物料表 {output.Facts["name"]} {version} 建立", ctx =>
            {
                var details = new Dictionary<string, List<DetailRowInput>>
                {
                    [ctx.Ids.ModuleKeys["bom-line"]] = lines.Select(l => new DetailRowInput(null,
                        ctx.Values("bom-line", ("item", l.Item.Id), ("qty", l.Qty), ("scrapPct", l.Scrap)), null)).ToList()
                };
                if (ops.Length > 0)
                    details[ctx.Ids.ModuleKeys["bom-op"]] = ops.Select(o => new DetailRowInput(null,
                        ctx.Values("bom-op", ("seq", o.Seq), ("process", o.Process.Id), ("workstation", o.Station), ("hours", o.Hours)), null)).ToList();
                return new CreateRecordRequest(ctx.Ids.ModuleKeys["bom"], ctx.Values("bom", ("item", output.Id), ("version", version),
                    ("effectiveFrom", Iso(today.AddDays(fromDay))), ("baseQty", 1m)), Details: details);
            });
            if (activate) plan.Update(bom, At(day, minute + 1), Planner, $"物料表 {output.Facts["name"]} {version} 生效", Status("bom", "active"));
            return bom;
        }

        var top = Item(MasterScenario.TopItemNo);
        Bom(-60, 0, top, "P1", -60, [(Item(MasterScenario.BoardItemNo), 0.5m, 10m), (Item(MasterScenario.PaintItemNo), 0.2m, 0m)], []);
        Bom(-60, 10, table, "V1", -60, [(top, 1m, 0m), (Item(MasterScenario.LegItemNo), 4m, 0m)],
            [(10, cut, "SAW-1", 0.4m), (20, assemble, "ASM-1", 1m)]);
        // 抽屜只有草稿（展開標「沒有生效版本」）、桌框沒有物料表（標「沒有物料表」）
        var drawer = Item(MasterScenario.DrawerItemNo);
        Bom(-25, 0, drawer, "D1", -25, [(Item(MasterScenario.BoardItemNo), 0.3m, 5m)], [], activate: false);
        Bom(-20, 0, table, "V2", -15, [(top, 1m, 0m), (Item(MasterScenario.StrongLegItemNo), 4m, 0m), (Item(MasterScenario.BracketItemNo), 4m, 0m),
                (drawer, 1m, 0m), (Item(MasterScenario.FrameItemNo), 1m, 0m)],
            [(10, cut, "SAW-1", 0.5m), (20, assemble, "ASM-1", 1m), (30, finish, "SUR-1", 0.2m)]);

        DemoRecord Workorder(int day, int startDay, decimal qty, string note) =>
            plan.Create("prod-workorder", At(day, 30), Planner, $"木作餐桌工令（{note}）建立", ctx => new CreateRecordRequest(ctx.Ids.ModuleKeys["workorder"],
                ctx.Values("workorder", ("item", table.Id), ("itemName", "木作餐桌"), ("qty", qty), ("plannedStart", Iso(today.AddDays(startDay))),
                    ("dueDate", Iso(today.AddDays(startDay + 10))), ("priority", ctx.Opt("workorder", "normal")))));
        Workorder(-18, -17, 5m, "帶 V1");
        Workorder(-2, 3, 10m, "帶 V2");
    }

    /// <summary>
    /// 訂單變更通知生管（s2f §6.3）：訂單劇本「變更兩次」那張第一個有自動工令的列，生管在兩次變更之間接手它的草稿工令並發放，列位置記回訂單的 releaseRow；
    /// 第 2 次變更加量再確認時工令已發放、不自動改，列入通知。時刻固定（2 天前 14 點），不動亂數序列。
    /// </summary>
    private static void PlanAmendRelease(DemoPlan plan, List<DemoRecord> processes, DemoRecord? receiptWarehouse)
    {
        if (plan.Records.GetValueOrDefault("order", []).FirstOrDefault(o => o.Facts.ContainsKey("amendRelease")) is not { } order) return;
        var at = plan.Today.AddDays(-2).ToDateTime(new TimeOnly(14, 0));
        var start = plan.Today.AddDays(2);
        const int opCount = 4;
        var wo = plan.Adopt("prod-workorder", at, Planner, "變更示範訂單的工令 接手", async (ctx, ct) =>
        {
            var lines = order.DetailRows[ctx.Sales!.Ids.ModuleKeys["order-line"]].Select(d => d.Id).ToList();
            DynamicRecordResponse? found = null;
            for (var k = 0; k < lines.Count && found is null; k++)
                if (await AutoWorkorderAsync(ctx, lines[k], ct) is { } wo) (found, order.Facts["releaseRow"]) = (wo, k);
            if (found is null) return ServiceResult.Conflict(MessageRef.Literal($"訂單 {order.Id} 沒有自動建出的工令"));
            var values = ctx.Values("workorder", ("plannedStart", Iso(start)), ("priority", ctx.Opt("workorder", "normal")), ("finalSeq", opCount));
            var ops = Enumerable.Range(0, opCount).Select(k => new DetailRowInput(null, ctx.Values("wo-op",
                ("seq", k + 1), ("process", processes[Route[k]].Id), ("workstation", Stations[k]), ("plannedHours", 2m + k),
                ("plannedStart", Iso(start.AddDays(k * 2))), ("plannedEnd", Iso(start.AddDays(k * 2 + 1)))), null)).ToList();
            return await ctx.Sender.Send(new UpdateRecordRequest(found.Id, values, found.RowVersion, new() { [ctx.Ids.ModuleKeys["wo-op"]] = ops }), ct);
        });
        wo.Facts["order"] = order;
        wo.Facts["amendNotice"] = true;
        plan.Update(wo, at.AddMinutes(10), Planner, "變更示範訂單的工令 發放", receiptWarehouse is null ? Status("released")
            : (ctx, r) => new UpdateRecordRequest(r.Id, ctx.Values("workorder",
                ("status", ctx.Opt("workorder", "released")), ("receiptWarehouse", receiptWarehouse.Id)), r.RowVersion));
    }

    /// <summary>訂單確認時由事件建出、來源訂單明細指向 line 的工令（未刪除）；找不到回 null。</summary>
    private static async Task<DynamicRecordResponse?> AutoWorkorderAsync(DemoContext ctx, long line, CancellationToken ct) =>
        (await AutoWorkordersAsync(ctx, [line], ct)).FirstOrDefault();

    private static async Task<List<DynamicRecordResponse>> AutoWorkordersAsync(DemoContext ctx, IReadOnlyCollection<long> lines, CancellationToken ct)
    {
        var key = ctx.Values("workorder", ("orderLine", lines.First())).Keys.Single();
        var ids = lines.Select(l => l.ToString(CultureInfo.InvariantCulture)).ToHashSet();
        var page = await ctx.Sender.Send(new GetPagedRecordsRequest(ctx.Ids.ModuleKeys["workorder"], 1, PagedRequest.MaxPagesSize, null, [], [], null), ct);
        if (!page.IsSuccess) return [];
        return ((PagedResponse<DynamicRecordResponse>)page.Data!).Items
            .Where(r => r.Values.TryGetValue(key, out var v) && v is { } e && ids.Contains(e.ToString().Trim('"'))).ToList();
    }

    /// <summary>
    /// 取消訂單前先取消它確認時自動建出的工令（追溯守衛：有未取消的下游工令時訂單不能取消，s2e §7.1 b2）。
    /// 生產沒開（沒有工令模組）時什麼都不做。
    /// </summary>
    internal static async Task<ServiceResult> CancelAutoWorkordersAsync(DemoContext ctx, DemoRecord order, CancellationToken ct)
    {
        if (!ctx.Ids.ModuleKeys.ContainsKey("workorder")) return ServiceResult.Success();
        var lines = order.DetailRows[ctx.Sales!.Ids.ModuleKeys["order-line"]].Select(r => r.Id).ToList();
        if (lines.Count == 0) return ServiceResult.Success();
        foreach (var wo in await AutoWorkordersAsync(ctx, lines, ct))
        {
            var res = await ctx.Sender.Send(new UpdateRecordRequest(wo.Id, ctx.Values("workorder", ("status", ctx.Opt("workorder", "cancelled"))), wo.RowVersion), ct);
            if (!res.IsSuccess) return res;
        }
        return ServiceResult.Success();
    }

    /// <summary>工令的建立值：有來源訂單時選它的明細列（來源訂單、品項由系統帶入，不送）；備庫工令自選品項。</summary>
    private static Dictionary<string, System.Text.Json.JsonElement?> WorkorderValues(DemoContext ctx, DemoRecord? order, int row, DemoRecord item,
        int qty, DateOnly start, DateOnly due, int n, int opCount)
    {
        var values = ctx.Values("workorder", ("itemNo", item.Facts["no"]), ("itemName", item.Facts["name"]), ("qty", qty),
            ("plannedStart", Iso(start)), ("dueDate", Iso(due)), ("priority", ctx.Opt("workorder", n % 4 == 1 ? "urgent" : "normal")),
            ("status", ctx.Opt("workorder", "draft")), ("finalSeq", opCount));
        foreach (var (key, value) in order is null
            ? ctx.Values("workorder", ("item", item.Id))
            : ctx.Values("workorder", ("orderLine", order.DetailRows[ctx.Sales!.Ids.ModuleKeys["order-line"]][row].Id)))
            values[key] = value;
        return values;
    }

    private static CreateRecordRequest Report(DemoContext ctx, DemoRecord wo, int seq, DemoRecord process, DateOnly date, int good, int defect) =>
        new(ctx.Ids.ModuleKeys["report"], defect > 0
            ? ctx.Values("report", ("workOrder", wo.Id), ("opSeq", seq), ("process", process.Id), ("reportDate", Iso(date)),
                ("worker", Floor), ("goodQty", good), ("defectQty", defect), ("defectReason", ctx.Opt("report", "appearance")))
            : ctx.Values("report", ("workOrder", wo.Id), ("opSeq", seq), ("process", process.Id), ("reportDate", Iso(date)),
                ("worker", Floor), ("goodQty", good), ("defectQty", 0)));

    private static Func<DemoContext, DemoRecord, UpdateRecordRequest> Status(string code) => Status("workorder", code);

    private static Func<DemoContext, DemoRecord, UpdateRecordRequest> Status(string module, string code) =>
        (ctx, r) => new UpdateRecordRequest(r.Id, ctx.Values(module, ("status", ctx.Opt(module, code))), r.RowVersion);
}
