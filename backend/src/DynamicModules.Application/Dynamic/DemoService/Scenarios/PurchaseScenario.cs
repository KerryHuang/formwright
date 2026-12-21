using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.ApprovalService;
using DynamicModules.Application.Dynamic.ConversionService.Commands.ConvertRecord;
using DynamicModules.Application.Dynamic.ConversionService.Data;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Domain.Approvals;
using DynamicModules.Domain.ValueObjects;
using static DynamicModules.Application.Dynamic.DemoService.DemoText;

namespace DynamicModules.Application.Dynamic.DemoService.Scenarios;

/// <summary>
/// 「採購」應用程式的虛構資料（pb3 起採購單自成一個積木包）：9 張採購單由採購人員建立、送簽，依組織找主管同意（供應商、品項由 <see cref="MasterScenario"/> 建在共用主檔）。
/// 採購單的「草稿 → 已確認」由套件宣告成需簽核（金額門檻流程，簽核 a5c）：
/// 未稅小計 10,000 以上走一關（營運部主管 ops01）、100,000 以上再加第二關（總經理室主管 manager01）、不到門檻送出即確認（門檻比對未稅小計，不含 5% 稅）。
/// 9 張的狀態：3 張一關核准後到貨結案、2 張一關核准的已確認（其中一張部分到貨）、1 張小額直接確認、1 張大額兩關核准、
/// 1 張大額停在第二關（記錄仍是草稿，manager01 待簽）、1 張草稿（送簽後被 admin 終止）。
/// 到貨（轉進貨單、過帳、取消）與到貨後的結案在 <see cref="InventoryScenario"/>：它讀 <see cref="Pos"/> 與這裡建的記錄（<see cref="PoModule"/>），
/// 從每張的 <see cref="ReadyAtFact"/> 之後接著做；沒開庫存時已確認的採購單就停在已確認。
/// 其中 4 張帶新動作的歷程（簽核 a3g）：35 天前轉交、12 天前同意並加簽、18 天前由代理人同意（代理期間已過）、9 天前被終止。
/// 另外有一條「流程圖格式」範例流程（<see cref="GraphExampleKey"/>，含並行與匯合，見 <see cref="CreateGraphExample"/>）：85 天前建立時停用，上面 9 張照原本兩條金額門檻流程走完；
/// 昨天上午啟用（優先序 0，之後 10,000 以上的採購單都走它），啟用後再送 <see cref="GraphPos"/> 幾張，停在簽核中的看得到並行進度圖，另含退回與撤回。
/// 公司、人名全是虛構。
/// </summary>
public sealed class PurchaseScenario : IDemoScenario
{
    public string Key => "purchase";
    public int Seed => 20261110;

    /// <summary>採購單在 <see cref="DemoPlan.Records"/> 的鍵（依 <see cref="Pos"/> 的順序）。</summary>
    public const string PoModule = "pur-po";

    /// <summary>採購單記錄的 Facts 鍵：簽核走完（或直接確認）的時間，到貨從這之後開始；停在草稿或簽核中的沒有這個值。</summary>
    public const string ReadyAtFact = "readyAt";

    private const string Manager = "ops01";
    private const string Executive = "manager01";
    private const string Buyer = "buyer01";
    private const string Sales = "sales01";
    private const string Admin = "admin";
    private const string Keeper = "keeper01";

    /// <summary>流程圖格式的範例流程代碼；優先序 0 排在套件兩條金額門檻流程（1、2）前面，啟用後未稅小計 10,000 以上的採購單都先命中它。</summary>
    public const string GraphExampleKey = "inv-po-graph-example";

    /// <summary>範例流程啟用後送簽的採購單在 <see cref="DemoPlan.Records"/> 的鍵；刻意不混進 <see cref="PoModule"/>（到貨只讀那 9 張）。</summary>
    public const string GraphPoModule = "pur-graph-po";

    /// <param name="Remark">單頭備註，走查時用它找單。</param>
    /// <param name="Approvers">送簽後依序同意的人。</param>
    /// <param name="End">pending（停在簽核中）、reject（採購主管退回）、withdraw（申請人撤回）。</param>
    private sealed record GraphPoSpec(string Remark, string Item, int Qty, string[] Approvers, string End);

    /// <summary>未稅小計（參考進價 × 數量）刻意避開 100,000 以上：大額兩張仍是上面照舊流程走的那兩張。</summary>
    private static readonly GraphPoSpec[] GraphPos =
    [
        new("並行示範：兩條分支都待簽", "FG-001", 12, [], "pending"),
        new("並行示範：採購主管已同意，等倉管確認", "FG-001", 11, [Manager], "pending"),
        new("並行示範：兩條已匯合，等總經理", "FG-001", 13, [Manager, Keeper], "pending"),
        new("退回示範：採購主管退回", "PT-003", 30, [], "reject"),
        new("撤回示範：申請人撤回", "PT-003", 20, [], "withdraw")
    ];

    /// <param name="Supplier">供應商編號。</param>
    /// <param name="Lines">（品號, 數量）。</param>
    /// <param name="Receipts">到貨批次各行比例（百分比）；空陣列＝尚未到貨。轉換只帶比例大於 0 的列，服務列填 0。</param>
    /// <param name="End">draft／confirmed／closed／cancelled／pending（送簽後只同意 Approvers 列出的關卡，停在下一關）。</param>
    /// <param name="Approvers">送簽後依序同意的人；空陣列＝不經簽核直接確認（未稅小計低於門檻）。</param>
    /// <param name="Twist">簽核過程的變化：transfer（第 1 關由 ops01 轉交 manager01）、addsign（第 1 關 ops01 同意並加簽 sales01）、cancel（送簽後由 admin 終止）、delegate（ops01 事先設代理 sales01，由代理人同意）。</param>
    /// <param name="Voided">過帳後被主管取消的到貨批次（比例同 Receipts）：取消的進貨單不佔已轉量，庫存沖回。</param>
    /// <param name="Draft">停在草稿的到貨批次（比例同 Receipts）：佔已轉量但還沒入庫。</param>
    internal sealed record PoSpec(int DaysAgo, int Supplier, (string Item, int Qty)[] Lines, int[][] Receipts, string End, string[] Approvers,
        string? Twist = null, int[]? Voided = null, int[]? Draft = null);

    internal static readonly PoSpec[] Pos =
    [
        new(80, 0, [("RM-001", 300), ("RM-002", 200)], [[100, 100]], "closed", [Manager]),
        new(66, 1, [("PT-001", 100), ("PT-002", 100), ("PT-003", 40)], [[50, 50, 50], [50, 50, 50]], "closed", [Manager]),
        new(50, 2, [("CS-001", 60), ("CS-002", 80)], [[100, 100]], "closed", [Manager]),
        new(35, 0, [("RM-001", 400), ("RM-002", 300)], [[60, 60]], "confirmed", [Manager], "transfer", Voided: [40, 40]),
        new(18, 1, [("PT-001", 60), ("PT-003", 30), ("SV-001", 1)], [], "confirmed", [Manager], "delegate"),
        new(9, 2, [("FG-001", 10)], [], "draft", [], "cancel"),
        // 簽核 a5c 加的三張（未稅小計）：小額 5,200 直接確認；大額 104,000 兩關核准；大額 130,000 停在第二關
        new(7, 1, [("CS-001", 20)], [], "confirmed", []),
        new(12, 0, [("FG-001", 20)], [], "confirmed", [Manager, Executive], "addsign", Draft: [60]),
        new(4, 2, [("FG-001", 25)], [], "pending", [Manager])
    ];

    public void Plan(DemoPlan plan)
    {
        var today = plan.Today;
        DateTime After(DateTime t, int days = 1) => plan.At(DateOnly.FromDateTime(t).AddDays(days), t);
        var suppliers = MasterScenario.ForApp(plan, DemoCatalog.PurchaseAppId).Where(p => (string?)p.Facts["role"] == "supplier").ToList();

        // ---- 流程圖格式的範例流程（停用，只給設計頁與試算示範）----
        plan.Run(plan.At(today.AddDays(-85)), Admin, "採購 流程圖範例流程 建立並發布", CreateGraphExample);

        DemoRecord? amendPo = null;
        for (var i = 0; i < Pos.Length; i++)
        {
            var spec = Pos[i];
            var date = today.AddDays(-spec.DaysAgo);
            var label = $"採購單第 {i + 1} 張";
            var supplier = suppliers[spec.Supplier];
            var at = plan.At(date);
            var po = plan.Create(PoModule, at, Buyer, $"{label} 建立", ctx => new CreateRecordRequest(
                ctx.Purchase!.Ids.ModuleKeys["po"],
                ctx.Purchase.Values("po", ("supplier", supplier.Id), ("orderDate", Iso(date)),
                    ("expectedDate", Iso(date.AddDays(14))), ("status", ctx.Purchase.Opt("po", "draft"))),
                Details: new()
                {
                    [ctx.Purchase.Ids.ModuleKeys["po-line"]] = spec.Lines.Select(l => new RecordService.Commands.UpdateRecord.DetailRowInput(null,
                        ctx.Purchase.Values("po-line", ("item", MasterScenario.ItemByNo(plan, l.Item).Id), ("qty", (decimal)l.Qty)), null)).ToList()
                }));
            if (spec.End == "draft" && spec.Twist != "cancel") continue;

            if (spec.Twist == "delegate")
            {
                // 送簽前一天 ops01 設代理 sales01（19 天前到 17 天前）；送簽時任務代理給 sales01，代理期間已過，今天沒有有效代理
                var delegateAt = plan.At(date.AddDays(-1));
                plan.Run(delegateAt, Manager, $"{label} ops01 設代理", (ctx, ct) =>
                    DemoApprovalSteps.SetDelegate(ctx, Sales, today.AddDays(-19), today.AddDays(-17), ct));
            }
            at = After(at, 0);
            plan.Run(at, Buyer, $"{label} 送簽", (ctx, ct) => DemoApprovalSteps.Submit(ctx, po,
                ctx.Purchase!.Ids.OptionIds["po.confirmed"], spec.Approvers.Length == 0 && spec.Twist != "cancel" ? null : "請核准採購", ct));
            if (spec.Twist == "cancel")
            {
                at = After(at);
                plan.Run(at, Admin, $"{label} 管理員終止", (ctx, ct) => DemoApprovalSteps.Cancel(ctx, po, "供應商報價已過期，請重新詢價後再送", ct));
                continue;
            }
            foreach (var approver in spec.Approvers)
            {
                at = After(at);
                var (who, twist) = (approver, approver == Manager ? spec.Twist : null);
                switch (twist)
                {
                    case "transfer":
                        plan.Run(at, who, $"{label} {who} 轉交", (ctx, ct) => DemoApprovalSteps.Transfer(ctx, po, Executive, "出差中，請代為處理", ct));
                        at = After(at, 0);
                        plan.Run(at, Executive, $"{label} {Executive} 同意", (ctx, ct) => DemoApprovalSteps.Approve(ctx, po, "同意", ct));
                        break;
                    case "addsign":
                        plan.Run(at, who, $"{label} {who} 同意並加簽", (ctx, ct) =>
                            DemoApprovalSteps.AddSign(ctx, po, [Sales], ApprovalModes.Any, "請確認客戶訂單數量", ct));
                        at = After(at, 0);
                        plan.Run(at, Sales, $"{label} {Sales} 同意", (ctx, ct) => DemoApprovalSteps.Approve(ctx, po, "同意", ct));
                        break;
                    case "delegate":
                        plan.Run(at, Sales, $"{label} {Sales}（代 {who}）同意", (ctx, ct) => DemoApprovalSteps.Approve(ctx, po, "同意", ct));
                        break;
                    default:
                        plan.Run(at, who, $"{label} {who} 同意", (ctx, ct) => DemoApprovalSteps.Approve(ctx, po, "同意", ct));
                        break;
                }
            }
            if (spec.End != "pending") po.Facts[ReadyAtFact] = at;
            if (i == AmendPoIndex) amendPo = po;
        }
        PlanGraph(plan, suppliers[0]); // 放最後：不改動上面 9 張的隨機時間
        if (amendPo is not null) PlanPoAmend(plan, amendPo);
        PlanPalletPo(plan, suppliers[0]);
        PlanRequisitions(plan);
    }

    /// <summary>請購單在 <see cref="DemoPlan.Records"/> 的鍵；依供應商轉出的採購單另放 <see cref="PrPoModule"/>（不混進到貨讀的 <see cref="PoModule"/>）。</summary>
    public const string PrModule = "pur-pr", PrPoModule = "pur-pr-po";

    /// <summary>請購人員（Demo 生管人員對到採購的「請購人員」群組，範圍本人：只看得到自己開的請購單）。</summary>
    public const string Requester = "planner01";

    /// <summary>請購示範的備註，走查與測試用它找單。</summary>
    public const string PrConvertedRemark = "下月用料（依供應商轉兩張採購單）", PrBlockedRemark = "包材補貨（紙箱沒有主要供應商，轉採購會被擋）",
        PrBuyerRemark = "採購自行請購（請購人員看不到）", PrReadyRemark = "下週加工用料（已送出，等採購轉採購單）",
        PrDraftRemark = "下月刀具備品（草稿，請購人員自己還能改）";

    /// <summary>
    /// 請購（s4p1 §16，時刻固定在 2 天前，不動亂數序列）：
    /// 成功路徑：生管開三列（鋼材、合金鋼棒帶主要供應商昌盛鋼鐵；標準軸承帶宏達五金）送出 → 採購依供應商轉出兩張採購單 → 請購自動轉「已轉採購」。
    /// 失敗分支：第二張有一列拋光砂紙沒有主要供應商、供應商空白，送出後轉採購會被擋（ConversionGroupEmpty，走查時在轉換視窗看到該列標紅）。
    /// 另有一張採購人員自己開的草稿，請購人員看不到（範圍本人）。
    /// 走查用（修正第一輪）：第 4 張是生管送出、還沒轉的三列兩家供應商（昌盛兩列需求日不同），採購開轉換視窗就能看到「將產生 2 張」、
    /// 預定交期取同組最早需求日；生管自己開的這張他看得到、但不能轉換。
    /// 狀態的可修改群組（gr1 §11）：已送出、已轉採購只有採購人員與主管能改，生管打開第 4 張整張唯讀；第 5 張是生管自己的草稿，他還能改（成功路徑）。
    /// </summary>
    private static void PlanRequisitions(DemoPlan plan)
    {
        var day = plan.Today.AddDays(-2);
        DateTime Clock(int hour, int minute = 0) => day.ToDateTime(new TimeOnly(hour, minute));
        DemoRecord Requisition(DateTime at, string who, string label, string remark, (string Item, int Qty, int NeedIn)[] lines, bool submit)
        {
            var pr = plan.Create(PrModule, at, who, $"{label} 建立", ctx => new CreateRecordRequest(
                ctx.Purchase!.Ids.ModuleKeys["pr"],
                ctx.Purchase.Values("pr", ("needDate", Iso(day.AddDays(10))), ("remark", remark)),
                Details: new()
                {
                    [ctx.Purchase.Ids.ModuleKeys["pr-line"]] = lines.Select(l => new DetailRowInput(null,
                        ctx.Purchase.Values("pr-line", ("item", MasterScenario.ItemByNo(plan, l.Item).Id), ("qty", (decimal)l.Qty),
                            ("needDate", Iso(day.AddDays(l.NeedIn)))), null)).ToList()
                }));
            if (submit)
                plan.Update(pr, at.AddMinutes(10), who, $"{label} 送出", (ctx, r) =>
                    new UpdateRecordRequest(r.Id, ctx.Purchase!.Values("pr", ("status", ctx.Purchase.Opt("pr", "submitted"))), r.RowVersion));
            return pr;
        }

        (string Item, int Qty, int NeedIn)[] convertedLines = [("RM-001", 120, 10), ("RM-002", 80, 12), ("PT-001", 40, 8)];
        var converted = Requisition(Clock(9), Requester, "請購單第 1 張", PrConvertedRemark, convertedLines, submit: true);
        plan.Refresh(converted, Clock(10), Buyer, "請購單第 1 張 轉採購前重讀");
        plan.Convert(PrPoModule, Clock(10, 5), Buyer, "請購單第 1 張 依供應商轉採購單", ctx => new ConvertRecordRequest(converted.Id, "pur-pr-to-po", null, null,
            converted.DetailRows[ctx.Purchase!.Ids.ModuleKeys["pr-line"]].Select((l, i) => new ConvertLineInput(l.Id, convertedLines[i].Qty)).ToList()));
        Requisition(Clock(11), Requester, "請購單第 2 張", PrBlockedRemark, [("PT-002", 30, 9), ("CS-002", 50, 9)], submit: true);
        Requisition(Clock(14), Buyer, "請購單第 3 張", PrBuyerRemark, [("PT-001", 20, 14)], submit: false);
        Requisition(Clock(15), Requester, "請購單第 4 張", PrReadyRemark, [("RM-001", 60, 12), ("PT-002", 30, 9), ("RM-002", 40, 7)], submit: true);
        Requisition(Clock(16), Requester, "請購單第 5 張", PrDraftRemark, [("PT-001", 10, 20)], submit: false);
    }

    /// <summary>以棧板採購的單位換算示範單在 <see cref="DemoPlan.Records"/> 的鍵；庫存劇本把它分兩次轉進貨。</summary>
    public const string PalletPoModule = "pur-pallet-po";

    /// <summary>氣泡水 2 棧板（單位與單價由品項帶出），送簽後採購主管同意。時刻固定（16 天前），不動亂數序列；到貨早於預留示範的出貨，批號建議才有庫存可挑。</summary>
    private static void PlanPalletPo(DemoPlan plan, DemoRecord supplier)
    {
        var date = plan.Today.AddDays(-16);
        var at = date.ToDateTime(new TimeOnly(9, 30));
        const string label = "棧板採購單";
        var po = plan.Create(PalletPoModule, at, Buyer, $"{label} 建立", ctx => new CreateRecordRequest(
            ctx.Purchase!.Ids.ModuleKeys["po"],
            ctx.Purchase.Values("po", ("supplier", supplier.Id), ("orderDate", Iso(date)), ("expectedDate", Iso(date.AddDays(3))),
                ("status", ctx.Purchase.Opt("po", "draft")), ("remark", "以棧板採購（單位換算示範）")),
            Details: new()
            {
                [ctx.Purchase.Ids.ModuleKeys["po-line"]] = [new RecordService.Commands.UpdateRecord.DetailRowInput(null,
                    ctx.Purchase.Values("po-line", ("item", MasterScenario.ItemByNo(plan, MasterScenario.WaterItemNo).Id), ("qty", 2m)), null)]
            }));
        plan.Run(at.AddMinutes(5), Buyer, $"{label} 送簽", (ctx, ct) => DemoApprovalSteps.Submit(ctx, po,
            ctx.Purchase!.Ids.OptionIds["po.confirmed"], "請核准採購", ct));
        plan.Run(at.AddHours(2), Manager, $"{label} {Manager} 同意", (ctx, ct) => DemoApprovalSteps.Approve(ctx, po, "同意", ct));
    }

    /// <summary>變更走原簽核示範的採購單（第 5 張：已確認、主管核准過、沒有到貨）。</summary>
    private const int AmendPoIndex = 4;
    public const string PoAmendReason = "供應商延後出貨";

    /// <summary>
    /// 採購單變更（s2f §5）：採購進入變更、延後預定交期，再確認要送簽、採購主管同意後回到已確認（走原本的簽核流程）。
    /// 時刻固定（3 天前），不動亂數序列。
    /// </summary>
    private static void PlanPoAmend(DemoPlan plan, DemoRecord po)
    {
        var label = $"採購單第 {AmendPoIndex + 1} 張";
        var at = plan.Today.AddDays(-3).ToDateTime(new TimeOnly(9, 0));
        plan.Refresh(po, at, Buyer, $"{label} 變更前重讀");
        plan.Update(po, at.AddMinutes(1), Buyer, $"{label} 進入變更", (ctx, r) =>
            new UpdateRecordRequest(r.Id, ctx.Purchase!.Values("po", ("status", ctx.Purchase.Opt("po", "changing"))), r.RowVersion) { AmendReason = PoAmendReason });
        plan.Update(po, at.AddMinutes(2), Buyer, $"{label} 延後預定交期", (ctx, r) =>
            new UpdateRecordRequest(r.Id, ctx.Purchase!.Values("po", ("expectedDate", Iso(plan.Today.AddDays(10)))), r.RowVersion));
        plan.Run(at.AddMinutes(3), Buyer, $"{label} 變更後送簽", (ctx, ct) => DemoApprovalSteps.Submit(ctx, po,
            ctx.Purchase!.Ids.OptionIds["po.confirmed"], "交期延後，請核准", ct));
        plan.Run(at.AddHours(1), Manager, $"{label} {Manager} 同意變更", (ctx, ct) => DemoApprovalSteps.Approve(ctx, po, "同意", ct));
    }

    /// <summary>昨天上午啟用範例流程後依固定時刻送簽：其他情境的送簽都在前天以前，不會被這條流程攔到。</summary>
    private static void PlanGraph(DemoPlan plan, DemoRecord supplier)
    {
        var date = plan.Today.AddDays(-1);
        DateTime Clock(int hour, int minute = 0) => date.ToDateTime(new TimeOnly(hour, minute));
        plan.Run(Clock(8), Admin, "採購 流程圖範例流程 啟用", ActivateGraphExample);
        for (var i = 0; i < GraphPos.Length; i++)
        {
            var spec = GraphPos[i];
            var label = $"流程圖示範採購單第 {i + 1} 張";
            var po = plan.Create(GraphPoModule, Clock(9 + i), Buyer, $"{label} 建立", ctx =>
            {
                var values = ctx.Purchase!.Values("po", ("supplier", supplier.Id), ("orderDate", Iso(date)),
                    ("expectedDate", Iso(date.AddDays(14))), ("status", ctx.Purchase.Opt("po", "draft")), ("remark", spec.Remark));
                return new CreateRecordRequest(ctx.Purchase.Ids.ModuleKeys["po"], values, Details: new()
                {
                    [ctx.Purchase.Ids.ModuleKeys["po-line"]] = [new RecordService.Commands.UpdateRecord.DetailRowInput(null,
                        ctx.Purchase.Values("po-line", ("item", MasterScenario.ItemByNo(plan, spec.Item).Id), ("qty", (decimal)spec.Qty)), null)]
                });
            });
            plan.Run(Clock(9 + i, 5), Buyer, $"{label} 送簽", (ctx, ct) => DemoApprovalSteps.Submit(ctx, po,
                ctx.Purchase!.Ids.OptionIds["po.confirmed"], "請核准採購", ct));
            for (var k = 0; k < spec.Approvers.Length; k++)
                plan.Run(Clock(9 + i, 15 + k * 10), spec.Approvers[k], $"{label} {spec.Approvers[k]} 同意",
                    (ctx, ct) => DemoApprovalSteps.Approve(ctx, po, "同意", ct));
            if (spec.End == "reject")
                plan.Run(Clock(9 + i, 40), Manager, $"{label} 退回", (ctx, ct) => DemoApprovalSteps.Reject(ctx, po, "數量超過本月用量，請調整後再送", ct));
            if (spec.End == "withdraw")
                plan.Run(Clock(9 + i, 40), Buyer, $"{label} 撤回", (ctx, ct) => DemoApprovalSteps.Withdraw(ctx, po, "供應商更新報價，撤回重填", ct));
        }
    }

    /// <summary>
    /// 範例流程：開始 → 條件（未稅小計 ≥ 50,000 走並行、其他走預設線只過採購主管一關）→ 並行兩條（採購主管、倉管確認）→ 匯合（全部到齊）→ 總經理 → 結束。
    /// 走設計器的草稿與發布（只驗格式，再跑完整規則），發布後先停用：既有的送簽情境照原本的流程走，之後由 <see cref="ActivateGraphExample"/> 啟用。座標不給，設計頁自動排版。
    /// </summary>
    private static async Task<ServiceResult> CreateGraphExample(DemoContext demo, CancellationToken ct)
    {
        var input = GraphExample(demo);
        var moduleKey = demo.Purchase!.Ids.ModuleKeys["po"];
        var created = await demo.Sender.Send(new CreateApprovalFlowDraftRequest(moduleKey, input), ct);
        if (!created.IsSuccess) return created;
        var draft = (ApprovalFlowResponse)created.Data!;
        return await demo.Sender.Send(new PublishApprovalFlowRequest(GraphExampleKey, input with { BaseRev = draft.DraftRev, BaseVersionId = draft.VersionId }), ct);
    }

    private static async Task<ServiceResult> ActivateGraphExample(DemoContext demo, CancellationToken ct) =>
        await demo.Sender.Send(new UpdateApprovalFlowRequest(GraphExampleKey, GraphExample(demo).ToFlowInput(true)), ct);

    private static ApprovalFlowDraftInput GraphExample(DemoContext demo)
    {
        var ctx = demo.Purchase!;
        static I18nText Text(string zh, string en, string th, string vi) => new([new("zh-TW", zh), new("en-US", en), new("th", th), new("vi", vi)]);
        var subtotal = ctx.Ids.FieldIds["po.subtotal"];
        var big = JsonSerializer.SerializeToElement(new { all = new[] { new { field = subtotal, op = "gte", value = 50000 } } });
        ApprovalNodeDef Approval(string id, I18nText name, ApproverSource who, string mode) =>
            new(id, ApprovalNodeKinds.Approval, name, Approvers: who, Mode: mode, EditableFields: [], DueHours: 24, OnEmpty: ApprovalOnEmpty.Fallback);
        var lead = Text("採購主管", "Purchasing manager", "หัวหน้าฝ่ายจัดซื้อ", "Trưởng bộ phận mua hàng");
        var manager = new ApproverSource(ApprovalSources.Manager, Level: 1);

        var nodes = new List<ApprovalNodeDef>
        {
            new("start", ApprovalNodeKinds.Start),
            new("amount", ApprovalNodeKinds.Condition, Text("金額判斷", "Amount check", "ตรวจสอบจำนวนเงิน", "Kiểm tra số tiền")),
            new("split", ApprovalNodeKinds.Fork),
            Approval("lead", lead, manager, ApprovalModes.Any),
            Approval("keeper", Text("倉管確認", "Warehouse check", "คลังสินค้ายืนยัน", "Kho xác nhận"),
                new ApproverSource(ApprovalSources.Group, GroupIds: [demo.GroupIds["warehouse"]]), ApprovalModes.Any),
            new("merge", ApprovalNodeKinds.Join, Mode: ApprovalModes.All, ForkId: "split"),
            Approval("gm", Text("總經理", "General manager", "ผู้จัดการทั่วไป", "Tổng giám đốc"), new ApproverSource(ApprovalSources.Manager, Level: 2), ApprovalModes.Any),
            Approval("lead-only", lead, manager, ApprovalModes.Any),
            new("end", ApprovalNodeKinds.End)
        };
        var atLeast = JsonSerializer.SerializeToElement(new { all = new[] { new { field = subtotal, op = "gte", value = 10000 } } }); // 與 inv-po-medium 同門檻，小額單維持直接確認
        var edges = new List<ApprovalEdgeDef>
        {
            new("e1", "start", "amount"),
            new("e2", "amount", "split", Text("未稅小計 ≥ 50,000", "Subtotal ≥ 50,000", "ยอดรวมก่อนภาษี ≥ 50,000", "Tạm tính ≥ 50.000"), big, Order: 1),
            new("e3", "amount", "lead-only", Default: true),
            new("e4", "split", "lead"), new("e5", "split", "keeper"), new("e6", "lead", "merge"), new("e7", "keeper", "merge"),
            new("e8", "merge", "gm"), new("e9", "gm", "end"), new("e10", "lead-only", "end")
        };
        var definition = new ApprovalDefinition(ApprovalShapes.Graph, atLeast, null, new ApproverSource(ApprovalSources.Group, GroupIds: [demo.GroupIds["ops-manager"]]), [], nodes, edges);
        return new ApprovalFlowDraftInput(GraphExampleKey,
            Text("採購單（流程圖範例）", "Purchase order (flow graph example)", "ใบสั่งซื้อ (ตัวอย่างแผนภาพโฟลว์)", "Đơn mua hàng (ví dụ sơ đồ luồng)"),
            ctx.Ids.OptionIds["po.confirmed"], 0, definition);
    }
}
