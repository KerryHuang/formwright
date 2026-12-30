using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.AccountingRig;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>ac2r（#529，設計 §7、§17 T-AR11）：進項對稱——已結清進項發票開進貨折讓、供應商退款、抵下次進貨、結果守衛。分錄未經會計師確認。</summary>
public abstract partial class AccountingSalesInvoiceTests
{
    private async Task<long> PriceDebitAsync(PWorld w, long invoice, decimal untaxed)
    {
        var line = PLines(w, await w.Acc.GetAsync(invoice), "pinv-line")[0];
        var created = await PostPallowAsync(w, invoice, (line, "價格折讓", 0, untaxed));
        created.StatusCode.Should().Be(HttpStatusCode.Created, await BodyOf(created));
        var id = Id(await JsonOf(created));
        await IssuePallowOk(w, id);
        return id;
    }

    private async Task<(long Invoice, long Payment, long Allowance)> OverpaidPinvAsync(PWorld w, long bank)
    {
        var pinv = await PostedPinvAsync(w, 10000);
        var payment = await PaidAsync(w, bank, 0, 0, null, new PayLine("沖發票", 10500, pinv));
        var allowance = await PriceDebitAsync(w, pinv, 1000);
        await SetFeeCapAsync(w.Acc, bank, 100);
        return (pinv, payment, allowance);
    }

    private async Task ExpectUnpaidAsync(PWorld w, long pinv, decimal open, string status)
    {
        (await PinvAsync(w, pinv, "未付金額")).Should().Be(open);
        (await PinvStatusAsync(w, pinv)).Should().Be(await w.Acc.Opt("pinv", "狀態", status));
    }

    private async Task<(long, decimal, decimal)> PDr(PWorld w, string account, decimal amount) => (await w.Acc.AccountAsync(account), amount, 0m);

    private async Task<(long, decimal, decimal)> PCr(PWorld w, string account, decimal amount) => (await w.Acc.AccountAsync(account), 0m, amount);

    private async Task<List<(long, decimal, decimal)>> PaymentSumsAsync(PWorld w, long payment) =>
        (await PEntriesAsync(w, payment, "payment", "付款單號")).Select(e => (e.Account, e.Debit, e.Credit)).ToList();

    public sealed class OverpaidPurchases : AccountingSalesInvoiceTests
    {
        [Fact]
        public async Task T_AR11_SupplierRefundWithFee_ThenGuards()
        {
            var w = await OpenPurchaseAsync(purchase: false, inventory: false);
            var bank = await w.Acc.BankAsync("一銀活存", await w.Acc.AccountAsync("1113"));
            var (pinv, original, allowance) = await OverpaidPinvAsync(w, bank);
            (await PinvAsync(w, pinv, "溢付金額")).Should().Be(1050);
            await ExpectUnpaidAsync(w, pinv, -1050, "已結清");

            var over = await PostPaymentAsync(w, bank, 0, 0, null, new PayLine("沖發票", -1100, pinv));
            over.StatusCode.Should().Be(HttpStatusCode.BadRequest, await BodyOf(over));
            (await BodyOf(over)).Should().Contain("溢付的發票可填負數");
            foreach (var (why, shortfall, lines) in new[]
            {
                ("有少付", 10m, new[] { new PayLine("沖發票", -1050, pinv) }),
                ("只有其他列", 0m, new[] { new PayLine("其他", -500, Account: await w.Acc.AccountAsync("2171")) }),
                ("其他列合計為負", 0m, new[] { new PayLine("沖發票", -1050, pinv), new PayLine("其他", -500, Account: await w.Acc.AccountAsync("2171")) }),
            })
            {
                var res = await PostPaymentAsync(w, bank, 0, shortfall, null, lines);
                res.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"{why}：{await BodyOf(res)}");
                (await BodyOf(res)).Should().Contain("實付金額是負數時，只能是供應商退還發票的溢付", why);
            }

            var positive = await PaymentDraftAsync(w, bank, 0, 0, null, new PayLine("沖發票", 1, pinv));
            var overpay = await MovePaymentAsync(w, positive, "已付款");
            overpay.StatusCode.Should().Be(HttpStatusCode.Conflict, await BodyOf(overpay));
            (await BodyOf(overpay)).Should().Contain("累計付款（不含退款）");

            var second = await PaymentDraftAsync(w, bank, 30, 0, null, new PayLine("沖發票", -1050, pinv));
            var refund = await PaidAsync(w, bank, 30, 0, null, new PayLine("沖發票", -1050, pinv));
            (await PinvAsync(w, refund, "實付金額", "payment")).Should().Be(-1020, "付款側手續費是加");
            (await PaymentSumsAsync(w, refund))
                .Should().BeEquivalentTo([await PDr(w, "1113", 1020), await PDr(w, "6131", 30), await PCr(w, "2141", 1050)]);
            await ExpectUnpaidAsync(w, pinv, 0, "已結清");
            (await PinvAsync(w, pinv, "已退款或抵用")).Should().Be(1050);

            var again = await MovePaymentAsync(w, second, "已付款");
            again.StatusCode.Should().Be(HttpStatusCode.BadRequest, await BodyOf(again));
            (await BodyOf(again)).Should().Contain("未付金額不能變成正數");
            var keep = await MovePaymentAsync(w, original, "已取消", Manager);
            keep.StatusCode.Should().Be(HttpStatusCode.BadRequest, "退款後取消原付款：" + await BodyOf(keep));
            (await BodyOf(keep)).Should().Contain("未付金額不能變成正數");
            var voided = await VoidDebitAsync(w, allowance);
            voided.StatusCode.Should().Be(HttpStatusCode.BadRequest, "退款後作廢進貨折讓：" + await BodyOf(voided));
            (await BodyOf(voided)).Should().Contain("未付金額不能變成正數");

            var cancelled = await MovePaymentAsync(w, refund, "已取消", Manager);
            cancelled.StatusCode.Should().Be(HttpStatusCode.OK, await BodyOf(cancelled));
            await ExpectUnpaidAsync(w, pinv, -1050, "已結清");
        }

        [Fact]
        public async Task T_AR11_OffsetAndAdvance_OtherLineCarriesSupplier()
        {
            var w = await OpenPurchaseAsync(purchase: false, inventory: false);
            var bank = await w.Acc.BankAsync("一銀活存", await w.Acc.AccountAsync("1113"));
            var (a, _, _) = await OverpaidPinvAsync(w, bank);
            var b = await PostedPinvAsync(w, 5000);

            var offset = await PaidAsync(w, bank, 0, 0, null, new PayLine("沖發票", 5250, b), new PayLine("沖發票", -1050, a));
            (await PaymentSumsAsync(w, offset))
                .Should().BeEquivalentTo([await PDr(w, "2141", 5250), await PCr(w, "2141", 1050), await PCr(w, "1113", 4200)]);
            await ExpectUnpaidAsync(w, a, 0, "已結清");
            await ExpectUnpaidAsync(w, b, 0, "已結清");

            var payable = await w.Acc.AccountAsync("2171");
            var other = await PaidAsync(w, bank, 0, 0, null, new PayLine("其他", 300, Account: payable));
            var l = await w.Acc.F("voucher-line");
            var row = (await PEntriesAsync(w, other, "payment", "付款單號")).Single(e => e.Account == payable).Row;
            Num(row, l["往來對象"]).Should().Be(w.Supplier);
            var refused = await PostPaymentAsync(w, bank, 0, 0, null, new PayLine("其他", 300, Account: await w.Acc.AccountAsync("2141")));
            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, await BodyOf(refused));
            (await BodyOf(refused)).Should().Contain("目標記錄的狀態不符", "建單時科目的引用條件先擋");
        }

        private async Task<HttpResponseMessage> VoidDebitAsync(PWorld w, long id)
        {
            var f = await w.Acc.F("pallow");
            var current = await w.Acc.GetAsync(id);
            return await As(Manager).PutAsJsonAsync($"{Base}/records/{id}", new
            {
                values = new Dictionary<string, object> { [f["狀態"]] = await w.Acc.Opt("pallow", "狀態", "已作廢"), [f["作廢原因"]] = "供應商開錯" },
                rowVersion = current.GetProperty("rowVersion").GetString()
            });
        }

        /// <summary>T-AR40（§14.3 U6）進項對稱：供應商退款的手續費（我方負擔）同一個上限；一般付款不受限。</summary>
        [Fact]
        public async Task U6_SupplierRefundFee_LimitedByTheBankAccountSetting()
        {
            var w = await OpenPurchaseAsync(purchase: false, inventory: false);
            var bank = await w.Acc.BankAsync("一銀活存", await w.Acc.AccountAsync("1113"));
            var (pinv, _, _) = await OverpaidPinvAsync(w, bank);

            var huge = await PaymentDraftAsync(w, bank, 50000, 0, null, new PayLine("沖發票", -1, pinv));
            var refused = await MovePaymentAsync(w, huge, "已付款");
            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, "沖 −1、手續費 50,000 會把錢付出去：" + await BodyOf(refused));
            (await BodyOf(refused)).Should().Contain("退款手續費上限");

            var other = await PostedPinvAsync(w, 1000);
            await PaidAsync(w, bank, 500, 0, null, new PayLine("沖發票", 1050, other));
        }

        /// <summary>T-AR4 付款側：純抵用不建銀行分錄，捨入差併入匯差（付款側正數是損失，方向照付款側）。</summary>
        [Theory]
        [InlineData(100.50, 200.50, 1)]
        [InlineData(100.30, 200.30, -1)]
        public async Task T_AR4_Payment_PureOffset_Foreign(double first, double second, int diff)
        {
            var w = await OpenPurchaseAsync(purchase: false, inventory: false);
            var usd = await w.Acc.CurrencyAsync("USD");
            var bank = await UsdPaymentBankAsync(w);
            var zero = await TaxAsync("零稅率");
            var header = new Dictionary<string, object> { ["幣別"] = usd, ["匯率"] = 31.1m, ["稅別"] = zero };
            var (b1, b2) = ((decimal)first, (decimal)second);
            var total = b1 + b2;
            var a = await PostedPinvAsync(w, total, header);
            await PaidAsync(w, bank, 0, 0, 31.1m, new PayLine("沖發票", total, a));
            await PriceDebitAsync(w, a, total);
            var i1 = await PostedPinvAsync(w, b1, header);
            var i2 = await PostedPinvAsync(w, b2, header);

            var payment = await PaidAsync(w, bank, 0, 0, 31.1m,
                new PayLine("沖發票", b1, i1), new PayLine("沖發票", b2, i2), new PayLine("沖發票", -total, a));
            var rounded = (decimal x) => Math.Round(x * 31.1m, 0, MidpointRounding.AwayFromZero);
            var fx = diff > 0 ? await PCr(w, "7131", 1) : await PDr(w, "7531", 1);
            (await PaymentSumsAsync(w, payment))
                .Should().BeEquivalentTo([await PCr(w, "2141", rounded(total)), await PDr(w, "2141", rounded(b1)), await PDr(w, "2141", rounded(b2)), fx]);
        }

        /// <summary>T-AR38 進項對稱：供應商已退款後折讓不算數、我方再付回去 → 2171 歸零。</summary>
        [Fact]
        public async Task T_AR38_Payment_AllowanceReversedAfterRefund()
        {
            var w = await OpenPurchaseAsync(purchase: false, inventory: false);
            var bank = await w.Acc.BankAsync("一銀活存", await w.Acc.AccountAsync("1113"));
            var (pinv, _, allowance) = await OverpaidPinvAsync(w, bank);
            var refund = await PaidAsync(w, bank, 30, 0, null, new PayLine("沖發票", -1050, pinv));
            var payable = await w.Acc.AccountAsync("2171");

            (await MovePaymentAsync(w, refund, "已取消", Manager)).StatusCode.Should().Be(HttpStatusCode.OK);
            var voided = await VoidDebitAsync(w, allowance);
            voided.StatusCode.Should().Be(HttpStatusCode.OK, await BodyOf(voided));
            await ExpectUnpaidAsync(w, pinv, 0, "已結清");
            await w.Acc.PostedVoucherAsync(As(Clerk), "2026-12-16", "轉帳",
                new(await w.Acc.AccountAsync("1113"), 1020, 0, Bank: bank), new(await w.Acc.AccountAsync("6131"), 30, 0),
                new(payable, 0, 1050, Partner: w.Supplier));
            var back = await PaidAsync(w, bank, 0, 0, null, new PayLine("其他", 1050, Account: payable));
            (await PEntriesAsync(w, back, "payment", "付款單號")).Single(e => e.Account == payable).Debit.Should().Be(1050);
        }
    }

    private async Task<long> UsdPaymentBankAsync(PWorld w)
    {
        var res = await w.Acc.PostBankAsync("一銀美金", await w.Acc.AccountAsync("1113"), currency: "USD");
        res.StatusCode.Should().Be(HttpStatusCode.Created, await BodyOf(res));
        return Id(await JsonOf(res));
    }
}
