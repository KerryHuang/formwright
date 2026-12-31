using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.AccountingRig;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// ac2r（#529，設計 2026-12-21 §4～§6、§17）：已結清發票可開折讓、溢收的退款／抵用／轉預收、結果守衛與上限拆欄、帳齡。
/// 金額以「發票 A 含稅 10,500（未稅 10,000）、價格折讓未稅 1,000 → 溢收 1,050」為主軸。分錄未經會計師確認。
/// </summary>
public abstract partial class AccountingSalesInvoiceTests
{
    private const string RefundNotReopen = "未收金額不能變成正數";

    /// <summary>開立發票的價格折讓（<paramref name="untaxed"/> 是未稅金額），回傳折讓單 Id。</summary>
    private async Task<long> PriceAllowanceAsync(World w, long invoice, decimal untaxed)
    {
        var line = Lines(w, await w.Acc.GetAsync(invoice))[0];
        var id = await AllowanceDraftAsync(w, invoice, (line, "價格折讓", 0, untaxed));
        await IssueOk(w, id, null, "sallow");
        return id;
    }

    /// <summary>退款手續費上限（§14.3 U6）：放在銀行帳戶，帳戶幣別。</summary>
    private async Task SetFeeCapAsync(AccountingRig acc, long bank, decimal? cap)
    {
        var f = await acc.F("bank");
        var current = await acc.GetAsync(bank);
        var res = await _admin.PutAsJsonAsync($"{Base}/records/{bank}",
            new { values = new Dictionary<string, object> { [f["退款手續費上限"]] = cap! }, rowVersion = current.GetProperty("rowVersion").GetString() });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await BodyOf(res));
    }

    /// <summary>收足後再折讓的溢收發票：含稅 10,500、已收 10,500、折讓 1,050 → 未收 −1,050。</summary>
    private async Task<(long Invoice, long Receipt, long Allowance)> OverpaidAsync(World w, long bank, decimal amount = 10000, decimal untaxed = 1000)
    {
        var sinv = await IssuedInvoiceAsync(w, amount);
        var receipt = await PostedReceiptAsync(w, bank, 0, 0, null, new RLine("沖發票", amount * 1.05m, sinv));
        var allowance = await PriceAllowanceAsync(w, sinv, untaxed);
        await SetFeeCapAsync(w.Acc, bank, 100);
        return (sinv, receipt, allowance);
    }

    private async Task ExpectOpenAsync(World w, long sinv, decimal open, string status, string because = "")
    {
        (await HeaderAsync(w, sinv, "未收金額")).Should().Be(open, because);
        (await InvoiceStatusAsync(w, sinv)).Should().Be(await w.Acc.Opt("sinv", "狀態", status), because);
    }

    private async Task<List<(long, decimal, decimal)>> ReceiptSumsAsync(World w, long receipt) =>
        (await ReceiptEntriesAsync(w, receipt)).Select(e => (e.Account, e.Debit, e.Credit)).ToList();

    private async Task<(long, decimal, decimal)> Dr(World w, string account, decimal amount) => (await w.Acc.AccountAsync(account), amount, 0m);

    private async Task<(long, decimal, decimal)> Cr(World w, string account, decimal amount) => (await w.Acc.AccountAsync(account), 0m, amount);

    private async Task<HttpResponseMessage> CancelReceiptAsync(World w, long receipt) => await MoveReceiptAsync(w, receipt, "已取消", Manager);

    private async Task CancelReceiptOkAsync(World w, long receipt)
    {
        var res = await CancelReceiptAsync(w, receipt);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await BodyOf(res));
    }

    private async Task<long> VoucherCountAsync(World w) => (await w.Acc.ListAsync("voucher")).Count;

    private async Task<List<decimal>> BankAmountsAsync(World w)
    {
        var e = await w.Acc.F("bank-entry");
        return (await w.Acc.ListAsync("bank-entry")).Select(x => Num(x, e["金額（存入為正）"]) ?? 0).ToList();
    }

    private async Task<long> OtherReceivableAsync(World w) => await w.Acc.AccountAsync("1181");

    /// <summary>收款挑發票清單列出的發票 Id（出納身分）。</summary>
    private async Task<List<long>> ReceiptPickAsync(World w, long currency)
    {
        var (h, l) = (await w.Acc.F("receipt"), await w.Acc.F("receipt-line"));
        var res = await As(Cashier).GetAsync($"{Base}/fields/{l["銷項發票"]["f_".Length..]}/line-options?match.{h["客戶"]}={w.Customer}&match.{h["幣別"]}={currency}");
        var body = await BodyOf(res);
        res.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("items").EnumerateArray().Select(i => long.Parse(i.GetProperty("id").GetString()!)).ToList();
    }

    private async Task<HttpResponseMessage> PostDatedReceiptAsync(World w, long bank, string date, params RLine[] lines)
    {
        var h = await w.Acc.F("receipt");
        var l = await w.Acc.F("receipt-line");
        var rows = new List<object>();
        foreach (var x in lines)
            rows.Add(new { values = new Dictionary<string, object> { [l["類別"]] = await w.Acc.Opt("receipt-line", "類別", x.Kind), [l["金額"]] = x.Amount, [l["銷項發票"]] = x.Invoice! } });
        return await As(Cashier).PostAsJsonAsync($"{Base}/modules/{w.Acc.Key("receipt")}/records", new
        {
            values = new Dictionary<string, object> { [h["客戶"]] = w.Customer, [h["收款帳戶"]] = bank, [h["收款日期"]] = date },
            details = new Dictionary<string, object[]> { [w.Acc.Key("receipt-line")] = [.. rows] }
        });
    }

    private async Task LockThroughAsync(string through, string? reason = null)
    {
        var group = (await JsonOf(await _admin.GetAsync($"{Base}/period-locks"))).GetProperty("groups").EnumerateArray()
            .Single(g => g.GetProperty("code").GetString() == "acc-period");
        var res = await As(Manager).PutAsJsonAsync($"{Base}/period-locks/acc-period/through",
            new { through, reason, rowVersion = group.GetProperty("rowVersion").GetString() });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await BodyOf(res));
    }

    private async Task<HttpResponseMessage> ReconcileEntryAsync(World w, JsonElement entry, string date)
    {
        var e = await w.Acc.F("bank-entry");
        var current = await w.Acc.GetAsync(Id(entry));
        return await As(Cashier).PutAsJsonAsync($"{Base}/records/{Id(entry)}",
            new { values = new Dictionary<string, object> { [e["已對帳"]] = true, [e["對帳日"]] = date }, rowVersion = current.GetProperty("rowVersion").GetString() });
    }

    private async Task<decimal> ReconciledTotalAsync(World w)
    {
        var e = await w.Acc.F("bank-entry");
        return (await w.Acc.ListAsync("bank-entry"))
            .Where(x => x.GetProperty("values").TryGetProperty(e["已對帳"], out var v) && v.ValueKind == JsonValueKind.True)
            .Sum(x => Num(x, e["金額（存入為正）"]) ?? 0);
    }

    public sealed class Overpaid : AccountingSalesInvoiceTests
    {
        // ---- T-AR1、T-AR2：折讓開立與退款 ----
        [Fact]
        public async Task T_AR1_T_AR2_AllowanceOnSettledInvoice_ThenRefundWithFee()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var bank = await TwdBankAsync(w);
            var sinv = await IssuedInvoiceAsync(w, 10000);
            await PostedReceiptAsync(w, bank, 0, 0, null, new RLine("沖發票", 10500, sinv));
            await ExpectOpenAsync(w, sinv, 0, "已結清");
            await SetFeeCapAsync(w.Acc, bank, 100);

            var line = Lines(w, await w.Acc.GetAsync(sinv))[0];
            var draft = await AllowanceDraftAsync(w, sinv, (line, "價格折讓", 0, 1000));
            (await HeaderAsync(w, draft, "已收金額", "sallow")).Should().Be(10500, "D-07：折讓表單顯示發票已收金額");
            await IssueOk(w, draft, null, "sallow");

            (await HeaderAsync(w, sinv, "應收金額")).Should().Be(9450);
            (await HeaderAsync(w, sinv, "已收金額")).Should().Be(10500);
            (await HeaderAsync(w, sinv, "溢收金額")).Should().Be(1050);
            await ExpectOpenAsync(w, sinv, -1050, "已結清", "U-01：溢收仍是已結清");
            (await EntriesAsync(w, (await VouchersOfAsync(w, draft, "sallow")).Single())).Select(e => (e.Account, e.Debit, e.Credit))
                .Should().BeEquivalentTo([await Dr(w, "4191", 1000), await Dr(w, "2161", 50), await Cr(w, "1141", 1050)]);

            var refund = await PostedReceiptAsync(w, bank, 30, 0, null, new RLine("沖發票", -1050, sinv));
            (await HeaderAsync(w, refund, "實收金額", "receipt")).Should().Be(-1080);
            var entries = await ReceiptEntriesAsync(w, refund);
            entries.Select(e => (e.Account, e.Debit, e.Credit))
                .Should().BeEquivalentTo([await Dr(w, "1141", 1050), await Dr(w, "6131", 30), await Cr(w, "1113", 1080)]);
            var l = await w.Acc.F("voucher-line");
            var ar = entries.Single(e => e.Debit == 1050).Row;
            Num(ar, l["往來對象"]).Should().Be(w.Customer);
            Num(ar, l["來源銷項發票"]).Should().Be(sinv);
            Num(entries.Single(e => e.Credit == 1080).Row, l["原幣金額（借正貸負）"]).Should().Be(-1080);
            (await BankAmountsAsync(w)).Should().BeEquivalentTo([10500m, -1080m]);
            (await HeaderAsync(w, sinv, "已退款或抵用")).Should().Be(1050);
            (await HeaderAsync(w, sinv, "累計收款（不含退款）")).Should().Be(10500);
            (await HeaderAsync(w, sinv, "溢收金額")).Should().Be(0);
            await ExpectOpenAsync(w, sinv, 0, "已結清");
        }

        // ---- T-AR3：抵下次貨款 ----
        [Fact]
        public async Task T_AR3_OffsetAgainstNextInvoice_ThenCancel()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var bank = await TwdBankAsync(w);
            var (a, _, _) = await OverpaidAsync(w, bank);
            var b = await IssuedInvoiceAsync(w, 5000);

            var receipt = await PostedReceiptAsync(w, bank, 0, 0, null, new RLine("沖發票", 5250, b), new RLine("沖發票", -1050, a));
            (await HeaderAsync(w, receipt, "實收金額", "receipt")).Should().Be(4200);
            (await ReceiptSumsAsync(w, receipt))
                .Should().BeEquivalentTo([await Dr(w, "1113", 4200), await Dr(w, "1141", 1050), await Cr(w, "1141", 5250)]);
            await ExpectOpenAsync(w, b, 0, "已結清");
            await ExpectOpenAsync(w, a, 0, "已結清");

            await CancelReceiptOkAsync(w, receipt);
            await ExpectOpenAsync(w, a, -1050, "已結清");
            await ExpectOpenAsync(w, b, 5250, "已開立");
        }

        // ---- T-AR4：純抵用，實收 0 不建銀行分錄 ----
        [Fact]
        public async Task T_AR4_PureOffset_NoBankEntry()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var bank = await TwdBankAsync(w);
            var (a, _, _) = await OverpaidAsync(w, bank);
            var b = await IssuedInvoiceAsync(w, 1000);
            var bankEntries = (await BankAmountsAsync(w)).Count;

            var receipt = await PostedReceiptAsync(w, bank, 0, 0, null, new RLine("沖發票", 1050, b), new RLine("沖發票", -1050, a));
            (await ReceiptSumsAsync(w, receipt)).Should().BeEquivalentTo([await Dr(w, "1141", 1050), await Cr(w, "1141", 1050)]);
            (await BankAmountsAsync(w)).Should().HaveCount(bankEntries);
        }

        /// <summary>外幣純抵用：原幣合計 0，本位幣逐列捨入差 ±1 併入匯差，不建原幣 0 的銀行分錄。</summary>
        [Theory]
        [InlineData(100.50, 200.50, 1)]     // 3,126＋6,236−9,361＝1 → 兌換損失
        [InlineData(100.30, 200.30, -1)]    // 3,119＋6,229−9,349＝−1 → 兌換利益
        public async Task T_AR4_PureOffset_Foreign_RoundingGoesToExchangeDifference(double first, double second, int diff)
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var usd = await w.Acc.CurrencyAsync("USD");
            var bank = await UsdBankAsync(w);
            var zero = await TaxAsync("零稅率");
            var header = new Dictionary<string, object> { ["幣別"] = usd, ["匯率"] = 31.1m, ["稅別"] = zero };
            var (b1, b2) = ((decimal)first, (decimal)second);
            var total = b1 + b2;
            var a = await IssuedInvoiceAsync(w, total, header);
            await PostedReceiptAsync(w, bank, 0, 0, 31.1m, new RLine("沖發票", total, a));
            await PriceAllowanceAsync(w, a, total);
            var i1 = await IssuedInvoiceAsync(w, b1, header);
            var i2 = await IssuedInvoiceAsync(w, b2, header);
            var bankEntries = (await BankAmountsAsync(w)).Count;

            var receipt = await PostedReceiptAsync(w, bank, 0, 0, 31.1m,
                new RLine("沖發票", b1, i1), new RLine("沖發票", b2, i2), new RLine("沖發票", -total, a));
            (await HeaderAsync(w, receipt, "實收金額", "receipt")).Should().Be(0);
            var rounded = (decimal x) => Math.Round(x * 31.1m, 0, MidpointRounding.AwayFromZero);
            (rounded(b1) + rounded(b2) - rounded(total)).Should().Be(diff, "前提：逐列捨入與合計捨入差一元");
            var fx = diff > 0 ? await Dr(w, "7531", 1) : await Cr(w, "7131", 1);
            (await ReceiptSumsAsync(w, receipt))
                .Should().BeEquivalentTo([await Dr(w, "1141", rounded(total)), await Cr(w, "1141", rounded(b1)), await Cr(w, "1141", rounded(b2)), fx]);
            (await BankAmountsAsync(w)).Should().HaveCount(bankEntries);
        }

        // ---- T-AR5：轉預收 ----
        [Fact]
        public async Task T_AR5_ToAdvance_ThenCancel()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var bank = await TwdBankAsync(w);
            var (a, _, _) = await OverpaidAsync(w, bank);

            var receipt = await PostedReceiptAsync(w, bank, 0, 0, null, new RLine("沖發票", -1050, a), new RLine("預收", 1050));
            (await ReceiptSumsAsync(w, receipt)).Should().BeEquivalentTo([await Dr(w, "1141", 1050), await Cr(w, "2311", 1050)]);
            await ExpectOpenAsync(w, a, 0, "已結清");

            await CancelReceiptOkAsync(w, receipt);
            await ExpectOpenAsync(w, a, -1050, "已結清");
        }

        // ---- T-AR6：外幣退款的已實現匯差（§5.5） ----
        [Fact]
        public async Task T_AR6_ForeignRefund_RealisedDifference()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var usd = await w.Acc.CurrencyAsync("USD");
            var bank = await UsdBankAsync(w);
            var zero = await TaxAsync("零稅率");
            var sinv = await IssuedInvoiceAsync(w, 1000, new() { ["幣別"] = usd, ["匯率"] = 31.0m, ["稅別"] = zero });
            await PostedReceiptAsync(w, bank, 0, 0, 31.0m, new RLine("沖發票", 1000, sinv));
            await PriceAllowanceAsync(w, sinv, 100);
            (await HeaderAsync(w, sinv, "溢收金額")).Should().Be(100);

            var refund = await PostedReceiptAsync(w, bank, 0, 0, 32.0m, new RLine("沖發票", -100, sinv));
            var row = Lines(w, await w.Acc.GetAsync(refund), "receipt-line")[0];
            var l = await w.Acc.F("receipt-line");
            Num(row, l["本位幣（發票匯率）"]).Should().Be(-3100);
            Num(row, l["匯差"]).Should().Be(-100);
            (await ReceiptSumsAsync(w, refund))
                .Should().BeEquivalentTo([await Dr(w, "1141", 3100), await Dr(w, "7531", 100), await Cr(w, "1113", 3200)]);
            await ExpectOpenAsync(w, sinv, 0, "已結清");
            (await HeaderAsync(w, sinv, "未收本位幣")).Should().Be(0);
        }

        // ---- T-AR7：收款後退貨，退回單轉折讓選得到原發票 ----
        [Fact]
        public async Task T_AR7_ReturnAllowance_OnPaidInvoice()
        {
            var w = await OpenAsync();
            var bank = await TwdBankAsync(w);
            var (order, lines) = await OrderAsync(w, (w.Goods, 10, 100));
            var (shipment, shipLine) = await ShipAsync(w, order, lines[0], 10);
            var sinv = Id(await SalesRig.OkAsync(await ConvertAsync(_admin, shipment, ShipmentToInvoice, (shipLine, 10))));
            await IssueOk(w, sinv);
            await PostedReceiptAsync(w, bank, 0, 0, null, new RLine("沖發票", 1050, sinv));

            var ret = Id(await SalesRig.OkAsync(await ConvertAsync(_admin, shipment, ShipToReturn, (shipLine, 2))));
            await w.Inv!.TransitionOk(_admin, await w.Inv.GetAsync(ret), "sreturn", "已過帳");
            var returnLine = Id((await w.Inv.GetAsync(ret)).GetProperty("details").GetProperty(w.Inv.Key("sreturn-line"))[0]);
            var allowance = Id(await SalesRig.OkAsync(await ConvertAsync(_admin, ret, ReturnToAllowance, (returnLine, 2))));

            var h = await w.Acc.F("sallow");
            var l = await w.Acc.F("sallow-line");
            var draft = await w.Acc.GetAsync(allowance);
            var row = Lines(w, draft, "sallow-line")[0];
            var invoiceLine = Id(Lines(w, await w.Acc.GetAsync(sinv))[0]);
            var put = await _admin.PutAsJsonAsync($"{Base}/records/{allowance}", new
            {
                values = new Dictionary<string, object> { [h["銷項發票"]] = sinv },
                details = new Dictionary<string, object[]>
                {
                    [w.Acc.Key("sallow-line")] = [new { id = Id(row), values = new Dictionary<string, object> { [l["發票明細"]] = invoiceLine }, rowVersion = row.GetProperty("rowVersion").GetString() }]
                },
                rowVersion = draft.GetProperty("rowVersion").GetString()
            });
            put.StatusCode.Should().Be(HttpStatusCode.OK, await BodyOf(put));
            await IssueOk(w, allowance, null, "sallow");

            (await OrderLineAsync(w, order, lines[0], "待開折讓")).Should().Be(0);
            (await HeaderAsync(w, sinv, "溢收金額")).Should().Be(210);
        }

        // ---- T-AR8：帳齡把溢收列成負數（U-03） ----
        [Fact]
        public async Task T_AR8_Aging_ShowsOverpaymentAsNegative()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var bank = await TwdBankAsync(w);
            var (a, _, _) = await OverpaidAsync(w, bank);
            await IssuedInvoiceAsync(w, 5000);

            var run = await w.Acc.RunAsync("應收帳齡");
            var raw = run.GetRawText();
            raw.Should().Contain("4200", "5,250 − 1,050");
            (await HeaderAsync(w, a, "未收本位幣")).Should().Be(-1050);
        }

        // ---- T-AR9：挑選清單只列沒沖平的（R-01） ----
        [Fact]
        public async Task T_AR9_PickList_ListsOpenAndOverpaid_NotZero()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var bank = await TwdBankAsync(w);
            var (a, _, _) = await OverpaidAsync(w, bank);
            var b = await IssuedInvoiceAsync(w, 5000);
            var paid = await IssuedInvoiceAsync(w, 2000);
            await PostedReceiptAsync(w, bank, 0, 0, null, new RLine("沖發票", 2100, paid));

            (await ReceiptPickAsync(w, await w.Acc.CurrencyAsync("TWD"))).Should().BeEquivalentTo([a, b]);
        }

        // ---- T-AR10：上限只在累計收款變多時擋（R-02） ----
        [Fact]
        public async Task T_AR10_CeilingIgnoresAllowances_BlocksMoreMoneyIn()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var bank = await TwdBankAsync(w);
            var (a, _, _) = await OverpaidAsync(w, bank);
            // 溢收發票填正數：明細規則放行（大於 0），累計收款超過應收 → 409
            var draft = await ReceiptDraftAsync(w, bank, 0, 0, null, new RLine("沖發票", 1, a));
            var over = await MoveReceiptAsync(w, draft, "已過帳");
            over.StatusCode.Should().Be(HttpStatusCode.Conflict, await BodyOf(over));
            (await BodyOf(over)).Should().Contain("累計收款（不含退款）");

            await PriceAllowanceAsync(w, a, 500);
            (await HeaderAsync(w, a, "溢收金額")).Should().Be(1575);

            // 部分收款後開超過剩餘未收的折讓
            var partial = await IssuedInvoiceAsync(w, 1000);
            await PostedReceiptAsync(w, bank, 0, 0, null, new RLine("沖發票", 1000, partial));
            await PriceAllowanceAsync(w, partial, 100);
            (await HeaderAsync(w, partial, "未收金額")).Should().Be(-55);

            // 折讓草稿建於收足之前、收足之後開立
            var later = await IssuedInvoiceAsync(w, 1000);
            var pending = await AllowanceDraftAsync(w, later, (Lines(w, await w.Acc.GetAsync(later))[0], "價格折讓", 0, 100));
            await PostedReceiptAsync(w, bank, 0, 0, null, new RLine("沖發票", 1050, later));
            await IssueOk(w, pending, null, "sallow");
            (await HeaderAsync(w, later, "未收金額")).Should().Be(-105);
        }
    }

    /// <summary>溢收的守衛：退款不能超過溢收、不能重複退、退款後原單據不能抽掉。</summary>
    public sealed class OverpaidGuards : AccountingSalesInvoiceTests
    {
        // ---- T-AR20、T-AR21：不能超過溢收、沒有溢收不能填負數 ----
        [Fact]
        public async Task T_AR20_T_AR21_NegativeAmountLimits()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var bank = await TwdBankAsync(w);
            var (a, _, _) = await OverpaidAsync(w, bank);
            var over = await PostReceiptAsync(w, bank, 0, 0, null, new RLine("沖發票", -1100, a));
            over.StatusCode.Should().Be(HttpStatusCode.BadRequest, await BodyOf(over));
            (await BodyOf(over)).Should().Contain("溢收的發票可填負數，但不能超過本列『挑選時發票未收』的金額");

            var b = await IssuedInvoiceAsync(w, 5000);
            var notOver = await PostReceiptAsync(w, bank, 0, 0, null, new RLine("沖發票", -100, b));
            notOver.StatusCode.Should().Be(HttpStatusCode.BadRequest, await BodyOf(notOver));
            (await BodyOf(notOver)).Should().Contain("溢收的發票可填負數");
        }

        // ---- T-AR22、T-AR39：重複退款與同單兩列 ----
        [Fact]
        public async Task T_AR22_T_AR39_CannotRefundTwice()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var bank = await TwdBankAsync(w);
            var (a, _, _) = await OverpaidAsync(w, bank);

            var twoRows = await ReceiptDraftAsync(w, bank, 0, 0, null, new RLine("沖發票", -600, a), new RLine("沖發票", -600, a));
            var blocked = await MoveReceiptAsync(w, twoRows, "已過帳");
            blocked.StatusCode.Should().Be(HttpStatusCode.BadRequest, await BodyOf(blocked));
            (await BodyOf(blocked)).Should().Contain(RefundNotReopen);

            var first = await ReceiptDraftAsync(w, bank, 0, 0, null, new RLine("沖發票", -1050, a));
            var second = await ReceiptDraftAsync(w, bank, 0, 0, null, new RLine("沖發票", -1050, a));
            (await MoveReceiptAsync(w, first, "已過帳")).StatusCode.Should().Be(HttpStatusCode.OK);
            var again = await MoveReceiptAsync(w, second, "已過帳");
            again.StatusCode.Should().Be(HttpStatusCode.BadRequest, await BodyOf(again));
            (await BodyOf(again)).Should().Contain(RefundNotReopen);
            await ExpectOpenAsync(w, a, 0, "已結清");
        }

        // ---- T-AR23：退款後取消原收款（U-05） ----
        [Fact]
        public async Task T_AR23_CancelOriginalReceiptAfterRefund_Blocked_UntilRefundCancelled()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var bank = await TwdBankAsync(w);
            var (a, original, _) = await OverpaidAsync(w, bank);
            var early = await ReceiptDraftAsync(w, bank, 0, 0, null, new RLine("沖發票", 1050, a));   // 退款前建好的草稿
            var refund = await PostedReceiptAsync(w, bank, 30, 0, null, new RLine("沖發票", -1050, a));

            var blocked = await CancelReceiptAsync(w, original);
            blocked.StatusCode.Should().Be(HttpStatusCode.BadRequest, await BodyOf(blocked));
            (await BodyOf(blocked)).Should().Contain("請先取消退款或抵用的收款單");

            var stale = await MoveReceiptAsync(w, early, "已過帳");
            stale.StatusCode.Should().Be(HttpStatusCode.Conflict, "退款後對同一張發票再收 1,050：" + await BodyOf(stale));
            (await BodyOf(stale)).Should().Contain("累計收款（不含退款）");

            await CancelReceiptOkAsync(w, refund);   // 上限拆欄（§5.9）：取消退款單讓已收回到 10,500，不撞上限
            await ExpectOpenAsync(w, a, -1050, "已結清");
            await PostedReceiptAsync(w, bank, 0, 0, null, new RLine("沖發票", -1050, a));   // 取消後可重開一張新退款
            var newest = (await w.Acc.ListAsync("receipt")).Last();
            await CancelReceiptOkAsync(w, Id(newest));
            await CancelReceiptOkAsync(w, original);
            await ExpectOpenAsync(w, a, 9450, "已開立");
        }

        // ---- T-AR24：作廢折讓 ----
        [Fact]
        public async Task T_AR24_VoidAllowance()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var bank = await TwdBankAsync(w);
            var (a, _, allowance) = await OverpaidAsync(w, bank);
            var refund = await PostedReceiptAsync(w, bank, 0, 0, null, new RLine("沖發票", -1050, a));
            var blocked = await VoidAsync(w, allowance, "sallow");
            blocked.StatusCode.Should().Be(HttpStatusCode.BadRequest, await BodyOf(blocked));
            (await BodyOf(blocked)).Should().Contain(RefundNotReopen);

            await CancelReceiptOkAsync(w, refund);
            var voided = await VoidAsync(w, allowance, "sallow");
            voided.StatusCode.Should().Be(HttpStatusCode.OK, await BodyOf(voided));
            (await HeaderAsync(w, a, "溢收金額")).Should().Be(0);
            await ExpectOpenAsync(w, a, 0, "已結清");

            var partial = await IssuedInvoiceAsync(w, 10000);
            await PostedReceiptAsync(w, bank, 0, 0, null, new RLine("沖發票", 10000, partial));
            var second = await PriceAllowanceAsync(w, partial, 1000);
            await ExpectOpenAsync(w, partial, -550, "已結清");
            (await VoidAsync(w, second, "sallow")).StatusCode.Should().Be(HttpStatusCode.OK);
            await ExpectOpenAsync(w, partial, 500, "已開立");
        }

        // ---- T-AR25：實收為負只能退還發票溢收 ----
        [Fact]
        public async Task T_AR25_NegativeBankAmount_OnlyRefundsOverpayment()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var bank = await TwdBankAsync(w);
            var (a, _, _) = await OverpaidAsync(w, bank);
            var other = await w.Acc.AccountAsync("4611");

            async Task Rejected(decimal shortfall, string why, params RLine[] lines)
            {
                var res = await PostReceiptAsync(w, bank, 0, shortfall, null, lines);
                res.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"{why}：{await BodyOf(res)}");
                (await BodyOf(res)).Should().Contain("實收金額是負數時，只能是退還發票的溢收", why);
            }

            await Rejected(10, "有短收", new RLine("沖發票", -1050, a));
            await Rejected(0, "只有其他列", new RLine("其他", -50000, Account: other));
            await Rejected(0, "只有預收列", new RLine("預收", -50000));
            await Rejected(0, "其他列合計為負", new RLine("沖發票", -1050, a), new RLine("其他", -500, Account: other));

            var ok = await PostedReceiptAsync(w, bank, 0, 0, null, new RLine("沖發票", -1050, a), new RLine("其他", 200, Account: other));
            (await HeaderAsync(w, ok, "實收金額", "receipt")).Should().Be(-850);
            var fee = await PostReceiptAsync(w, bank, -30, 0, null, new RLine("其他", 500, Account: other));
            fee.StatusCode.Should().Be(HttpStatusCode.BadRequest, "手續費仍不能是負數");
            (await BodyOf(fee)).Should().Contain("手續費與短收不能是負數");
        }

        // ---- T-AR26、T-AR27、T-AR28、T-AR30：既有守衛照舊 ----
        [Fact]
        public async Task T_AR26_T_AR27_ForeignOverpayment_NoAdvance_NoCrossCurrency()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var usd = await w.Acc.CurrencyAsync("USD");
            var usdBank = await UsdBankAsync(w);
            var twdBank = await w.Acc.BankAsync("合庫活存", await w.Acc.AccountAsync("1112"));
            var zero = await TaxAsync("零稅率");
            var sinv = await IssuedInvoiceAsync(w, 1000, new() { ["幣別"] = usd, ["匯率"] = 31.0m, ["稅別"] = zero });
            await PostedReceiptAsync(w, usdBank, 0, 0, 31.0m, new RLine("沖發票", 1000, sinv));
            await PriceAllowanceAsync(w, sinv, 100);

            var advance = await PostReceiptAsync(w, usdBank, 0, 0, 31.0m, new RLine("沖發票", -100, sinv), new RLine("預收", 100));
            advance.StatusCode.Should().Be(HttpStatusCode.BadRequest, await BodyOf(advance));
            (await BodyOf(advance)).Should().Contain("預收只能用本位幣收款");

            (await ReceiptPickAsync(w, await w.Acc.CurrencyAsync("TWD"))).Should().BeEmpty();
            var cross = await PostReceiptAsync(w, twdBank, 0, 0, null, new RLine("沖發票", -100, sinv));
            cross.StatusCode.Should().BeOneOf([HttpStatusCode.BadRequest, HttpStatusCode.Forbidden], await BodyOf(cross));
        }

        [Fact]
        public async Task T_AR28_T_AR30_OverpaidInvoiceCannotBeVoided_ViewerCannotRefund()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var bank = await TwdBankAsync(w);
            var (a, _, _) = await OverpaidAsync(w, bank);
            var blocked = await VoidAsync(w, a);
            blocked.StatusCode.Should().Be(HttpStatusCode.Conflict, "有已開立的折讓：" + await BodyOf(blocked));
            var schema = await JsonOf(await _admin.GetAsync($"{Base}/modules/{w.Acc.Key("sinv")}/schema"));
            var transitions = schema.GetProperty("workflow").GetProperty("transitions").EnumerateArray()
                .Select(t => (From: t.GetProperty("from").GetString()!, To: t.GetProperty("to").GetString()!)).ToList();
            var (settled, voided) = (await w.Acc.Opt("sinv", "狀態", "已結清"), await w.Acc.Opt("sinv", "狀態", "已作廢"));
            transitions.Should().Contain(t => t.To == voided, "前提：已開立可以作廢");
            transitions.Should().NotContain((settled, voided), "已結清不提供作廢（T-AR28）");

            var (h, l) = (await w.Acc.F("receipt"), await w.Acc.F("receipt-line"));
            var viewer = await As(Viewer).PostAsJsonAsync($"{Base}/modules/{w.Acc.Key("receipt")}/records", new
            {
                values = new Dictionary<string, object> { [h["客戶"]] = w.Customer, [h["收款帳戶"]] = bank },
                details = new Dictionary<string, object[]>
                {
                    [w.Acc.Key("receipt-line")] = [new { values = new Dictionary<string, object> { [l["類別"]] = await w.Acc.Opt("receipt-line", "類別", "沖發票"), [l["銷項發票"]] = a, [l["金額"]] = -1050 } }]
                }
            });
            viewer.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
    }

    /// <summary>溢收之後的更正：跳票、鎖帳、折讓不算數，與其他列、手續費上限、本位幣沖平。</summary>
    public sealed class OverpaidCorrections : AccountingSalesInvoiceTests
    {
        // ---- T-AR31：退款後原收款跳票（§5.8） ----
        [Fact]
        public async Task T_AR31_BouncedCheckAfterRefund()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var bank = await TwdBankAsync(w);
            var (a, original, _) = await OverpaidAsync(w, bank);
            var refund = await PostedReceiptAsync(w, bank, 30, 0, null, new RLine("沖發票", -1050, a));
            foreach (var entry in await w.Acc.ListAsync("bank-entry"))
                (await ReconcileEntryAsync(w, entry, "2026-12-16")).StatusCode.Should().Be(HttpStatusCode.OK);
            var reconciled = await ReconciledTotalAsync(w);
            var before = (await w.Acc.ListAsync("bank-entry")).Select(Id).ToHashSet();

            (await BodyOf(await CancelReceiptAsync(w, original))).Should().Contain(RefundNotReopen);
            await CancelReceiptOkAsync(w, refund);
            await CancelReceiptOkAsync(w, original);
            await ExpectOpenAsync(w, a, 9450, "已開立");

            var receivable = await OtherReceivableAsync(w);
            var bankAccount = await w.Acc.AccountAsync("1113");
            await w.Acc.PostedVoucherAsync(As(Clerk), "2026-12-16", "轉帳",
                new(receivable, 1050, 0, Partner: w.Customer), new(await w.Acc.AccountAsync("6131"), 30, 0), new(bankAccount, 0, 1080, Bank: bank));
            var e = await w.Acc.F("bank-entry");
            var fresh = (await w.Acc.ListAsync("bank-entry")).Where(x => !before.Contains(Id(x))).ToList();
            foreach (var entry in fresh.Where(x => Math.Abs(Num(x, e["金額（存入為正）"]) ?? 0) == 1080))
                (await ReconcileEntryAsync(w, entry, "2026-12-16")).StatusCode.Should().Be(HttpStatusCode.OK);
            (await ReconciledTotalAsync(w)).Should().Be(reconciled, "沖銷 +1,080 與手動傳票 −1,080 互抵");

            var repaid = await PostedReceiptAsync(w, bank, 0, 0, null, new RLine("沖發票", 9450, a), new RLine("其他", 1050, Account: receivable));
            var l = await w.Acc.F("voucher-line");
            var back = (await ReceiptEntriesAsync(w, repaid)).Single(x => x.Account == receivable);
            back.Credit.Should().Be(1050);
            Num(back.Row, l["往來對象"]).Should().Be(w.Customer);
            await ExpectOpenAsync(w, a, 0, "已結清");
        }

        // ---- T-AR32：已抵用到 B 後跳票 ----
        [Fact]
        public async Task T_AR32_BouncedAfterOffset()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var bank = await TwdBankAsync(w);
            var (a, original, _) = await OverpaidAsync(w, bank);
            var b = await IssuedInvoiceAsync(w, 5000);
            var offset = await PostedReceiptAsync(w, bank, 0, 0, null, new RLine("沖發票", 5250, b), new RLine("沖發票", -1050, a));

            (await BodyOf(await CancelReceiptAsync(w, original))).Should().Contain(RefundNotReopen);
            await CancelReceiptOkAsync(w, offset);
            await CancelReceiptOkAsync(w, original);
            await PostedReceiptAsync(w, bank, 0, 0, null, new RLine("沖發票", 4200, b));
            await ExpectOpenAsync(w, a, 9450, "已開立");
            await ExpectOpenAsync(w, b, 1050, "已開立");
        }

        // ---- T-AR33：溢收轉預收、預收已沖 C 後跳票 ----
        [Fact]
        public async Task T_AR33_BouncedAfterAdvanceWasUsed()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var bank = await TwdBankAsync(w);
            var (a, original, _) = await OverpaidAsync(w, bank);
            var toAdvance = await PostedReceiptAsync(w, bank, 0, 0, null, new RLine("沖發票", -1050, a), new RLine("預收", 1050));
            var c = await IssuedInvoiceAsync(w, 5000);
            var useAdvance = await PostedReceiptAsync(w, bank, 0, 0, null, new RLine("沖發票", 5250, c), new RLine("預收", -1050));

            (await BodyOf(await CancelReceiptAsync(w, original))).Should().Contain(RefundNotReopen);
            await CancelReceiptOkAsync(w, useAdvance);
            await CancelReceiptOkAsync(w, toAdvance);
            await CancelReceiptOkAsync(w, original);
            await ExpectOpenAsync(w, c, 5250, "已開立");
            await ExpectOpenAsync(w, a, 9450, "已開立");
            await PostedReceiptAsync(w, bank, 0, 0, null, new RLine("沖發票", 4200, c));
            await ExpectOpenAsync(w, c, 1050, "已開立");
        }

        // ---- T-AR34：原月份已鎖帳 ----
        [Fact]
        public async Task T_AR34_LockedMonth_UnlockCancelRelock()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var bank = await TwdBankAsync(w);
            var sinv = await IssuedInvoiceAsync(w, 1000, new() { ["發票日期"] = "2026-10-10" });
            var created = await PostDatedReceiptAsync(w, bank, "2026-10-15", new RLine("沖發票", 1050, sinv));
            created.StatusCode.Should().Be(HttpStatusCode.Created, await BodyOf(created));
            var receipt = Id(await JsonOf(created));
            (await MoveReceiptAsync(w, receipt, "已過帳")).StatusCode.Should().Be(HttpStatusCode.OK);
            await LockThroughAsync("2026-10-31");

            var locked = await CancelReceiptAsync(w, receipt);
            locked.StatusCode.Should().Be(HttpStatusCode.Conflict, await BodyOf(locked));
            await LockThroughAsync("2026-09-30", "重記跳票");
            await CancelReceiptOkAsync(w, receipt);
            await LockThroughAsync("2026-10-31");
        }

        // ---- T-AR35：「其他」列帶客戶、不能選需填往來對象的科目 ----
        [Fact]
        public async Task T_AR35_OtherLines_CarryPartner_RejectPartnerAccounts()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var bank = await TwdBankAsync(w);
            var ar = await w.Acc.AccountAsync("1141");
            var receivable = await OtherReceivableAsync(w);

            var refused = await PostReceiptAsync(w, bank, 0, 0, null, new RLine("其他", 500, Account: ar));
            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, await BodyOf(refused));
            (await BodyOf(refused)).Should().Contain("目標記錄的狀態不符", "建單時科目的引用條件先擋");

            var ok = await PostedReceiptAsync(w, bank, 0, 0, null, new RLine("其他", 500, Account: receivable));
            var l = await w.Acc.F("voucher-line");
            Num((await ReceiptEntriesAsync(w, ok)).Single(e => e.Account == receivable).Row, l["往來對象"]).Should().Be(w.Customer);

            // 選了之後科目才改成需填往來對象：過帳前再驗一次
            var draft = await ReceiptDraftAsync(w, bank, 0, 0, null, new RLine("其他", 500, Account: receivable));
            var account = await w.Acc.F("account");
            var current = await w.Acc.GetAsync(receivable);
            var put = await _admin.PutAsJsonAsync($"{Base}/records/{receivable}", new
            {
                values = new Dictionary<string, object> { [account["需填往來對象"]] = true }, rowVersion = current.GetProperty("rowVersion").GetString()
            });
            put.StatusCode.Should().Be(HttpStatusCode.OK, await BodyOf(put));
            var post = await MoveReceiptAsync(w, draft, "已過帳");
            post.StatusCode.Should().Be(HttpStatusCode.BadRequest, await BodyOf(post));
            (await BodyOf(post)).Should().Contain("其他列不能選需填往來對象的科目");
        }

        // ---- T-AR40（§14.3 U6、§14.4）：退款的手續費上限由管理員設在銀行帳戶 ----
        [Fact]
        public async Task U6_RefundFee_LimitedByTheBankAccountSetting()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var bank = await TwdBankAsync(w);
            var sinv = await IssuedInvoiceAsync(w, 10000);
            await PostedReceiptAsync(w, bank, 0, 0, null, new RLine("沖發票", 10500, sinv));
            await PriceAllowanceAsync(w, sinv, 1000);

            async Task Refused(long receipt, string why)
            {
                var res = await MoveReceiptAsync(w, receipt, "已過帳");
                res.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"{why}：{await BodyOf(res)}");
                (await BodyOf(res)).Should().Contain("退款手續費上限", why);
            }

            await Refused(await ReceiptDraftAsync(w, bank, 30, 0, null, new RLine("沖發票", -10, sinv)), "沒設上限時退款不能帶手續費");
            await PostedReceiptAsync(w, bank, 0, 0, null, new RLine("沖發票", -10, sinv));

            await SetFeeCapAsync(w.Acc, bank, 100);
            await Refused(await ReceiptDraftAsync(w, bank, 101, 0, null, new RLine("沖發票", -10, sinv)), "超過上限");
            await Refused(await ReceiptDraftAsync(w, bank, 50000, 0, null, new RLine("沖發票", -1, sinv)), "沖 −1、手續費 50,000");
            var refund = await PostedReceiptAsync(w, bank, 30, 0, null, new RLine("沖發票", -10, sinv));   // 退 10 元、匯費 30 元是正常情況

            // 上限事後清空不溯及已過帳的單：取消這張退款照常成功
            await SetFeeCapAsync(w.Acc, bank, null);
            await CancelReceiptOkAsync(w, refund);
            await SetFeeCapAsync(w.Acc, bank, 100);

            var f = await w.Acc.F("bank");
            var current = await w.Acc.GetAsync(bank);
            var cashier = await As(Cashier).PutAsJsonAsync($"{Base}/records/{bank}",
                new { values = new Dictionary<string, object> { [f["退款手續費上限"]] = 999999 }, rowVersion = current.GetProperty("rowVersion").GetString() });
            cashier.StatusCode.Should().Be(HttpStatusCode.Forbidden, "出納改不了上限");

            // 不是退款的收款不受上限限制
            var other = await IssuedInvoiceAsync(w, 1000);
            await PostedReceiptAsync(w, bank, 500, 0, null, new RLine("沖發票", 1050, other));
        }

        // ---- T-AR37：全額折讓並全額退款，本位幣要沖平 ----
        [Fact]
        public async Task T_AR37_FullAllowanceFullRefund_ClearsBaseAmount()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var usd = await w.Acc.CurrencyAsync("USD");
            var bank = await UsdBankAsync(w);
            var zero = await TaxAsync("零稅率");
            var sinv = await IssuedInvoiceAsync(w, 100.50m, new() { ["幣別"] = usd, ["匯率"] = 31.1m, ["稅別"] = zero });
            await PostedReceiptAsync(w, bank, 0, 0, 31.1m, new RLine("沖發票", 100.50m, sinv));
            await PriceAllowanceAsync(w, sinv, 100.50m);

            await PostedReceiptAsync(w, bank, 0, 0, 32.0m, new RLine("沖發票", -100.50m, sinv));
            (await HeaderAsync(w, sinv, "已收金額")).Should().Be(0);
            (await HeaderAsync(w, sinv, "未收金額")).Should().Be(0);
            (await HeaderAsync(w, sinv, "未收本位幣")).Should().Be(0);
        }

        // ---- T-AR38：折讓不算數、客戶把退款匯回來（§5.9 四步） ----
        [Fact]
        public async Task T_AR38_AllowanceReversedAfterRefund()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var bank = await TwdBankAsync(w);
            var (a, _, allowance) = await OverpaidAsync(w, bank);
            var refund = await PostedReceiptAsync(w, bank, 30, 0, null, new RLine("沖發票", -1050, a));
            var receivable = await OtherReceivableAsync(w);

            await CancelReceiptOkAsync(w, refund);
            (await VoidAsync(w, allowance, "sallow")).StatusCode.Should().Be(HttpStatusCode.OK);
            await ExpectOpenAsync(w, a, 0, "已結清");
            await w.Acc.PostedVoucherAsync(As(Clerk), "2026-12-16", "轉帳",
                new(receivable, 1050, 0, Partner: w.Customer), new(await w.Acc.AccountAsync("6131"), 30, 0),
                new(await w.Acc.AccountAsync("1113"), 0, 1080, Bank: bank));
            var back = await PostedReceiptAsync(w, bank, 0, 0, null, new RLine("其他", 1050, Account: receivable));

            (await ReceiptEntriesAsync(w, back)).Single(e => e.Account == receivable).Credit.Should().Be(1050);
            await ExpectOpenAsync(w, a, 0, "已結清");
            (await BankAmountsAsync(w)).Sum().Should().Be(10470);
        }
    }
}
