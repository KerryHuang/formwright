using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.ConversionService.Commands.ConvertRecord;
using DynamicModules.Application.Dynamic.ConversionService.Data;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetPagedRecords;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord;
using static DynamicModules.Application.Dynamic.DemoService.DemoText;

namespace DynamicModules.Application.Dynamic.DemoService.Scenarios;

/// <summary>
/// 會計積木包 1.0 的虛構帳務（s3c 會計設計 §15 的 s3c2 部分）：上上個月 1 日的期初開帳傳票（兩個銀行帳戶、零用金、存貨、資本），
/// 上上個月與上個月各有現銷、租金、薪資、兩個銀行帳戶之間的轉帳、月底調整存貨與成本的手動傳票，昨天一筆現銷；
/// 出納勾一筆上上個月的租金支出為已對帳；會計主管停用一個舊科目（挑選時看不到）；昨天留一張借貸不平衡的草稿（過帳被擋的示範）。
/// 會計期間由 <see cref="DemoPeriodLocks"/> 在最後鎖到上上個月底。金額、銀行名稱全是虛構。
/// 銷項（s3c4，§15 成功路徑 1 與退貨折讓）：出貨示範「分兩批出貨（第二單）」的兩張出貨單在第二批出貨兩天後由會計主管手開一張月結發票、一次挑兩張出貨單的 4 列並開立；
/// 「銷退示範出貨」由出貨單轉發票開立，銷貨退回單過帳後轉銷貨折讓、挑原發票明細並開立。這兩張出貨單都已開票，走查按取消會被擋（要先作廢發票）。
/// 折讓證明單（fl1）：退貨折讓開立時不勾已收回，幾天後會計人員補勾（入帳後仍可補）；同一張發票另開一張讓價 100 的價格折讓，證明單沒寄回，401 顯示 1 筆未收回。
/// 收款（s3c5，§15 成功路徑 2 與失敗分支）：月結發票開立 3 天後收第一筆 10,000（扣手續費 30），再 3 天收足未收金額，發票自動轉「已結清」，
/// 出納勾對第一筆銀行收支；銷退示範發票收足後由會計主管取消收款（發票回到「已開立」），再留一張超收 1,000 的草稿（過帳會被擋）。
/// 收款都進備用戶，不動主要銀行帳戶的對帳示範。外幣收款（成功路徑 3）需要外幣發票與匯率，Demo 沒有外幣交易，不示範。
/// 進項（s3c6，§15 成功路徑 4 與失敗分支）：第 4 張採購單的第 1 批到貨兩天後轉進項發票入帳（可扣抵），隔天供應商讓價開進貨折讓，
/// 再兩天付清（少付 100 記進貨折讓），發票自動轉「已結清」；這張進貨單已開票，走查按取消會被擋。5 天前登錄一張店面房租進項發票（無品項、直接選租金支出），
/// 留著未付（應付帳齡看得到）；另留一張超付 1,000 的付款單草稿（付款會被擋）與一張進項發票草稿（入帳時填房租發票的號碼會被擋：同供應商同號碼）。
/// 已結清後折讓（ac2r 設計 §13.3）：「讓價示範」發票收足後開價格折讓（含稅 500）成為溢收，一張收款單退款 300（銀行收支 −300），剩 200 之後抵用；
/// 到貨進項發票付清後再開一張進貨折讓成為溢付（不示範退款）。超過剩餘溢收的退款、取消原收款都會被擋，不放種子。
/// </summary>
public sealed class AccountingScenario : IDemoScenario
{
    public string Key => "accounting";
    public int Seed => 20261210;

    /// <summary>會計人員、會計主管（兼出納）；對應見 <see cref="DemoStructure"/>。</summary>
    public const string Clerk = "buyer01", Manager = "ops01";

    /// <summary>主要銀行帳戶的名稱（測試以名稱認出它）。</summary>
    public const string MainBank = "示範商業銀行 活期存款";

    /// <summary>借貸不平衡草稿的摘要。</summary>
    public const string UnbalancedSummary = "文具採購（借貸不平衡，過帳被擋）";

    /// <summary>已對帳那筆銀行收支的摘要。</summary>
    public const string ReconciledSummary = "上上月店面租金";

    private const string Admin = "admin";

    /// <summary>月結發票與退貨折讓用的發票號碼（虛構）。</summary>
    public const string MonthlyInvoiceNo = "QA10000001", ReturnInvoiceNo = "QA10000002", ServiceInvoiceNo = "QA10000003";

    /// <summary>fl1 折讓證明單示範：退貨折讓（開立後補勾已收回）與價格折讓（未收回）的證明單號碼（虛構）、價格折讓的備註（測試以備註認出它）。</summary>
    public const string ReturnAllowanceCertNo = "SA10000001", PriceAllowanceCertNo = "SA10000002", PriceAllowanceRemark = "讓價 100（證明單未寄回）";

    /// <summary>已結清後折讓示範：發票與證明單號碼（虛構）、價格折讓未稅金額（含稅 500）、退款金額、各單據的備註（測試以備註認出它）。</summary>
    public const string SettlementInvoiceNo = "QA10000004", SettlementCertNo = "SA10000003";
    public const decimal SettlementAllowance = 476, RefundAmount = 300, LatePurchaseAllowance = 200;
    public const string SettlementRemark = "讓價示範", SettlementReceiptRemark = "讓價示範收款", RefundRemark = "讓價示範退款",
        LatePurchaseRemark = "付清後讓價（溢付）";

    /// <summary>進項示範：到貨發票、房租發票的號碼（虛構），付款少付的金額，各張單據的備註（測試以備註認出它）。</summary>
    public const string ReceiptInvoiceNo = "QB10000001", RentInvoiceNo = "QB10000002";
    public const decimal PaymentShortfall = 100, PurchaseAllowance = 1_000;
    public const string BilledReceiptLabel = "採購單第 4 張 第 1 批到貨", PaidRemark = "到貨發票付清（少付 100）", OverPaymentRemark = "超付示範（付款會被擋）",
        RentRemark = "店面房租", DuplicateRemark = "同號碼示範：入帳時填房租發票的號碼會被擋";

    /// <summary>收款示範：第一筆收款金額與手續費、超收草稿多收的金額、各張收款單的備註（測試以備註認出它）。</summary>
    public const decimal FirstReceipt = 10_000, ReceiptFee = 30, OverBy = 1_000;
    public const string FirstReceiptRemark = "月結第一筆（部分收款）", SecondReceiptRemark = "月結尾款",
        CancelledReceiptRemark = "銷退示範收款（入錯帳，已取消）", OverReceiptRemark = "超收（過帳被擋）";

    /// <summary>
    /// 訂單第 <paramref name="row"/> 列（服務）轉銷項發票並開立（出貨劇本呼叫）。從訂單轉要看得到訂單（I-30），由管理者轉、會計主管開立。
    /// </summary>
    internal static void InvoiceServiceLine(DemoPlan plan, DemoRecord order, DateTime after, int row)
    {
        var date = DateOnly.FromDateTime(after);
        var at = plan.At(date, after);
        var invoice = plan.Convert("acc-sinv", at, Admin, "安裝服務 轉銷項發票", ctx => new ConvertRecordRequest(order.Id, "acc-order-service-to-sinv", null,
            ctx.Accounting!.Values("sinv", ("invoiceDate", Iso(date))),
            [new ConvertLineInput(order.DetailRows[ctx.Sales!.Ids.ModuleKeys["order-line"]][row].Id, 1)]));
        Issue(plan, invoice, plan.At(date, at), "sinv", "安裝服務發票", ServiceInvoiceNo);
    }

    private sealed record Row(DemoRecord Account, decimal Debit, decimal Credit, DemoRecord? Bank = null);

    public void Plan(DemoPlan plan)
    {
        var today = plan.Today;
        var m2 = new DateOnly(today.Year, today.Month, 1).AddMonths(-2);
        var m1 = m2.AddMonths(1);

        // ---- 接手出廠科目 ----
        var adoptAt = plan.At(m2.AddDays(-3));
        DemoRecord Account(string code) =>
            plan.Adopt("acc-account", adoptAt, Admin, $"科目 {code} 接手", (ctx, ct) => FindAsync(ctx.Accounting!, "account", "code", code, ct));
        var cashBank = Account("1113");
        var petty = Account("1112");
        var inventory = Account("1211");
        var capital = Account("3111");
        var sales = Account("4111");
        var cogs = Account("5111");
        var salaries = Account("6111");
        var rent = Account("6112");
        var stationery = Account("6113");
        var twd = plan.Adopt("acc-currency", adoptAt, Admin, "本位幣接手", (ctx, ct) => FindAsync(ctx.Masters!, "currency/currency", "code", "TWD", ct));

        // ---- 會計主管：第二個銀行科目、停用的舊科目、三個銀行帳戶 ----
        var setupAt = plan.At(m2.AddDays(-2));
        var reserveAccount = plan.Create("acc-account", setupAt, Manager, "科目 1114 建立", ctx => new CreateRecordRequest(ctx.Accounting!.Ids.ModuleKeys["account"],
            ctx.Accounting.Values("account", ("code", "1114"), ("name", "銀行存款－備用戶"), ("category", ctx.Accounting.Opt("account", "asset")),
                ("postable", true), ("isBank", true), ("active", true))));
        setupAt = plan.At(m2.AddDays(-2), setupAt);
        plan.Create("acc-account", setupAt, Manager, "科目 6189 建立（停用）", ctx => new CreateRecordRequest(ctx.Accounting!.Ids.ModuleKeys["account"],
            ctx.Accounting.Values("account", ("code", "6189"), ("name", "雜項購置（舊，已停用）"), ("category", ctx.Accounting.Opt("account", "opex")),
                ("postable", true), ("active", false))));
        DemoRecord Bank(string name, string kind, DemoRecord account, string bankName)
        {
            setupAt = plan.At(m2.AddDays(-1), setupAt);
            return plan.Create("acc-bank", setupAt, Manager, $"銀行帳戶 {name} 建立", ctx => new CreateRecordRequest(ctx.Accounting!.Ids.ModuleKeys["bank"],
                ctx.Accounting.Values("bank", ("name", name), ("kind", ctx.Accounting.Opt("bank", kind)), ("bankName", bankName),
                    ("currency", twd.Id), ("account", account.Id), ("active", true))));
        }
        var main = Bank(MainBank, "bank", cashBank, "示範商業銀行");
        var reserve = Bank("示範合作銀行 備用戶", "bank", reserveAccount, "示範合作銀行");
        var pettyBox = Bank("公司零用金", "cash", petty, "");

        // ---- 期初開帳 ----
        Journal(plan, m2, "opening", "期初開帳", true,
            new Row(cashBank, 800_000, 0, main), new Row(reserveAccount, 200_000, 0, reserve), new Row(petty, 10_000, 0, pettyBox),
            new Row(inventory, 300_000, 0), new Row(capital, 0, 1_310_000));

        // ---- 上上個月、上個月：現銷、租金、薪資、轉帳、月底調整 ----
        foreach (var (month, sale, label) in new[] { (m2, 120_000m, "上上月"), (m1, 135_000m, "上月") })
        {
            Journal(plan, month.AddDays(4), "receipt", $"{label}門市現銷", true, new Row(cashBank, sale, 0, main), new Row(sales, 0, sale));
            Journal(plan, month.AddDays(9), "payment", $"{label}店面租金", true, new Row(rent, 30_000, 0), new Row(cashBank, 0, 30_000, main));
            Journal(plan, month.AddDays(14), "payment", $"{label}薪資", true, new Row(salaries, 60_000, 0), new Row(cashBank, 0, 60_000, main));
            Journal(plan, month.AddDays(19), "transfer", $"{label}撥款至備用戶", true, new Row(reserveAccount, 50_000, 0, reserve), new Row(cashBank, 0, 50_000, main));
            Journal(plan, month.AddMonths(1).AddDays(-1), "adjust", $"{label}期末調整存貨與成本", true, new Row(cogs, 45_000, 0), new Row(inventory, 0, 45_000));
        }

        // ---- 本月：現銷一筆；借貸不平衡的草稿（過帳會被擋） ----
        // 今天的步驟不執行（DemoPlan 只排今天以前），本月的單據放昨天（今天是 1 日時會落在上個月，帳仍平衡）
        var recent = today.AddDays(-1);
        Journal(plan, recent, "receipt", "本月門市現銷", true, new Row(cashBank, 80_000, 0, main), new Row(sales, 0, 80_000));
        Journal(plan, recent, "payment", UnbalancedSummary, false, new Row(stationery, 1_200, 0), new Row(petty, 0, 1_000, pettyBox));

        // ---- 出納勾對上上個月的租金支出 ----
        var reconcileAt = plan.At(m2.AddDays(11));
        var entry = plan.Adopt("acc-bank-entry", reconcileAt, Manager, "銀行收支 上上月租金 接手",
            (ctx, ct) => FindAsync(ctx.Accounting!, "bank-entry", "summary", ReconciledSummary, ct));
        plan.Update(entry, plan.At(m2.AddDays(11), reconcileAt), Manager, "銀行收支 上上月租金 勾對", (ctx, r) => new UpdateRecordRequest(r.Id,
            ctx.Accounting!.Values("bank-entry", ("reconciled", true), ("reconciledDate", Iso(m2.AddDays(11))), ("statementRef", "對帳單第 1 頁")), r.RowVersion));

        SalesInvoices(plan, reserve);
        PurchaseInvoices(plan, reserve, rent);
    }

    /// <summary>銷項發票與折讓（s3c4）：庫存、銷售沒開、或出貨示範沒跑時不做。</summary>
    private static void SalesInvoices(DemoPlan plan, DemoRecord bank)
    {
        var shipments = plan.Records.GetValueOrDefault("inv-shipment", []);
        DemoRecord? Shipment(string label) => shipments.FirstOrDefault(s => (string?)s.Facts.GetValueOrDefault("label") == label);
        if (Shipment("分兩批出貨（第二單） 第一批") is not { } first || Shipment("分兩批出貨（第二單） 第二批") is not { } second
            || Shipment("銷退示範出貨") is not { } returned
            || plan.Records.GetValueOrDefault("inv-sreturn", []).FirstOrDefault(r => (string?)r.Facts.GetValueOrDefault("label") == "銷退示範") is not { } sreturn)
            return;
        var customers = MasterScenario.ForApp(plan, DemoCatalog.SalesAppId).ToDictionary(c => (string)c.Facts["name"]!);

        // 月結：第二批出貨兩天後手開一張發票，一次挑兩張出貨單的 4 列（K-07）
        var monthlyDate = second.Date.AddDays(2);
        var at = plan.At(monthlyDate);
        var monthly = plan.Create("acc-sinv", at, Manager, "月結銷項發票 建立", ctx =>
        {
            var a = ctx.Accounting!;
            var shipLines = ctx.Inventory!.Ids.ModuleKeys["shipment-line"];
            // 數量照出貨（出貨示範的第一批兩列各 12、第二批各 8；挑選時預填出貨量是畫面上的帶入，API 要自己填）
            var lines = first.DetailRows[shipLines].Select(l => (l.Id, Qty: 12m)).Concat(second.DetailRows[shipLines].Select(l => (l.Id, Qty: 8m)))
                .Select(l => new DetailRowInput(null, a.Values("sinv-line", ("shipmentLine", l.Id), ("qty", l.Qty)), null)).ToList();
            return new CreateRecordRequest(a.Ids.ModuleKeys["sinv"],
                a.Values("sinv", ("customer", customers["新航物流"].Id), ("invoiceDate", Iso(monthlyDate)), ("remark", "月結：兩張出貨單")),
                Details: new Dictionary<string, List<DetailRowInput>> { [a.Ids.ModuleKeys["sinv-line"]] = lines });
        });
        Issue(plan, monthly, plan.At(monthlyDate, at), "sinv", "月結銷項發票", MonthlyInvoiceNo);

        // 退貨折讓：出貨兩天後轉發票開立；銷貨退回單過帳後轉折讓、挑原發票明細、開立
        var invoiceDate = returned.Date.AddDays(2);   // 出貨過帳可能挪到隔天，發票排在兩天後
        var invoiceAt = plan.At(invoiceDate);
        var invoice = plan.Convert("acc-sinv", invoiceAt, Manager, "銷退示範出貨 轉銷項發票", ctx => new ConvertRecordRequest(returned.Id, "acc-shipment-to-sinv", null,
            ctx.Accounting!.Values("sinv", ("invoiceDate", Iso(invoiceDate))),
            [new ConvertLineInput(returned.DetailRows[ctx.Inventory!.Ids.ModuleKeys["shipment-line"]][0].Id, 8)]));
        Issue(plan, invoice, plan.At(invoiceDate, invoiceAt), "sinv", "銷退示範發票", ReturnInvoiceNo);
        var allowanceDate = invoiceDate.AddDays(1) > sreturn.Date.AddDays(1) ? invoiceDate.AddDays(1) : sreturn.Date.AddDays(1);
        var allowanceAt = plan.At(allowanceDate);
        var allowance = plan.Convert("acc-sallow", allowanceAt, Manager, "銷退示範 轉銷貨折讓", ctx => new ConvertRecordRequest(sreturn.Id, "acc-sreturn-to-sallow", null,
            ctx.Accounting!.Values("sallow", ("allowanceDate", Iso(allowanceDate))),
            [new ConvertLineInput(sreturn.DetailRows[ctx.Inventory!.Ids.ModuleKeys["sreturn-line"]][0].Id, 3)]));
        allowanceAt = plan.At(allowanceDate, allowanceAt);
        plan.Update(allowance, allowanceAt, Manager, "銷退示範折讓 挑原發票明細", (ctx, r) =>
        {
            var a = ctx.Accounting!;
            var row = r.DetailRows[a.Ids.ModuleKeys["sallow-line"]][0];
            return new UpdateRecordRequest(r.Id, a.Values("sallow", ("invoice", invoice.Id), ("certNo", ReturnAllowanceCertNo), ("remark", "退貨 3：品質不良")), r.RowVersion,
                Details: new Dictionary<string, List<DetailRowInput>>
                {
                    [a.Ids.ModuleKeys["sallow-line"]] = [new DetailRowInput(row.Id, a.Values("sallow-line", ("sinvLine", invoice.DetailRows[a.Ids.ModuleKeys["sinv-line"]][0].Id)), row.RowVersion)]
                });
        });
        allowanceAt = plan.At(allowanceDate, allowanceAt);
        Issue(plan, allowance, allowanceAt, "sallow", "銷退示範折讓", null);

        // fl1：同一張發票另開一張價格折讓，證明單沒寄回（401 顯示 1 筆未收回）；退貨折讓的證明單隔幾天寄回，由會計人員補勾（入帳後仍可補）
        var priceAt = plan.At(allowanceDate, allowanceAt);
        var price = plan.Create("acc-sallow", priceAt, Manager, "銷退示範 價格折讓 建立", ctx =>
        {
            var a = ctx.Accounting!;
            return new CreateRecordRequest(a.Ids.ModuleKeys["sallow"],
                a.Values("sallow", ("allowanceDate", Iso(allowanceDate)), ("invoice", invoice.Id), ("certNo", PriceAllowanceCertNo), ("remark", PriceAllowanceRemark)),
                Details: new Dictionary<string, List<DetailRowInput>>
                {
                    [a.Ids.ModuleKeys["sallow-line"]] = [new DetailRowInput(null, a.Values("sallow-line",
                        ("sinvLine", invoice.DetailRows[a.Ids.ModuleKeys["sinv-line"]][0].Id), ("kind", a.Opt("sallow-line", "price")), ("qty", 0), ("discount", 100)), null)]
                });
        });
        priceAt = plan.At(allowanceDate, priceAt);
        Issue(plan, price, priceAt, "sallow", "銷退示範價格折讓", null);
        var returnedDate = allowanceDate.AddDays(3) < plan.Today ? allowanceDate.AddDays(3) : plan.Today.AddDays(-1);
        plan.Update(allowance, plan.At(returnedDate, priceAt), Clerk, "銷退示範折讓 證明單寄回補勾", (ctx, r) =>
            new UpdateRecordRequest(r.Id, ctx.Accounting!.Values("sallow", ("certReturned", true)), r.RowVersion));

        Receipts(plan, bank, monthly, plan.At(monthlyDate, at), invoice, allowanceAt);
        AllowanceAfterSettlement(plan, bank, customers["新航物流"], monthlyDate.AddDays(1));
    }

    /// <summary>已結清後折讓與退款（ac2r）：見類別說明。</summary>
    private static void AllowanceAfterSettlement(DemoPlan plan, DemoRecord bank, DemoRecord customer, DateOnly start)
    {
        var at = plan.At(start);
        var invoice = plan.Create("acc-sinv", at, Manager, "讓價示範發票 建立", ctx =>
        {
            var a = ctx.Accounting!;
            return new CreateRecordRequest(a.Ids.ModuleKeys["sinv"],
                a.Values("sinv", ("customer", customer.Id), ("invoiceDate", Iso(start)), ("remark", SettlementRemark)),
                Details: new Dictionary<string, List<DetailRowInput>>
                {
                    [a.Ids.ModuleKeys["sinv-line"]] = [new DetailRowInput(null, a.Values("sinv-line", ("itemName", "年度維護服務"), ("qty", 1m), ("price", 10_000m)), null)]
                });
        });
        Issue(plan, invoice, plan.At(start, at), "sinv", "讓價示範發票", SettlementInvoiceNo);

        var paidDate = start.AddDays(1);
        var paidAt = plan.At(paidDate);
        var paid = Receipt(plan, paidAt, paidDate, bank, invoice, 0, SettlementReceiptRemark, open => open);
        Post(plan, paid, plan.At(paidDate, paidAt), SettlementReceiptRemark);

        var allowanceDate = paidDate.AddDays(1);
        var allowanceAt = plan.At(allowanceDate);
        var allowance = plan.Create("acc-sallow", allowanceAt, Manager, "讓價示範 價格折讓 建立", ctx =>
        {
            var a = ctx.Accounting!;
            return new CreateRecordRequest(a.Ids.ModuleKeys["sallow"],
                a.Values("sallow", ("allowanceDate", Iso(allowanceDate)), ("invoice", invoice.Id), ("certNo", SettlementCertNo), ("certReturned", true),
                    ("remark", "付款後議定讓價")),
                Details: new Dictionary<string, List<DetailRowInput>>
                {
                    [a.Ids.ModuleKeys["sallow-line"]] = [new DetailRowInput(null, a.Values("sallow-line",
                        ("sinvLine", invoice.DetailRows[a.Ids.ModuleKeys["sinv-line"]][0].Id), ("kind", a.Opt("sallow-line", "price")), ("qty", 0),
                        ("discount", SettlementAllowance)), null)]
                });
        });
        Issue(plan, allowance, plan.At(allowanceDate, allowanceAt), "sallow", "讓價示範折讓", null);

        var refundDate = allowanceDate.AddDays(1);
        var refundAt = plan.At(refundDate);
        var refund = Receipt(plan, refundAt, refundDate, bank, invoice, 0, RefundRemark, _ => -RefundAmount);
        Post(plan, refund, plan.At(refundDate, refundAt), RefundRemark);
    }

    /// <summary>收款（s3c5）：見類別說明。金額依發票當下的未收金額算（發票金額由出貨示範的價格決定）。</summary>
    private static void Receipts(DemoPlan plan, DemoRecord bank, DemoRecord monthly, DateTime monthlyAt, DemoRecord returned, DateTime returnedAt)
    {
        // 部分收款（扣手續費）→ 收足 → 已結清；出納勾對第一筆
        var firstDate = DateOnly.FromDateTime(monthlyAt).AddDays(3);
        var firstAt = plan.At(firstDate);
        var first = Receipt(plan, firstAt, firstDate, bank, monthly, ReceiptFee, FirstReceiptRemark, _ => FirstReceipt);
        Post(plan, first, plan.At(firstDate, firstAt), FirstReceiptRemark);
        var secondDate = firstDate.AddDays(3);
        var secondAt = plan.At(secondDate);
        var second = Receipt(plan, secondAt, secondDate, bank, monthly, 0, SecondReceiptRemark, open => open);
        Post(plan, second, plan.At(secondDate, secondAt), SecondReceiptRemark);
        var reconcileAt = plan.At(secondDate.AddDays(1));
        var entry = plan.Adopt("acc-bank-entry", reconcileAt, Manager, "銀行收支 月結第一筆 接手",
            async (ctx, ct) =>
            {
                // 銀行收支的摘要是傳票摘要，即收款單號
                var got = await ctx.Sender.Send(new GetRecordRequest(first.Id), ct);
                return got.IsSuccess
                    ? await FindAsync(ctx.Accounting!, "bank-entry", "summary", ((DynamicRecordResponse)got.Data!).Values[ctx.Accounting!.Key("receipt.no")]!.Value.GetString()!, ct)
                    : got;
            });
        plan.Update(entry, plan.At(secondDate.AddDays(1), reconcileAt), Manager, "銀行收支 月結第一筆 勾對", (ctx, r) => new UpdateRecordRequest(r.Id,
            ctx.Accounting!.Values("bank-entry", ("reconciled", true), ("reconciledDate", Iso(secondDate.AddDays(1))), ("statementRef", "對帳單第 2 頁")), r.RowVersion));

        // 銷退示範發票：收足後取消（回到已開立），再留一張超收的草稿
        var date = DateOnly.FromDateTime(returnedAt).AddDays(2);
        var wrongAt = plan.At(date);
        var wrong = Receipt(plan, wrongAt, date, bank, returned, 0, CancelledReceiptRemark, open => open);
        var postAt = plan.At(date, wrongAt);
        Post(plan, wrong, postAt, CancelledReceiptRemark);
        var cancelAt = plan.At(date, postAt);
        plan.Update(wrong, cancelAt, Manager, $"收款 {CancelledReceiptRemark} 取消",
            (ctx, r) => new UpdateRecordRequest(r.Id, ctx.Accounting!.Values("receipt", ("status", ctx.Accounting.Opt("receipt", "cancelled"))), r.RowVersion));
        Receipt(plan, plan.At(date, cancelAt), date, bank, returned, 0, OverReceiptRemark, open => open + OverBy);
    }

    /// <summary>進項發票、進貨折讓、付款（s3c6）：見類別說明。庫存或採購沒開、或第 4 張採購單沒到貨時只做房租發票。</summary>
    private static void PurchaseInvoices(DemoPlan plan, DemoRecord bank, DemoRecord rent)
    {
        var today = plan.Today;
        var suppliers = MasterScenario.ForApp(plan, DemoCatalog.PurchaseAppId).Where(p => (string?)p.Facts["role"] == "supplier").ToList();
        if (suppliers.Count == 0) return;

        // 房租：5 天前登錄、直接選租金支出科目，留著未付（應付帳齡）；同號碼的草稿入帳會被擋
        var rentDate = today.AddDays(-5);
        var rentAt = plan.At(rentDate);
        var landlord = suppliers[^1];
        var rentInvoice = plan.Create("acc-pinv", rentAt, Manager, "房租進項發票 建立", ctx =>
        {
            var a = ctx.Accounting!;
            return new CreateRecordRequest(a.Ids.ModuleKeys["pinv"],
                a.Values("pinv", ("supplier", landlord.Id), ("invoiceDate", Iso(rentDate)), ("remark", RentRemark)),
                Details: new Dictionary<string, List<DetailRowInput>>
                {
                    [a.Ids.ModuleKeys["pinv-line"]] = [new DetailRowInput(null, a.Values("pinv-line", ("itemName", "店面房租"), ("qty", 1m), ("price", 30_000m), ("account", rent.Id)), null)]
                });
        });
        rentAt = plan.At(rentDate, rentAt);
        PostPurchase(plan, rentInvoice, rentAt, "房租進項發票", RentInvoiceNo);
        rentAt = plan.At(rentDate, rentAt);
        plan.Create("acc-pinv", rentAt, Manager, "同號碼示範進項發票 建立", ctx =>
        {
            var a = ctx.Accounting!;
            return new CreateRecordRequest(a.Ids.ModuleKeys["pinv"],
                a.Values("pinv", ("supplier", landlord.Id), ("invoiceDate", Iso(rentDate)), ("remark", DuplicateRemark)),
                Details: new Dictionary<string, List<DetailRowInput>>
                {
                    [a.Ids.ModuleKeys["pinv-line"]] = [new DetailRowInput(null, a.Values("pinv-line", ("itemName", "店面房租"), ("qty", 1m), ("price", 30_000m), ("account", rent.Id)), null)]
                });
        });
        Payment(plan, plan.At(rentDate, rentAt), rentDate, bank, rentInvoice, 0, OverPaymentRemark, open => open + OverBy);

        // 到貨轉進項發票 → 進貨折讓（讓價）→ 付清（少付）
        if (plan.Records.GetValueOrDefault("inv-receipt", []).FirstOrDefault(r => (string?)r.Facts.GetValueOrDefault("label") == BilledReceiptLabel) is not { } receipt)
            return;
        var spec = PurchaseScenario.Pos[3];
        var invoiceDate = receipt.Date.AddDays(2);
        var at = plan.At(invoiceDate);
        var invoice = plan.Convert("acc-pinv", at, Manager, "到貨 轉進項發票", ctx => new ConvertRecordRequest(receipt.Id, "acc-receipt-to-pinv", null,
            ctx.Accounting!.Values("pinv", ("invoiceDate", Iso(invoiceDate)), ("remark", "第 4 張採購單第 1 批到貨")),
            [.. receipt.DetailRows[ctx.Inventory!.Ids.ModuleKeys["receipt-line"]].Select((l, k) => new ConvertLineInput(l.Id, spec.Lines[k].Qty * spec.Receipts[0][k] / 100))]));
        at = plan.At(invoiceDate, at);
        PostPurchase(plan, invoice, at, "到貨進項發票", ReceiptInvoiceNo);

        var allowanceDate = invoiceDate.AddDays(1);
        var allowanceAt = plan.At(allowanceDate);
        var allowance = plan.Create("acc-pallow", allowanceAt, Manager, "到貨讓價 進貨折讓 建立", ctx =>
        {
            var a = ctx.Accounting!;
            var line = invoice.DetailRows[a.Ids.ModuleKeys["pinv-line"]][0].Id;
            return new CreateRecordRequest(a.Ids.ModuleKeys["pallow"],
                a.Values("pallow", ("invoice", invoice.Id), ("allowanceDate", Iso(allowanceDate)), ("remark", "供應商讓價")),
                Details: new Dictionary<string, List<DetailRowInput>>
                {
                    [a.Ids.ModuleKeys["pallow-line"]] = [new DetailRowInput(null, a.Values("pallow-line", ("pinvLine", line), ("kind", a.Opt("pallow-line", "price")),
                        ("qty", 0m), ("discount", PurchaseAllowance)), null)]
                });
        });
        allowanceAt = plan.At(allowanceDate, allowanceAt);
        plan.Update(allowance, allowanceAt, Manager, "到貨讓價 進貨折讓 開立",
            (ctx, r) => new UpdateRecordRequest(r.Id, ctx.Accounting!.Values("pallow", ("status", ctx.Accounting.Opt("pallow", "issued"))), r.RowVersion));

        var payDate = allowanceDate.AddDays(2);
        var payAt = plan.At(payDate);
        var paid = Payment(plan, payAt, payDate, bank, invoice, PaymentShortfall, PaidRemark, open => open);
        var paidAt = plan.At(payDate, payAt);
        plan.Update(paid, paidAt, Manager, $"付款 {PaidRemark} 付款",
            (ctx, r) => new UpdateRecordRequest(r.Id, ctx.Accounting!.Values("payment", ("status", ctx.Accounting.Opt("payment", "paid"))), r.RowVersion));

        // 付清（已結清）後供應商再讓價：溢付（ac2r）
        var lateDate = payDate.AddDays(1) < today ? payDate.AddDays(1) : payDate;
        var lateAt = plan.At(lateDate, paidAt);
        var late = plan.Create("acc-pallow", lateAt, Manager, "付清後讓價 進貨折讓 建立", ctx =>
        {
            var a = ctx.Accounting!;
            return new CreateRecordRequest(a.Ids.ModuleKeys["pallow"],
                a.Values("pallow", ("invoice", invoice.Id), ("allowanceDate", Iso(lateDate)), ("remark", LatePurchaseRemark)),
                Details: new Dictionary<string, List<DetailRowInput>>
                {
                    [a.Ids.ModuleKeys["pallow-line"]] = [new DetailRowInput(null, a.Values("pallow-line",
                        ("pinvLine", invoice.DetailRows[a.Ids.ModuleKeys["pinv-line"]][0].Id), ("kind", a.Opt("pallow-line", "price")),
                        ("qty", 0m), ("discount", LatePurchaseAllowance)), null)]
                });
        });
        plan.Update(late, plan.At(lateDate, lateAt), Manager, "付清後讓價 進貨折讓 開立",
            (ctx, r) => new UpdateRecordRequest(r.Id, ctx.Accounting!.Values("pallow", ("status", ctx.Accounting.Opt("pallow", "issued"))), r.RowVersion));
    }

    /// <summary>會計主管（兼出納）建一張沖一張進項發票的付款單草稿；amount 由發票當下的未付金額算出。</summary>
    private static DemoRecord Payment(DemoPlan plan, DateTime at, DateOnly date, DemoRecord bank, DemoRecord invoice, decimal shortfall, string remark,
        Func<decimal, decimal> amount) =>
        plan.Adopt("acc-payment", at, Manager, $"付款 {remark} 建立", async (ctx, ct) =>
        {
            var a = ctx.Accounting!;
            var got = await ctx.Sender.Send(new GetRecordRequest(invoice.Id), ct);
            if (!got.IsSuccess) return got;
            var open = ((DynamicRecordResponse)got.Data!).Values[a.Key("pinv.openAmount")]!.Value.GetDecimal();
            var supplier = ((DynamicRecordResponse)got.Data!).Values[a.Key("pinv.supplier")]!.Value.GetInt64();
            var line = a.Values("payment-line", ("kind", a.Opt("payment-line", "invoice")), ("invoice", invoice.Id), ("amount", amount(open)));
            return await ctx.Sender.Send(new CreateRecordRequest(a.Ids.ModuleKeys["payment"],
                a.Values("payment", ("paymentDate", Iso(date)), ("supplier", supplier), ("bankAccount", bank.Id), ("shortfall", shortfall), ("remark", remark)),
                Details: new Dictionary<string, List<DetailRowInput>> { [a.Ids.ModuleKeys["payment-line"]] = [new DetailRowInput(null, line, null)] }), ct);
        });

    /// <summary>進項發票草稿轉「已入帳」（同時填發票號碼）。</summary>
    private static void PostPurchase(DemoPlan plan, DemoRecord r, DateTime at, string label, string invoiceNo) =>
        plan.Update(r, at, Manager, $"{label} 入帳", (ctx, rec) =>
        {
            var a = ctx.Accounting!;
            var values = a.Values("pinv", ("status", a.Opt("pinv", "posted")));
            values[a.Key("pinv.invoiceNo")] = System.Text.Json.JsonSerializer.SerializeToElement(invoiceNo);
            return new UpdateRecordRequest(rec.Id, values, rec.RowVersion);
        });

    /// <summary>會計主管（兼出納）建一張沖一張發票的收款單草稿；amount 由發票當下的未收金額算出。</summary>
    private static DemoRecord Receipt(DemoPlan plan, DateTime at, DateOnly date, DemoRecord bank, DemoRecord invoice, decimal fee, string remark,
        Func<decimal, decimal> amount) =>
        plan.Adopt("acc-receipt", at, Manager, $"收款 {remark} 建立", async (ctx, ct) =>
        {
            var a = ctx.Accounting!;
            var got = await ctx.Sender.Send(new GetRecordRequest(invoice.Id), ct);
            if (!got.IsSuccess) return got;
            var open = ((DynamicRecordResponse)got.Data!).Values[a.Key("sinv.openAmount")]!.Value.GetDecimal();
            var customer = ((DynamicRecordResponse)got.Data!).Values[a.Key("sinv.customer")]!.Value.GetInt64();
            var line = a.Values("receipt-line", ("kind", a.Opt("receipt-line", "invoice")), ("invoice", invoice.Id), ("amount", amount(open)));
            return await ctx.Sender.Send(new CreateRecordRequest(a.Ids.ModuleKeys["receipt"],
                a.Values("receipt", ("receiptDate", Iso(date)), ("customer", customer), ("bankAccount", bank.Id), ("fee", fee), ("remark", remark)),
                Details: new Dictionary<string, List<DetailRowInput>> { [a.Ids.ModuleKeys["receipt-line"]] = [new DetailRowInput(null, line, null)] }), ct);
        });

    private static void Post(DemoPlan plan, DemoRecord receipt, DateTime at, string remark) =>
        plan.Update(receipt, at, Manager, $"收款 {remark} 過帳",
            (ctx, r) => new UpdateRecordRequest(r.Id, ctx.Accounting!.Values("receipt", ("status", ctx.Accounting.Opt("receipt", "posted"))), r.RowVersion));

    /// <summary>草稿轉「已開立」（同時填發票號碼；折讓不填）。</summary>
    private static void Issue(DemoPlan plan, DemoRecord r, DateTime at, string module, string label, string? invoiceNo) =>
        plan.Update(r, at, Manager, $"{label} 開立", (ctx, rec) =>
        {
            var a = ctx.Accounting!;
            var values = a.Values(module, ("status", a.Opt(module, "issued")));
            if (invoiceNo is not null) values[a.Key($"{module}.invoiceNo")] = System.Text.Json.JsonSerializer.SerializeToElement(invoiceNo);
            return new UpdateRecordRequest(rec.Id, values, rec.RowVersion);
        });

    /// <summary>會計人員建手動傳票（分錄摘要同表頭）；post 為 true 時同日稍晚過帳。</summary>
    private static void Journal(DemoPlan plan, DateOnly date, string kind, string summary, bool post, params Row[] rows)
    {
        var at = plan.At(date);
        var journal = plan.Create("acc-journal", at, Clerk, $"手動傳票 {summary} 建立", ctx =>
        {
            var a = ctx.Accounting!;
            var lines = rows.Select(r =>
            {
                var values = a.Values("journal-line", ("account", r.Account.Id), ("debit", r.Debit), ("credit", r.Credit));
                if (r.Bank is { } bank) values[a.Key("journal-line.bankAccount")] = System.Text.Json.JsonSerializer.SerializeToElement(bank.Id);
                return new DetailRowInput(null, values, null);
            }).ToList();
            return new CreateRecordRequest(a.Ids.ModuleKeys["journal"],
                a.Values("journal", ("journalDate", Iso(date)), ("kind", a.Opt("journal", kind)), ("summary", summary)),
                Details: new Dictionary<string, List<DetailRowInput>> { [a.Ids.ModuleKeys["journal-line"]] = lines });
        });
        if (!post) return;
        plan.Update(journal, plan.At(date, at), Clerk, $"手動傳票 {summary} 過帳",
            (ctx, r) => new UpdateRecordRequest(r.Id, ctx.Accounting!.Values("journal", ("status", ctx.Accounting.Opt("journal", "posted"))), r.RowVersion));
    }

    private static async Task<ServiceResult> FindAsync(DemoContext app, string module, string field, string value, CancellationToken ct)
    {
        var page = await app.Sender.Send(new GetPagedRecordsRequest(app.Ids.ModuleKeys[module], 1, PagedRequest.MaxPagesSize, null, [], [], null), ct);
        if (!page.IsSuccess) return page;
        var key = app.Key($"{module}.{field}");
        var found = ((PagedResponse<DynamicRecordResponse>)page.Data!).Items
            .FirstOrDefault(r => r.Values.TryGetValue(key, out var v) && v?.GetString() == value);
        return found is null ? ServiceResult.NotFound(MessageRef.Literal($"找不到 {module} {value}")) : ServiceResult.Success(found);
    }
}
