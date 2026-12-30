using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Dynamic.ConversionService.Data;
using DynamicModules.Application.Dynamic.ConversionService.Queries.GetRecordConversions;
using DynamicModules.Application.Dynamic.DemoService;
using DynamicModules.Application.Dynamic.DemoService.Scenarios;
using DynamicModules.Application.Dynamic.PeriodLockService;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord;
using DynamicModules.Application.Dynamic.ReportService.Data;
using DynamicModules.Application.Dynamic.ReportService.Queries.RunReport;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Reports;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.ApplicationTests.Dynamic.Demo;

/// <summary>
/// Demo 的會計帳務（s3c 會計設計 §15 的 s3c2 部分；今天 2026-11-05）：9 月 1 日期初開帳、9 月與 10 月的現銷、租金、薪資、轉帳與月底調整、
/// 11 月 4 日一筆現銷與一張借貸不平衡的草稿；會計期間鎖到 9/30。數字回頭核對 T-RP1～T-RP3、T-BK4。
/// s3c4 起 10 月另有一張月結發票、一張出貨轉的發票與它的退貨折讓、一張服務發票（都是本位幣、外加稅），金額以營業稅明細帳核對。
/// s3c5 起月結發票分兩次收足（第一筆扣手續費 30）、銷退示範發票收足後取消收款、另有一張超收的草稿；收款都進備用戶。
/// s3c6 起 10 月另有一張到貨轉的進項發票、它的進貨折讓（讓價）與付清的付款單（少付 100，付款進備用戶），10/31 一張未付的房租進項發票，
/// 一張超付的付款單草稿與一張同號碼示範的進項發票草稿。
/// ac2r 起 10 月另有「讓價示範」發票：收足後開價格折讓 500（溢收）、退款 300 已過帳；到貨進項發票付清後再開一張進貨折讓（溢付 210）。
/// </summary>
[Collection(DemoGeneratedCollection.Name)]
public class AccountingScenarioTests(DemoGeneratedFixture fx)
{
    private const string Journal = "acc-journal";
    private static readonly DateOnly LockedThrough = new(2026, 9, 30);

    private async Task<ReportResult> RunAsync(string name, string user = "manager01")
    {
        var id = (await fx.Host.Db.Context.Set<Report>().AsNoTracking().ToListAsync()).Single(r => r.NameI18n.Resolve("zh-TW") == name).Id;
        var result = (ReportResult)(await fx.As(user, new RunReportRequest(id, null, "zh-TW"))).Data!;
        result.State.Should().Be("ok", $"{name}：{result.Message}");
        return result;
    }

    [Fact]
    public async Task TrialBalance_Balances_AndStatementsTieOut()
    {
        fx.Generated();
        var tb = await RunAsync("試算表");
        tb.Total!["debit"].Should().Be(tb.Total["credit"]);
        tb.Total["debit"].Should().Be(80_000, "11 月只有一筆過帳的現銷");
        (tb.Total["closing"] ?? 0).Should().Be(0);

        // 10 月的銷項發票與折讓：收入（含銷貨退回）＝ 未稅合計，應收＝未稅加稅額（本位幣沒有匯差尾差）
        var (net, tax) = await VatTotalsAsync("銷項");
        net.Should().BeGreaterThan(0, "10 月有三張發票、一張折讓");
        // 進項：費用（進貨、房租）＝ 未稅合計；進項稅額是資產；付清的到貨發票扣少付後從存款付出，房租 31,500 仍是應付
        var (pNet, pTax) = await VatTotalsAsync("進項");
        pNet.Should().BeGreaterThan(30_000, "到貨發票減讓價，加房租 30,000");
        const decimal RentPayable = 31_500;
        var paidOut = pNet + pTax + PurchaseOverpaid - RentPayable - AccountingScenario.PaymentShortfall;   // 付清後才折讓，多付的錢已經出去
        var income = (await RunAsync("損益表")).Statement!.Lines.ToDictionary(l => l.Id);
        income["rev"].Values[0].Should().Be(80_000);
        income["rev"].Values[1].Should().Be(335_000 + net, "本年累計：9、10、11 月現銷加 10 月發票減折讓");
        income["net"].Values[1].Should().Be(335_000 + net - 90_000 - 60_000 - 120_000 - AccountingScenario.ReceiptFee - pNet + AccountingScenario.PaymentShortfall,
            "收款手續費；進項費用；少付記進貨折讓");

        var balance = (await RunAsync("資產負債表")).Statement!.Lines.ToDictionary(l => l.Id);
        balance["assets"].Values[0].Should().Be(855_000 + 300_000 + 10_000 + 210_000 + net + tax - AccountingScenario.ReceiptFee + pTax - paidOut,
            "應收帳款收成存款，扣手續費；進項稅額，付款付出的存款");
        balance["totalLe"].Values[0].Should().Be(1_375_000 + net + tax - AccountingScenario.ReceiptFee + RentPayable - PurchaseOverpaid - pNet + AccountingScenario.PaymentShortfall,
            "銷項稅額、應付房租與本期損益");
        balance["diff"].Values[0].Should().Be(0);
    }

    private const decimal PurchaseOverpaid = 210;

    private async Task<(decimal Net, decimal Tax)> VatTotalsAsync(string direction)
    {
        var (netKey, taxKey) = (await fx.Key("acc-vat", "本位幣未稅金額"), await fx.Key("acc-vat", "本位幣稅額"));
        var (dirKey, dir) = (await fx.Key("acc-vat", "方向"), await fx.Opt("acc-vat", "方向", direction));
        var rows = (await fx.Records("acc-vat")).Where(r => DemoGeneratedFixture.Text(r, dirKey) == dir).ToList();
        return (rows.Sum(r => r.Values[netKey]!.Value.GetDecimal()), rows.Sum(r => r.Values[taxKey]!.Value.GetDecimal()));
    }

    [Fact]
    public async Task SalesInvoices_MonthlyAndReturnAllowance_AreIssued()
    {
        fx.Generated();
        var (no, status) = (await fx.Key("acc-sinv", "發票號碼"), await fx.Key("acc-sinv", "狀態"));
        var issued = await fx.Opt("acc-sinv", "狀態", "已開立");
        var invoices = await fx.Records("acc-sinv");
        invoices.Select(r => DemoGeneratedFixture.Text(r, no)).Should().BeEquivalentTo([AccountingScenario.MonthlyInvoiceNo, AccountingScenario.ReturnInvoiceNo, AccountingScenario.ServiceInvoiceNo,
            AccountingScenario.SettlementInvoiceNo]);
        var settled = await fx.Opt("acc-sinv", "狀態", "已結清");
        invoices.Should().OnlyContain(r => DemoGeneratedFixture.Text(r, status) ==
                (DemoGeneratedFixture.Text(r, no) == AccountingScenario.MonthlyInvoiceNo || DemoGeneratedFixture.Text(r, no) == AccountingScenario.SettlementInvoiceNo ? settled : issued),
            "月結發票與讓價示範發票已收齊，其他仍是已開立");
        var monthly = invoices.Single(r => DemoGeneratedFixture.Text(r, no) == AccountingScenario.MonthlyInvoiceNo);
        var full = (DynamicRecordResponse)(await fx.As("admin", new GetRecordRequest(monthly.Id))).Data!;
        full.Details!.Values.Single().Should().HaveCount(4, "月結發票一次挑兩張出貨單各兩列");
        (await fx.Records("acc-sallow")).Should().HaveCount(3, "銷退示範的退貨折讓與價格折讓（fl1）、讓價示範的價格折讓（ac2r）");
        (await fx.Records("acc-vat")).Should().HaveCount(7 + 4, "四張發票、三張折讓各記一筆營業稅明細；進項兩張發票、兩張進貨折讓");
    }

    /// <summary>fl1：退貨折讓開立後由會計人員補勾證明單已收回（入帳後仍可補）；價格折讓的證明單沒寄回，401 顯示 1 筆未收回。</summary>
    [Fact]
    public async Task AllowanceCertificates_OneTickedAfterIssue_401CountsTheOther()
    {
        fx.Generated();
        var (certNo, returned, remark) = (await fx.Key("acc-sallow", "折讓證明單號碼"), await fx.Key("acc-sallow", "證明單已收回"), await fx.Key("acc-sallow", "備註"));
        var allowances = await fx.Records("acc-sallow");
        var ticked = allowances.Single(r => DemoGeneratedFixture.Text(r, certNo) == AccountingScenario.ReturnAllowanceCertNo);
        ticked.Values[returned]!.Value.GetBoolean().Should().BeTrue("開立後補勾");
        var open = allowances.Single(r => DemoGeneratedFixture.Text(r, remark) == AccountingScenario.PriceAllowanceRemark);
        (open.Values.GetValueOrDefault(returned) is { ValueKind: System.Text.Json.JsonValueKind.True }).Should().BeFalse();
        var id = (await fx.Host.Db.Context.Set<Report>().AsNoTracking().ToListAsync()).Single(r => r.NameI18n.Resolve("zh-TW") == "營業稅申報彙總（401 對照）").Id;
        var report = (ReportResult)(await fx.As("manager01", new RunReportRequest(id, new ReportDateRange("lastDays", 365), "zh-TW"))).Data!;
        var pending = report.Statement!.Lines.Single(l => l.Id == "certPending");
        pending.Values[0].Should().Be(1, "只有價格折讓的證明單未收回");
    }

    [Fact]
    public async Task BankBalance_BookEqualsReconciledPlusOpenItems()
    {
        fx.Generated();
        var row = (await RunAsync("銀行對帳餘額")).Groups!.Single(g => g.GroupLabels[0] == AccountingScenario.MainBank).Values;
        (row["book"], row["reconciled"], row["openIn"], row["openOut"]).Should().Be((855_000m, -30_000m, 1_135_000m, 250_000m));
        row["book"].Should().Be(row["reconciled"] + row["openIn"] - row["openOut"]);
    }

    [Fact]
    public async Task AccountingPeriod_LockedThroughSeptember_WritesIntoItAreRejected()
    {
        fx.Generated();
        using (ActingScope.Begin("ops01"))
        {
            var group = ((PeriodLockListResponse)(await fx.Host.Send(new ListPeriodLocksRequest())).Data!).Groups.Single(g => g.Code == "acc-period");
            group.LockedThrough.Should().Be(LockedThrough);
        }

        await using var host = await DemoSnapshot.CreateHostAsync();
        var date = await fx.Key(Journal, "入帳日期");
        var summary = await fx.Key(Journal, "摘要");
        using var _ = ActingScope.Begin(AccountingScenario.Clerk);
        var created = await host.Send(new CreateRecordRequest(Journal, new()
        {
            [date] = JsonSerializer.SerializeToElement("2026-09-20"), [summary] = JsonSerializer.SerializeToElement("補記 9 月")
        }));
        created.IsSuccess.Should().BeFalse("9 月已鎖定");
        (created.Message + string.Join(";", created.Errors.SelectMany(e => e.Value))).Should().Contain("會計期間");
    }

    [Fact]
    public async Task UnbalancedDraft_StaysDraft_PostingIsRejected_InactiveAccountExists()
    {
        fx.Generated();
        var summary = await fx.Key(Journal, "摘要");
        var draft = (await fx.Records(Journal)).Single(r => DemoGeneratedFixture.Text(r, summary) == AccountingScenario.UnbalancedSummary);
        DemoGeneratedFixture.Text(draft, await fx.Key(Journal, "狀態")).Should().Be(await fx.Opt(Journal, "狀態", "草稿"));

        var status = await fx.Key(Journal, "狀態");
        var posted = await fx.Opt(Journal, "狀態", "已過帳");
        await using var host = await DemoSnapshot.CreateHostAsync();
        using (ActingScope.Begin(AccountingScenario.Clerk))
        {
            var post = await host.Send(new UpdateRecordRequest(draft.Id,
                new() { [status] = JsonSerializer.SerializeToElement(posted) }, draft.RowVersion));
            post.IsSuccess.Should().BeFalse();
            string.Join(";", post.Errors.SelectMany(e => e.Value)).Should().Contain("借方合計要等於貸方合計");
        }

        var code = await fx.Key("acc-account", "科目代號");
        var active = await fx.Key("acc-account", "啟用");
        var retired = (await fx.Records("acc-account")).Single(r => DemoGeneratedFixture.Text(r, code) == "6189");
        retired.Values[active]!.Value.GetBoolean().Should().BeFalse("停用科目在挑選清單看不到");
    }

    [Fact]
    public async Task VouchersAndBankEntries_AreSystemCreated_OneReconciled()
    {
        fx.Generated();
        (await fx.Records("acc-voucher")).Should().HaveCount(1 + 2 * 5 + 1 + 7 + 6 + 5,
            "期初＋兩個月各五張＋本月一張＋10 月四張發票與三張折讓＋五張過帳的收款（含退款）與一張取消的沖銷＋兩張進項發票、兩張進貨折讓、一張付款；草稿不產生傳票");
        var reconciled = await fx.Key("acc-bank-entry", "已對帳");
        var entries = await fx.Records("acc-bank-entry");
        entries.Where(e => e.Values.GetValueOrDefault(reconciled) is { ValueKind: JsonValueKind.True }).Should().HaveCount(2, "上上月租金、月結第一筆收款");
    }

    /// <summary>§15 成功路徑 2 與失敗分支：月結發票收足後已結清；取消收款的發票回到已開立；超收的草稿過帳被擋（409）。</summary>
    [Fact]
    public async Task Receipts_SettleTheMonthlyInvoice_CancelReopens_OverReceiptIsBlocked()
    {
        fx.Generated();
        const string Receipt = "acc-receipt";
        var (no, status, open) = (await fx.Key("acc-sinv", "發票號碼"), await fx.Key("acc-sinv", "狀態"), await fx.Key("acc-sinv", "未收金額"));
        var invoices = (await fx.Records("acc-sinv")).ToDictionary(r => DemoGeneratedFixture.Text(r, no)!);
        DemoGeneratedFixture.Text(invoices[AccountingScenario.MonthlyInvoiceNo], status).Should().Be(await fx.Opt("acc-sinv", "狀態", "已結清"));
        invoices[AccountingScenario.MonthlyInvoiceNo].Values[open]!.Value.GetDecimal().Should().Be(0);
        DemoGeneratedFixture.Text(invoices[AccountingScenario.ReturnInvoiceNo], status).Should().Be(await fx.Opt("acc-sinv", "狀態", "已開立"), "收款取消後回到已開立");
        invoices[AccountingScenario.ReturnInvoiceNo].Values[open]!.Value.GetDecimal().Should().BeGreaterThan(0);

        var (remark, rStatus) = (await fx.Key(Receipt, "備註"), await fx.Key(Receipt, "狀態"));
        var receipts = (await fx.Records(Receipt)).ToDictionary(r => DemoGeneratedFixture.Text(r, remark)!);
        receipts.Keys.Should().BeEquivalentTo([AccountingScenario.FirstReceiptRemark, AccountingScenario.SecondReceiptRemark,
            AccountingScenario.CancelledReceiptRemark, AccountingScenario.OverReceiptRemark,
            AccountingScenario.SettlementReceiptRemark, AccountingScenario.RefundRemark]);
        DemoGeneratedFixture.Text(receipts[AccountingScenario.CancelledReceiptRemark], rStatus).Should().Be(await fx.Opt(Receipt, "狀態", "已取消"));
        var over = receipts[AccountingScenario.OverReceiptRemark];
        DemoGeneratedFixture.Text(over, rStatus).Should().Be(await fx.Opt(Receipt, "狀態", "草稿"));

        var posted = await fx.Opt(Receipt, "狀態", "已過帳");
        await using var host = await DemoSnapshot.CreateHostAsync();
        using var _ = ActingScope.Begin(AccountingScenario.Manager);
        var post = await host.Send(new UpdateRecordRequest(over.Id, new() { [rStatus] = JsonSerializer.SerializeToElement(posted) }, over.RowVersion));
        post.IsSuccess.Should().BeFalse("超過發票未收金額");
        post.IsConflict.Should().BeTrue(post.Message);
        post.Message.Should().Contain("上限");
    }

    /// <summary>ac2r 設計 §13.3：已結清的發票開折讓成為溢收、退一部分；再退超過剩下的溢收與取消原收款都被擋。進項付清後折讓成為溢付。</summary>
    [Fact]
    public async Task AllowanceAfterSettlement_OverpaidShown_RefundBounded_OriginalReceiptKept()
    {
        fx.Generated();
        const string Receipt = "acc-receipt";
        var (no, status, overpaid) = (await fx.Key("acc-sinv", "發票號碼"), await fx.Key("acc-sinv", "狀態"), await fx.Key("acc-sinv", "溢收金額"));
        var invoice = (await fx.Records("acc-sinv")).Single(r => DemoGeneratedFixture.Text(r, no) == AccountingScenario.SettlementInvoiceNo);
        DemoGeneratedFixture.Text(invoice, status).Should().Be(await fx.Opt("acc-sinv", "狀態", "已結清"));
        invoice.Values[overpaid]!.Value.GetDecimal().Should().Be(200, "溢收 500，退款 300 後剩 200");

        var (pNo, pOverpaid) = (await fx.Key("acc-pinv", "發票號碼"), await fx.Key("acc-pinv", "溢付金額"));
        var pinv = (await fx.Records("acc-pinv")).Single(r => DemoGeneratedFixture.Text(r, pNo) == AccountingScenario.ReceiptInvoiceNo);
        pinv.Values[pOverpaid]!.Value.GetDecimal().Should().Be(PurchaseOverpaid);

        var (remark, rStatus) = (await fx.Key(Receipt, "備註"), await fx.Key(Receipt, "狀態"));
        var receipts = (await fx.Records(Receipt)).ToDictionary(r => DemoGeneratedFixture.Text(r, remark)!);
        DemoGeneratedFixture.Text(receipts[AccountingScenario.RefundRemark], rStatus).Should().Be(await fx.Opt(Receipt, "狀態", "已過帳"));

        var original = receipts[AccountingScenario.SettlementReceiptRemark];
        var cancelled = await fx.Opt(Receipt, "狀態", "已取消");
        await using var host = await DemoSnapshot.CreateHostAsync();
        using var _ = ActingScope.Begin(AccountingScenario.Manager);
        var cancel = await host.Send(new UpdateRecordRequest(original.Id, new() { [rStatus] = JsonSerializer.SerializeToElement(cancelled) }, original.RowVersion));
        cancel.IsSuccess.Should().BeFalse("已經退過款，原收款不能直接取消");
        string.Join(";", cancel.Errors.SelectMany(e => e.Value)).Should().Contain("請先取消退款或抵用的收款單");
    }

    /// <summary>§15 成功路徑 4 與失敗分支（s3c6）：到貨轉的進項發票付清後已結清；房租發票未付；超付、同號碼入帳都被擋。</summary>
    [Fact]
    public async Task PurchaseInvoices_PaidAndOpen_FailureBranchesAreBlocked()
    {
        fx.Generated();
        const string Pinv = "acc-pinv", Payment = "acc-payment";
        var (no, status, open, remark) = (await fx.Key(Pinv, "發票號碼"), await fx.Key(Pinv, "狀態"), await fx.Key(Pinv, "未付金額"), await fx.Key(Pinv, "備註"));
        var invoices = await fx.Records(Pinv);
        var byNo = invoices.Where(r => DemoGeneratedFixture.Text(r, no) is not null).ToDictionary(r => DemoGeneratedFixture.Text(r, no)!);
        byNo.Keys.Should().BeEquivalentTo([AccountingScenario.ReceiptInvoiceNo, AccountingScenario.RentInvoiceNo]);
        DemoGeneratedFixture.Text(byNo[AccountingScenario.ReceiptInvoiceNo], status).Should().Be(await fx.Opt(Pinv, "狀態", "已結清"), "付清（含少付）自動轉已結清");
        DemoGeneratedFixture.Text(byNo[AccountingScenario.RentInvoiceNo], status).Should().Be(await fx.Opt(Pinv, "狀態", "已入帳"));
        byNo[AccountingScenario.RentInvoiceNo].Values[open]!.Value.GetDecimal().Should().Be(31_500);
        (await fx.Records("acc-pallow")).Should().HaveCount(2, "到貨發票付款前的讓價折讓、付清後再開的一張");

        var (pRemark, pStatus) = (await fx.Key(Payment, "備註"), await fx.Key(Payment, "狀態"));
        var payments = (await fx.Records(Payment)).ToDictionary(r => DemoGeneratedFixture.Text(r, pRemark)!);
        payments.Keys.Should().BeEquivalentTo([AccountingScenario.PaidRemark, AccountingScenario.OverPaymentRemark]);
        DemoGeneratedFixture.Text(payments[AccountingScenario.PaidRemark], pStatus).Should().Be(await fx.Opt(Payment, "狀態", "已付款"));

        var (paid, postedInvoice) = (await fx.Opt(Payment, "狀態", "已付款"), await fx.Opt(Pinv, "狀態", "已入帳"));
        await using var host = await DemoSnapshot.CreateHostAsync();
        using var _ = ActingScope.Begin(AccountingScenario.Manager);
        var over = payments[AccountingScenario.OverPaymentRemark];
        var pay = await host.Send(new UpdateRecordRequest(over.Id, new() { [pStatus] = JsonSerializer.SerializeToElement(paid) }, over.RowVersion));
        pay.IsConflict.Should().BeTrue("超過發票未付金額：" + pay.Message);
        pay.Message.Should().Contain("上限");

        var duplicate = invoices.Single(r => DemoGeneratedFixture.Text(r, remark) == AccountingScenario.DuplicateRemark);
        await using var host2 = await DemoSnapshot.CreateHostAsync(); // 被擋的寫入會留下追蹤中的實體，下一筆另開一份
        var post = await host2.Send(new UpdateRecordRequest(duplicate.Id, new()
        {
            [status] = JsonSerializer.SerializeToElement(postedInvoice),
            [no] = JsonSerializer.SerializeToElement(AccountingScenario.RentInvoiceNo),
        }, duplicate.RowVersion));
        post.IsSuccess.Should().BeFalse("同供應商同號碼");
        string.Join(";", post.Errors.SelectMany(e => e.Value)).Should().Contain("這個供應商的發票號碼已登錄過");
    }

    /// <summary>
    /// s3c6 走查 9(b)：Demo 的到貨（已轉成進項發票）在會計主管與採購人員眼中仍有「進貨單轉進項發票」，
    /// 已全數開票的列剩餘量 0，轉出的發票列在已轉出單據。
    /// </summary>
    [Fact]
    public async Task ReceiptToPurchaseInvoice_ListedOnTheDemoReceipt()
    {
        fx.Generated();
        var (no, from) = (await fx.Key("acc-pinv", "發票號碼"), await fx.Key("acc-pinv", "來源進貨單"));
        var invoice = (await fx.Records("acc-pinv")).Single(r => DemoGeneratedFixture.Text(r, no) == AccountingScenario.ReceiptInvoiceNo);
        var receiptId = invoice.Values[from]!.Value is { ValueKind: JsonValueKind.Number } n ? n.GetInt64() : long.Parse(invoice.Values[from]!.Value.GetString()!);
        foreach (var user in new[] { AccountingScenario.Manager, AccountingScenario.Clerk })
        {
            var result = await fx.As(user, new GetRecordConversionsRequest(receiptId));
            result.IsSuccess.Should().BeTrue(user + "：" + result.Message);
            var c = ((List<ConversionAvailability>)result.Data!).SingleOrDefault(x => x.Key == "acc-receipt-to-pinv");
            c.Should().NotBeNull(user);
            c!.Targets.Select(t => t.Id).Should().Contain(invoice.Id, user);
            c.Lines!.Should().OnlyContain(l => l.Remaining == 0, user + "：到貨全數開票");
            c.Allowed.Should().BeTrue(user + "：" + c.Reason);
        }
    }
}
