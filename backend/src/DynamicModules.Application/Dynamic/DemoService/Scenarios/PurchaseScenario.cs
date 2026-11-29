using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.ApprovalService;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Domain.Approvals;
using DynamicModules.Domain.ValueObjects;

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
/// 另外有一條停用的「流程圖格式」範例流程（<see cref="GraphExampleKey"/>，已發布第 1 版、不參與比對），讓 Demo 能點進設計頁與試算，見 <see cref="CreateGraphExample"/>。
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

    /// <summary>流程圖格式的範例流程代碼；優先序 0 排在套件兩條關卡格式流程（1、2）前面：流程停用所以不影響送簽，但設計頁試算時（編輯中的流程視為啟用）才會先命中自己，而不是被金額門檻較低的流程搶走。</summary>
    public const string GraphExampleKey = "inv-po-graph-example";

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
        }
    }

    /// <summary>
    /// 範例流程：開始 → 條件（未稅小計 ≥ 50,000 走並行、其他走預設線只過採購主管一關）→ 並行兩條（採購主管、營運管理組）→ 匯合（全部到齊）→ 總經理 → 結束。
    /// 走設計器的草稿與發布（只驗格式，再跑完整規則），發布後仍停用：沒有版本的流程不能啟用，而範例不該影響既有的送簽情境，所以不啟用。座標不給，設計頁自動排版。
    /// </summary>
    private static async Task<ServiceResult> CreateGraphExample(DemoContext demo, CancellationToken ct)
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
            Approval("ops", Text("營運管理組", "Operations management group", "กลุ่มบริหารการดำเนินงาน", "Nhóm quản lý vận hành"),
                new ApproverSource(ApprovalSources.Group, GroupIds: [demo.GroupIds["ops-manager"]]), ApprovalModes.Any),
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
            new("e4", "split", "lead"), new("e5", "split", "ops"), new("e6", "lead", "merge"), new("e7", "ops", "merge"),
            new("e8", "merge", "gm"), new("e9", "gm", "end"), new("e10", "lead-only", "end")
        };
        var definition = new ApprovalDefinition(ApprovalShapes.Graph, atLeast, null, new ApproverSource(ApprovalSources.Group, GroupIds: [demo.GroupIds["ops-manager"]]), [], nodes, edges);
        var input = new ApprovalFlowDraftInput(GraphExampleKey,
            Text("採購單（流程圖範例）", "Purchase order (flow graph example)", "ใบสั่งซื้อ (ตัวอย่างแผนภาพโฟลว์)", "Đơn mua hàng (ví dụ sơ đồ luồng)"),
            ctx.Ids.OptionIds["po.confirmed"], 0, definition);

        var moduleKey = ctx.Ids.ModuleKeys["po"];
        var created = await demo.Sender.Send(new CreateApprovalFlowDraftRequest(moduleKey, input), ct);
        if (!created.IsSuccess) return created;
        var draft = (ApprovalFlowResponse)created.Data!;
        return await demo.Sender.Send(new PublishApprovalFlowRequest(GraphExampleKey, input with { BaseRev = draft.DraftRev, BaseVersionId = draft.VersionId }), ct);
    }

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
