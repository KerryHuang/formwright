using System.Text.Json;
using DynamicModules.Application.Dynamic.ConversionService.Commands.ConvertRecord;
using DynamicModules.Application.Dynamic.ConversionService.Data;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.TaskService;
using DynamicModules.Application.Common;
using static DynamicModules.Application.Dynamic.DemoService.DemoText;

namespace DynamicModules.Application.Dynamic.DemoService.Scenarios;

/// <summary>
/// 「客戶開發」應用程式的虛構資料：10 家客戶的產業（客戶、聯絡人與品項本身由 <see cref="MasterScenario"/> 建在共用主檔，報價明細取用其中的成品）、
/// 12 筆潛在客戶（含 2 筆已轉客戶與商機）、
/// 12 筆商機（六個階段都有）、18 筆活動，以及建在「銷售」的 10 張報價單（草稿、待核准、已退回、已核准；兩張由商機轉出）與 4 張由報價轉出的訂單
/// （另有示範分支：兩筆商機、一張聯絡人換公司的已核准報價單，見 PlanShowcase）
/// （有一張報價單只轉了一部分，一張分兩次轉完；轉出的訂單是草稿，由業務確認，生產劇本拿它們開工令）。
/// 全部走一般的建立、更新、轉換指令，權限、狀態機、帶值照常生效，
/// 步驟由 sales01、sales02 執行，核准與取消由 manager01 執行。人名、公司、電話、Email 全是虛構（Email 一律 example.com）。
/// </summary>
public sealed class CrmScenario : IDemoScenario
{
    public string Key => "crm";
    public int Seed => 20261107;

    /// <summary>報價轉出的銷售訂單放在這個代號底下（生產劇本依它找訂單）。</summary>
    public const string OrderCode = "sales-order";

    private const string Manager = "manager01";

    /// <summary>失敗的商機要填失敗原因（積木包規則：階段是「失敗」時必填）。</summary>
    public const string LostReason = "客戶預算延到明年度";
    private static readonly string[] Reps = ["sales01", "sales02"];

    /// <summary>報價明細輪流取用的成品品號。</summary>
    private static readonly string[] QuotedItems = ["P-2001", "P-2002", "P-2003", "P-2004", "P-2005", "P-2006", "P-2007", "FG-101"];

    private static readonly string[] Companies =
    [
        "晨曦機械", "遠見電子", "新航物流", "綠野食品", "恆展工業", "藍海貿易", "巨峰營造", "明日設計", "安泰五金", "雲端製造"
    ];

    private static readonly string[] Industries = ["manufacturing", "tech", "service", "retail", "manufacturing", "retail", "service", "tech", "retail", "manufacturing"];

    private static readonly string[] Surnames = ["林", "陳", "王", "張", "李", "黃", "吳", "劉", "蔡", "楊"];
    private static readonly string[] GivenNames = ["怡君", "家豪", "雅婷", "志明", "淑芬", "建宏", "佩珊", "俊傑", "美玲", "宗翰"];

    private static readonly string[] Stages = ["prospecting", "qualification", "proposal", "negotiation", "won"];

    public void Plan(DemoPlan plan)
    {
        var today = plan.Today;
        var rnd = plan.Random;
        DateTime After(DateTime t, int days = 1) => plan.At(DateOnly.FromDateTime(t).AddDays(days), t);
        string Rep(int i) => Reps[i % Reps.Length];

        // ---- 品項：共用主檔（MasterScenario 建立）----
        var products = QuotedItems.Select(no => MasterScenario.ItemByNo(plan, no)).ToList();

        // ---- 客戶：共用主檔往來對象（MasterScenario 建立，角色客戶或兩者），客戶開發補上自己的「產業」----
        var customers = MasterScenario.ForApp(plan, DemoCatalog.CrmAppId);
        for (var i = 0; i < customers.Count; i++)
        {
            var n = i;
            plan.Update(customers[i], plan.At(today.AddDays(-70 + i)), Rep(i), $"客戶 {Companies[i]} 設定產業", (ctx, r) =>
                new UpdateRecordRequest(r.Id, ctx.Crm!.Values(MasterScenario.PartnerSymbol,
                    ("industry", ctx.Crm.Opt(MasterScenario.PartnerSymbol, Industries[n]))), r.RowVersion));
        }

        // ---- 潛在客戶：4 新線索、3 已聯繫、3 已確認（其中 2 筆轉客戶與商機）、2 流失 ----
        string[] leadStates = ["new", "new", "new", "new", "contacted", "contacted", "contacted", "qualified", "qualified", "qualified", "lost", "lost"];
        var leadPath = new Dictionary<string, string[]>
        {
            ["new"] = [], ["contacted"] = ["contacted"], ["qualified"] = ["contacted", "qualified"], ["lost"] = ["contacted", "lost"]
        };
        string[] sources = ["web", "referral", "exhibition", "coldcall"];
        var newCustomers = new List<DemoRecord>();
        var leadOpportunities = new List<DemoRecord>();
        for (var i = 0; i < leadStates.Length; i++)
        {
            var n = i;
            var created = plan.At(today.AddDays(-50 + i * 2));
            var lead = plan.Create("crm-lead", created, Rep(i), $"潛在客戶 {i + 1} 建立", ctx => Create(ctx, "lead",
                ("name", $"{Surnames[(n + 3) % 10]}{GivenNames[(n + 5) % 10]}"), ("company", $"{Companies[n % 10]}分公司"),
                ("phone", $"0922-555-{200 + n * 11:000}"), ("email", $"lead{n + 1}@example.com"),
                ("source", ctx.Crm!.Opt("lead", sources[n % sources.Length])), ("status", ctx.Crm.Opt("lead", "new")), ("owner", Rep(n)),
                ("note", "展覽留下名片，後續追蹤")));
            var at = created;
            foreach (var next in leadPath[leadStates[i]])
            {
                at = After(at);
                var target = next;
                // 第 5 筆（第一筆已聯繫）的「已聯繫」由業務請 AI 代改，示範歷程的「經 AI」（#81）
                plan.Update(lead, at, Rep(i), $"潛在客戶 {i + 1} → {next}", (ctx, r) =>
                    new UpdateRecordRequest(r.Id, ctx.Crm!.Values("lead", ("status", ctx.Crm.Opt("lead", target))), r.RowVersion),
                    viaAi: i == 4 && target == "contacted");
            }
            if (leadStates[i] == "qualified" && newCustomers.Count < 2)
            {
                var convertAt = After(at);
                plan.Refresh(lead, convertAt, Rep(i), $"潛在客戶 {i + 1} 重讀");
                newCustomers.Add(plan.Convert(MasterScenario.PartnerModule, After(convertAt, 0), Rep(i), $"潛在客戶 {i + 1} 轉客戶", ctx =>
                    new ConvertRecordRequest(lead.Id, "crm-lead-to-customer", null, null, null)));
                leadOpportunities.Add(plan.Convert("crm-opportunity", After(convertAt, 0), Rep(i), $"潛在客戶 {i + 1} 轉商機", ctx =>
                    new ConvertRecordRequest(lead.Id, "crm-lead-to-opportunity", null, null, null)));
            }
        }

        // ---- 商機：六個階段都有。階段只能照狀態機一步步推。----
        // 最後兩組不是轉出來的：先 0..4 個階段的路徑，再補一筆失敗
        var opportunities = new List<DemoRecord>(leadOpportunities);
        (string Name, int Depth, bool Lost, int Amount)[] opportunitySpecs =
        [
            ("產線自動化升級案", 0, false, 480000), ("倉儲監控導入", 1, false, 250000), ("設備汰換專案", 1, false, 360000),
            ("工廠儀控整合", 2, false, 820000), ("維運服務續約", 2, false, 288000), ("包裝線改善案", 2, false, 540000),
            ("智慧電表佈建", 3, false, 690000), ("廠區能源管理", 3, false, 910000), ("控制器批量採購", 4, false, 430000),
            ("年度保養合約", 4, false, 192000), ("展示場設備案", 1, true, 150000)
        ];
        var opportunityCustomers = new Dictionary<DemoRecord, DemoRecord>();
        for (var i = 0; i < opportunitySpecs.Length; i++)
        {
            var spec = opportunitySpecs[i];
            var n = i;
            var customer = customers[i % customers.Count];
            var created = plan.At(today.AddDays(-45 + i * 2));
            var opp = plan.Create("crm-opportunity", created, Rep(i), $"商機 {spec.Name} 建立", ctx => Create(ctx, "opportunity",
                ("name", spec.Name), ("customer", customer.Id), ("stage", ctx.Crm!.Opt("opportunity", "prospecting")),
                ("amount", (decimal)spec.Amount), ("closeDate", Iso(today.AddDays(10 + n * 5))), ("owner", Rep(n))));
            opportunities.Add(opp);
            opportunityCustomers[opp] = customer;
            var at = created;
            for (var depth = 1; depth <= spec.Depth; depth++)
            {
                at = After(at);
                var stage = Stages[depth];
                plan.Update(opp, at, Rep(i), $"商機 {spec.Name} → {stage}", (ctx, r) =>
                    new UpdateRecordRequest(r.Id, ctx.Crm!.Values("opportunity", ("stage", ctx.Crm.Opt("opportunity", stage))), r.RowVersion));
            }
            if (spec.Lost)
            {
                at = After(at);
                plan.Update(opp, at, Rep(i), $"商機 {spec.Name} → lost", (ctx, r) =>
                    new UpdateRecordRequest(r.Id, ctx.Crm!.Values("opportunity", ("stage", ctx.Crm.Opt("opportunity", "lost")),
                        ("lostReason", LostReason)), r.RowVersion));
            }
        }

        // ---- 互動紀錄 ----
        string[] kinds = ["call", "visit", "email", "meeting"];
        for (var i = 0; i < 18; i++)
        {
            var n = i;
            var date = today.AddDays(-rnd.Next(2, 40));
            var customer = customers[i % customers.Count];
            plan.Create("crm-activity", plan.At(date), Rep(i), $"互動紀錄 {i + 1} 建立", ctx => Create(ctx, "activity",
                ("subject", n % 2 == 0 ? "確認需求與預算" : "回覆規格問題"), ("kind", ctx.Crm!.Opt("activity", kinds[n % kinds.Length])),
                ("date", Iso(date)), ("customer", customer.Id), ("owner", Rep(n))));
        }

        // ---- 行銷活動：建立時由規則「行銷活動派工」產生任務（任務管理設計 §10）----
        var expoStart = today.AddDays(88);
        // 「地點」不填：產生器最後以客戶身分刪掉這個欄位，示範升級預覽的「客戶已刪除」（有資料的欄位不能刪，套件更新設計 §11.1）
        var expo = plan.Create("crm-campaign", plan.At(today.AddDays(-3)), "sales01", "行銷活動 春季工具機展 建立", ctx => Create(ctx, "campaign",
            ("name", "春季工具機展"), ("kind", ctx.Crm!.Opt("campaign", "exhibition")), ("startDate", Iso(expoStart)),
            ("endDate", Iso(expoStart.AddDays(2))), ("status", ctx.Crm.Opt("campaign", "confirmed")),
            ("planOwner", "sales01"), ("setupOwner", "sales02"), ("feedbackOwner", "sales03"),
            ("note", "攤位兩格，展示產線自動化方案")));
        plan.Create("crm-campaign", plan.At(today.AddDays(-2)), "sales02", "行銷活動 智慧製造研討會 建立", ctx => Create(ctx, "campaign",
            ("name", "智慧製造研討會"), ("kind", ctx.Crm!.Opt("campaign", "seminar")), ("startDate", Iso(today.AddDays(60))),
            ("endDate", Iso(today.AddDays(60))), ("status", ctx.Crm.Opt("campaign", "planning")),
            ("planOwner", "sales02"), ("feedbackOwner", "sales03")));
        var setupCommentAt = plan.At(today.AddDays(-2));
        plan.Run(setupCommentAt, "sales02", "展場佈置 留言", (ctx, ct) => Comment(ctx, expo, "展場佈置", "@{sales01} 攤位尺寸要再確認", ct));
        var feedbackCommentAt = plan.At(today.AddDays(-1));
        plan.Run(feedbackCommentAt, "sales03", "活動回饋 留言", (ctx, ct) => Comment(ctx, expo, "活動回饋", "@{sales02} 回饋表單我先擬", ct));
        // 開始日（甘特圖，看板設計 §11.5.4、G62）：規則任務沒有開始日，由各自的負責人在任務詳細補上（GT-T23：PATCH 改開始日不設覆寫旗標）。
        // 時間接在留言後一分鐘，不多抽亂數，其他 Demo 資料的時間不受影響。
        plan.Run(setupCommentAt.AddMinutes(1), "sales02", "展場佈置 排開始日", (ctx, ct) => SetStartDate(ctx, expo, "展場佈置", expoStart.AddDays(-5), ct));
        plan.Run(feedbackCommentAt.AddMinutes(1), "sales03", "活動回饋 排開始日", (ctx, ct) => SetStartDate(ctx, expo, "活動回饋", expoStart.AddDays(3), ct));

        // ---- 子任務（看板設計 §10）：「規劃活動內容」底下四個子任務，讓進度「1／3」與「另有 1 個已取消」、父任務自動進行中都看得到 ----
        // 全部由 sales01（父任務的負責人）新增與處理，不產生指派通知；父任務還是待辦，第一個子任務開工時才由連動改成進行中。
        var subtaskAt = plan.At(today.AddDays(-2));
        var subtaskIds = new List<long>();
        // 子任務都有開始日，甘特圖上看得到四條長條與父任務的子任務跨度（已取消的不算進跨度）
        (string Title, int StartDays, int DueDays)[] subtasks = [("確認展位與預算", -2, 7), ("整理邀請客戶名單", 3, 14), ("準備展示樣品清單", 10, 21), ("訂購展示傳單", 14, 21)];
        plan.Run(subtaskAt, "sales01", "行銷活動 春季工具機展 加子任務", async (ctx, ct) =>
        {
            var parent = await FindTask(ctx, expo, "規劃活動內容", ct);
            if (parent.Failed is not null) return parent.Failed;
            var started = await ctx.Sender.Send(new UpdateTaskRequest(parent.Task!.Id, JsonSerializer.SerializeToElement(new { startDate = Iso(today.AddDays(-2)) })), ct);
            if (!started.IsSuccess) return started;
            foreach (var (title, startDays, dueDays) in subtasks)
            {
                var r = await ctx.Sender.Send(new CreateSubtaskRequest(parent.Task!.Id, new TaskInput(title, null, "sales01", today.AddDays(dueDays), today.AddDays(startDays))), ct);
                if (!r.IsCreated) return r;
                subtaskIds.Add(((TaskDetailResponse)r.Data!).Id);
            }
            return ServiceResult.Success();
        });
        var doneAt = plan.At(today.AddDays(-1), subtaskAt);
        plan.Run(doneAt, "sales01", "子任務 確認展位與預算 開工", (ctx, ct) => SetSubtaskStatus(ctx, subtaskIds, 0, "inProgress", ct));
        plan.Run(doneAt.AddMinutes(5), "sales01", "子任務 確認展位與預算 完成", (ctx, ct) => SetSubtaskStatus(ctx, subtaskIds, 0, "done", ct));
        plan.Run(doneAt.AddMinutes(10), "sales01", "子任務 整理邀請客戶名單 進行中", (ctx, ct) => SetSubtaskStatus(ctx, subtaskIds, 1, "inProgress", ct));
        plan.Run(doneAt.AddMinutes(15), "sales01", "子任務 訂購展示傳單 取消", (ctx, ct) => SetSubtaskStatus(ctx, subtaskIds, 3, "cancelled", ct));

        // ---- 報價單 ----
        // Status: draft | pending | rejected | approved；Orders：每張報價單轉出的訂單（每張訂單列出各明細列要轉的數量，0 表示不轉）
        var quoteSpecs = new (string Status, int[][] Orders, string? OrderEnd)[]
        {
            ("approved", [[6, 2], [4, 0]], "completed"), // 0：分兩次轉完，第一張已完成、第二張出貨中
            ("approved", [[5, 0]], "shipped"),           // 1：只轉了一部分
            ("approved", [], null),                      // 2：核准未轉
            ("approved", [[10, 3]], "cancelled"),        // 3：一次轉完後訂單取消
            ("approved", [], null),                      // 4：核准未轉
            ("pending", [], null), ("pending", [], null),
            ("rejected", [], null),
            ("draft", [], null), ("draft", [], null)
        };
        var quoteLineCounts = new[] { 2, 2, 3, 2, 2, 2, 3, 2, 2, 2 };

        var quotes = new List<DemoRecord>();
        for (var i = 0; i < quoteSpecs.Length; i++)
        {
            var (status, orders, orderEnd) = quoteSpecs[i];
            var n = i;
            var customer = customers[(i + 2) % customers.Count];
            var created = plan.At(today.AddDays(-34 + i * 2));
            // 由商機轉出的兩張，客戶是商機的客戶
            DemoRecord? source = i is 3 or 4 ? opportunities[i == 3 ? 3 + leadOpportunities.Count : 6 + leadOpportunities.Count] : null;
            // 業務的報價、訂單範圍是「本人」、依客戶負責人（hr1b，HRM 設計 §8.5）：由客戶的負責人經手
            var rep = MasterScenario.OwnerOf(source is null ? customer : opportunityCustomers[source]);
            var lineQty = new[] { 10, 5, 4 };
            var picks = Enumerable.Range(0, quoteLineCounts[i]).Select(k => (i + k * 3) % QuotedItems.Length).ToArray();

            DemoRecord quote;
            var t = created;
            if (i is 3 or 4)
            {
                // 兩張報價單由商機轉出（提案、議價階段），再補明細。每一步的時間都接在前一步之後
                t = After(t, 0);
                plan.Refresh(source!, t, rep, $"商機重讀 {i}");
                t = After(t, 0);
                quote = plan.Convert("sales-quote", t, rep, $"商機轉報價單 {i + 1}", ctx =>
                    new ConvertRecordRequest(source!.Id, "sales-opportunity-to-quote", null, null, null));
                t = After(t, 0);
                plan.Refresh(quote, t, rep, $"報價單 {i + 1} 重讀");
                t = After(t, 0);
                plan.Update(quote, t, rep, $"報價單 {i + 1} 加明細", (ctx, r) => new UpdateRecordRequest(r.Id, [], r.RowVersion,
                    Lines(ctx, picks, lineQty, products)));
            }
            else
            {
                // 一部分報價單填聯絡人（本單客戶的人；轉訂單時一起帶過去），其餘留白
                var contact = n % 3 == 2 ? null : plan.Records.GetValueOrDefault(MasterScenario.ContactModule, [])
                    .LastOrDefault(c => ReferenceEquals(c.Facts.GetValueOrDefault("partner"), customer));
                quote = plan.Create("sales-quote", created, rep, $"報價單 {i + 1} 建立", ctx =>
                {
                    var values = ctx.Sales!.Values("quote",
                        ("customer", customer.Id), ("contact", contact?.Id), ("quoteDate", Iso(DateOnly.FromDateTime(created))),
                        ("validUntil", Iso(DateOnly.FromDateTime(created).AddDays(30))), ("owner", rep),
                        ("remark", n % 2 == 0 ? "含運費，付款條件月結 30 天" : "交期 4 週"));
                    return new CreateRecordRequest(ctx.Sales.Ids.ModuleKeys["quote"], values, Details: Lines(ctx, picks, lineQty, products));
                });
            }
            quotes.Add(quote);
            if (status == "draft") continue;

            var at = After(t, 1);
            plan.Refresh(quote, at, rep, $"報價單 {i + 1} 重讀");
            at = After(at, 0);
            plan.Update(quote, at, rep, $"報價單 {i + 1} 送核准", Status("quote", "pending"));
            if (status == "pending") continue;

            at = After(at);
            plan.Update(quote, at, Manager, $"報價單 {i + 1} " + (status == "rejected" ? "退回" : "核准"), Status("quote", status == "rejected" ? "rejected" : "approved"));
            if (status == "rejected") continue;

            foreach (var lines in orders)
            {
                var lineQuantities = lines;
                at = After(at, 2);
                plan.Refresh(quote, at, rep, $"報價單 {i + 1} 轉單前重讀");
                at = After(at, 0);
                var order = plan.Convert(OrderCode, at, rep, $"報價單 {i + 1} 轉訂單", ctx =>
                {
                    var lineKey = ctx.Sales!.Ids.ModuleKeys["quote-line"];
                    var rows = quote.DetailRows[lineKey];
                    var take = lineQuantities.Select((q, k) => (q, k)).Where(x => x.q > 0 && x.k < rows.Count)
                        .Select(x => new ConvertLineInput(rows[x.k].Id, x.q)).ToList();
                    return new ConvertRecordRequest(quote.Id, "sales-quote-to-order", null, null, take);
                });
                order.Facts["customer"] = customer;
                order.Facts["status"] = "confirmed";
                // 轉出的訂單是草稿，由業務確認
                at = After(at);
                plan.Refresh(order, at, rep, "訂單重讀");
                at = After(at, 0);
                plan.Update(order, at, rep, $"報價單 {i + 1} 轉出的訂單確認", Status("order", "confirmed"));
                if (lines == orders[^1] && orderEnd is not null)
                {
                    var confirmedAt = at;
                    foreach (var step in OrderPath(orderEnd, rep))
                    {
                        var (target, who) = step;
                        at = After(at);
                        if (target == "shipped")
                        {
                            // s2e-b1：「已出貨」由系統依出貨量自動切換；出貨劇本（排在庫存之後）照這裡記的列轉出貨單過帳
                            var taken = lineQuantities.Select((q, k) => (q, k)).Where(x => x.q > 0).Select(x => x.q).ToList();
                            order.Facts["shipRows"] = taken.Select((q, row) => (row, q)).ToList();
                            order.Facts["shipAfter"] = confirmedAt;
                            order.Facts["owner"] = rep;
                            continue;
                        }
                        // 生產開著時確認會自動建工令（s2e-b2）：取消訂單前先由生管取消它們（同一時刻、排在重讀之前）
                        if (target == "cancelled")
                            plan.Run(at, MesProductionScenario.Planner, "訂單取消前先取消自動建出的工令",
                                (ctx, ct) => MesProductionScenario.CancelAutoWorkordersAsync(ctx, order, ct));
                        plan.Refresh(order, at, who, "訂單重讀");
                        at = After(at, 0);
                        // 銷售訂單取消要填取消原因（規則：狀態是已取消時必填）
                        plan.Update(order, at, who, $"訂單 → {target}", target == "cancelled"
                            ? (ctx, r) => new UpdateRecordRequest(r.Id, ctx.Sales!.Values("order",
                                ("status", ctx.Sales.Opt("order", "cancelled")), ("cancelReason", "客戶改採其他方案，訂單取消")), r.RowVersion)
                            : Status("order", target));
                    }
                    order.Facts["status"] = orderEnd;
                }
            }
        }

        PlanShowcase(plan, customers);
    }

    /// <summary>
    /// 示範分支（pb2 設計 D-19），留給走查操作、不在劇本裡轉換：兩筆 sales01 的商機（一筆在提案報價可轉報價、一筆在需求確認不能轉），
    /// 以及一張已核准、聯絡人之後換了公司的報價單。排在情境最後，前面資料的亂數序列不受影響。
    /// </summary>
    private static void PlanShowcase(DemoPlan plan, IReadOnlyList<DemoRecord> customers)
    {
        var today = plan.Today;
        const string rep = "sales01";
        var customer = customers.Single(c => (string)c.Facts["name"]! == MasterScenario.ShowcaseCompany);
        var newCompany = customers.Single(c => (string)c.Facts["name"]! == MasterScenario.ShowcaseNewCompany);
        DateTime After(DateTime t, int days = 1) => plan.At(DateOnly.FromDateTime(t).AddDays(days), t);

        (string Name, DemoRecord Customer, string[] Path, int Amount)[] opportunities =
        [
            ($"{MasterScenario.ShowcaseCompany} 產線擴充", customer, ["qualification", "proposal"], 760000),
            ($"{MasterScenario.ShowcaseNewCompany} 試產評估", newCompany, ["qualification"], 180000)
        ];
        foreach (var (name, company, path, amount) in opportunities)
        {
            var at = plan.At(today.AddDays(-6));
            var opp = plan.Create("crm-opportunity", at, rep, $"商機 {name} 建立", ctx => Create(ctx, "opportunity",
                ("name", name), ("customer", company.Id), ("stage", ctx.Crm!.Opt("opportunity", "prospecting")),
                ("amount", (decimal)amount), ("closeDate", Iso(today.AddDays(30))), ("owner", rep)));
            foreach (var stage in path)
            {
                at = After(at);
                plan.Update(opp, at, rep, $"商機 {name} → {stage}", (ctx, r) =>
                    new UpdateRecordRequest(r.Id, ctx.Crm!.Values("opportunity", ("stage", ctx.Crm.Opt("opportunity", stage))), r.RowVersion));
            }
        }

        var contact = plan.Records.GetValueOrDefault(MasterScenario.ShowcaseContactModule, [])
            .SingleOrDefault(c => (string)c.Facts["name"]! == MasterScenario.ShowcaseMover);
        if (contact is null) return;
        var item = MasterScenario.ItemByNo(plan, MasterScenario.ShowcaseItemNo);
        var created = plan.At(today.AddDays(-6));
        var quote = plan.Create("sales-quote", created, rep, "示範報價單（聯絡人之後換公司）建立", ctx => new CreateRecordRequest(
            ctx.Sales!.Ids.ModuleKeys["quote"],
            ctx.Sales.Values("quote", ("customer", customer.Id), ("contact", contact.Id), ("quoteDate", Iso(DateOnly.FromDateTime(created))),
                ("validUntil", Iso(DateOnly.FromDateTime(created).AddDays(30))), ("owner", rep), ("remark", "六角螺絲試用一盒")),
            Details: new Dictionary<string, List<DetailRowInput>>
            {
                [ctx.Sales.Ids.ModuleKeys["quote-line"]] =
                    [new DetailRowInput(null, ctx.Sales.Values("quote-line", ("item", item.Id), ("qty", 1m)), null)]
            }));
        var t = After(created);
        plan.Refresh(quote, t, rep, "示範報價單重讀");
        t = After(t, 0);
        plan.Update(quote, t, rep, "示範報價單送核准", Status("quote", "pending"));
        t = After(t);
        plan.Update(quote, t, Manager, "示範報價單核准", Status("quote", "approved"));

        t = After(t);
        plan.Update(contact, t, rep, $"聯絡人 {MasterScenario.ShowcaseMover} 換公司", (ctx, r) =>
        {
            var m = ctx.Masters!;
            var employment = m.Ids.ModuleKeys[MasterScenario.EmploymentSymbol];
            var (id, rowVersion) = r.DetailRows[employment][0];
            return new UpdateRecordRequest(r.Id, m.Values(MasterScenario.ContactSymbol, ("partner", newCompany.Id)), r.RowVersion,
                new Dictionary<string, List<DetailRowInput>>
                {
                    [employment] =
                    [
                        new DetailRowInput(id, m.Values(MasterScenario.EmploymentSymbol, ("endDate", Iso(today.AddDays(-4)))), rowVersion),
                        new DetailRowInput(null, m.Values(MasterScenario.EmploymentSymbol,
                            ("partner", newCompany.Id), ("title", "採購經理"), ("startDate", Iso(today.AddDays(-3)))), null)
                    ]
                });
        });
    }

    /// <summary>訂單狀態路徑：已確認 → 已出貨 → 已完成（訂單的負責業務推進），或已確認 → 已取消（取消只有主管能做）。</summary>
    private static IEnumerable<(string Status, string User)> OrderPath(string end, string rep) => end switch
    {
        "shipped" => [("shipped", rep)],
        "completed" => [("shipped", rep), ("completed", rep)],
        "cancelled" => [("cancelled", Manager)],
        _ => []
    };

    private static Dictionary<string, List<DetailRowInput>> Lines(DemoContext ctx, int[] picks, int[] quantities, List<DemoRecord> products) =>
        new()
        {
            [ctx.Sales!.Ids.ModuleKeys["quote-line"]] = picks.Select((p, k) => new DetailRowInput(null, ctx.Sales.Values("quote-line",
                ("item", products[p].Id), ("qty", (decimal)quantities[k % quantities.Length])), null)).ToList()
        };

    /// <summary>在記錄上標題為 taskTitle 的任務留言（Demo 一律解析成 zh-TW，標題就能認出是規則的哪一筆任務）。</summary>
    private static async Task<ServiceResult> Comment(DemoContext ctx, DemoRecord record, string taskTitle, string body, CancellationToken ct)
    {
        var listed = await ctx.Sender.Send(new GetRecordTasksRequest(record.Id), ct);
        if (!listed.IsSuccess) return listed;
        var task = ((RecordTasksResponse)listed.Data!).Items.FirstOrDefault(t => t.Title == taskTitle);
        if (task is null) return ServiceResult.Invalid(new Dictionary<string, string[]> { ["task"] = [$"記錄上沒有任務「{taskTitle}」"] });
        return await ctx.Sender.Send(new AddTaskCommentRequest(task.Id, body, []), ct);
    }

    /// <summary>在記錄上標題為 taskTitle 的頂層任務（記錄頁只列頂層）。</summary>
    private static async Task<(TaskSummaryResponse? Task, ServiceResult? Failed)> FindTask(DemoContext ctx, DemoRecord record, string taskTitle, CancellationToken ct)
    {
        var listed = await ctx.Sender.Send(new GetRecordTasksRequest(record.Id), ct);
        if (!listed.IsSuccess) return (null, listed);
        var task = ((RecordTasksResponse)listed.Data!).Items.FirstOrDefault(t => t.Title == taskTitle);
        return task is null
            ? (null, ServiceResult.Invalid(new Dictionary<string, string[]> { ["task"] = [$"記錄上沒有任務「{taskTitle}」"] }))
            : (task, null);
    }

    /// <summary>補上記錄上頂層任務的開始日（走任務詳細的 PATCH，同使用者自己改）。</summary>
    private static async Task<ServiceResult> SetStartDate(DemoContext ctx, DemoRecord record, string taskTitle, DateOnly startDate, CancellationToken ct)
    {
        var found = await FindTask(ctx, record, taskTitle, ct);
        if (found.Failed is not null) return found.Failed;
        return await ctx.Sender.Send(new UpdateTaskRequest(found.Task!.Id, JsonSerializer.SerializeToElement(new { startDate = Iso(startDate) })), ct);
    }

    private static Task<ServiceResult> SetSubtaskStatus(DemoContext ctx, List<long> ids, int index, string status, CancellationToken ct) =>
        ids.Count > index
            ? ctx.Sender.Send(new UpdateTaskRequest(ids[index], JsonSerializer.SerializeToElement(new { status })), ct)
            : Task.FromResult(ServiceResult.Invalid(new Dictionary<string, string[]> { ["task"] = [$"還沒有第 {index + 1} 個子任務"] }));

    private static CreateRecordRequest Create(DemoContext ctx, string module, params (string Code, object? Value)[] items) =>
        new(ctx.Crm!.Ids.ModuleKeys[module], ctx.Crm.Values(module, items));

    private static Func<DemoContext, DemoRecord, UpdateRecordRequest> Status(string module, string code) =>
        (ctx, r) => new UpdateRecordRequest(r.Id, ctx.Sales!.Values(module, ("status", ctx.Sales.Opt(module, code))), r.RowVersion);
}
