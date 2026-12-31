using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.AccountingRig;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// ac2r 第二輪審查（#529）：外幣抵用後原幣還有收付時，銀行分錄以原幣淨額換算，逐列捨入的差額進匯差；兩張退款真的同時過帳；
/// 退款手續費上限不收負數。分錄未經會計師確認。
/// </summary>
public abstract partial class AccountingSalesInvoiceTests
{
    /// <summary>銀行收支的（原幣金額、本位幣金額）。</summary>
    private static async Task<List<(decimal Amount, decimal Base)>> BankRowsAsync(AccountingRig acc)
    {
        var e = await acc.F("bank-entry");
        return (await acc.ListAsync("bank-entry")).OrderBy(Id).Select(x => (Num(x, e["金額（存入為正）"]) ?? 0, Num(x, e["本位幣金額"]) ?? 0)).ToList();
    }

    private async Task<HttpResponseMessage> PutFeeCapAsync(AccountingRig acc, long bank, decimal cap)
    {
        var f = await acc.F("bank");
        return await _admin.PutAsJsonAsync($"{Base}/records/{bank}", new
        {
            values = new Dictionary<string, object> { [f["退款手續費上限"]] = cap }, rowVersion = (await acc.GetAsync(bank)).GetProperty("rowVersion").GetString()
        });
    }

    public sealed class OverpaidNet : AccountingSalesInvoiceTests
    {
        private const string BaseIsZero = "換算成本位幣後是 0";

        private async Task<Dictionary<string, object>> UsdHeaderAsync(AccountingRig acc) =>
            new() { ["幣別"] = await acc.CurrencyAsync("USD"), ["匯率"] = 31m, ["稅別"] = await TaxAsync("零稅率") };

        private async Task<long> OverpaidUsdAsync(World w, long bank, decimal amount, Dictionary<string, object> header)
        {
            var sinv = await IssuedInvoiceAsync(w, amount, header);
            await PostedReceiptAsync(w, bank, 0, 0, 31m, new RLine("沖發票", amount, sinv));
            await PriceAllowanceAsync(w, sinv, amount);
            return sinv;
        }

        private async Task<long> OverpaidUsdPinvAsync(PWorld w, long bank, decimal amount, Dictionary<string, object> header)
        {
            var pinv = await PostedPinvAsync(w, amount, header);
            await PaidAsync(w, bank, 0, 0, 31m, new PayLine("沖發票", amount, pinv));
            await PriceDebitAsync(w, pinv, amount);
            return pinv;
        }

        /// <summary>兩列 50.01（各 1,550）抵一列 100（3,100）：本位幣逐列合計剛好 0，銀行實際收付 0.02（換算 1 元），不能漏記。</summary>
        [Theory]
        [InlineData(1)]
        [InlineData(-1)]
        public async Task Foreign_receipt_whose_rounded_lines_cancel_out_still_records_the_bank_movement(int sign)
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var bank = await UsdBankAsync(w);
            var header = await UsdHeaderAsync(w.Acc);
            Task<long> Side(decimal amount, bool positive) => positive ? IssuedInvoiceAsync(w, amount, header) : OverpaidUsdAsync(w, bank, amount, header);
            var (s1, s2, big) = (await Side(50.01m, sign > 0), await Side(50.01m, sign > 0), await Side(100m, sign < 0));
            var before = (await BankRowsAsync(w.Acc)).Count;

            var receipt = await PostedReceiptAsync(w, bank, 0, 0, 31m,
                new RLine("沖發票", sign * 50.01m, s1), new RLine("沖發票", sign * 50.01m, s2), new RLine("沖發票", sign * -100m, big));
            (await HeaderAsync(w, receipt, "實收金額", "receipt")).Should().Be(sign * 0.02m);
            (await BankRowsAsync(w.Acc)).Skip(before).Should().Equal((sign * 0.02m, sign * 1m));
            var sums = await ReceiptSumsAsync(w, receipt);
            sums.Should().BeEquivalentTo(sign > 0
                ? new[] { await Dr(w, "1113", 1), await Cr(w, "1141", 1550), await Cr(w, "1141", 1550), await Dr(w, "1141", 3100), await Cr(w, "7131", 1) }
                : new[] { await Cr(w, "1113", 1), await Dr(w, "1141", 1550), await Dr(w, "1141", 1550), await Cr(w, "1141", 3100), await Dr(w, "7531", 1) });
            sums.Sum(x => x.Item2).Should().Be(sums.Sum(x => x.Item3));
        }

        [Theory]
        [InlineData(1)]
        [InlineData(-1)]
        public async Task Foreign_payment_whose_rounded_lines_cancel_out_still_records_the_bank_movement(int sign)
        {
            var w = await OpenPurchaseAsync(purchase: false, inventory: false);
            var bank = await UsdPaymentBankAsync(w);
            var header = await UsdHeaderAsync(w.Acc);
            Task<long> Side(decimal amount, bool positive) => positive ? PostedPinvAsync(w, amount, header) : OverpaidUsdPinvAsync(w, bank, amount, header);
            var (s1, s2, big) = (await Side(50.01m, sign > 0), await Side(50.01m, sign > 0), await Side(100m, sign < 0));
            var before = (await BankRowsAsync(w.Acc)).Count;

            var payment = await PaidAsync(w, bank, 0, 0, 31m,
                new PayLine("沖發票", sign * 50.01m, s1), new PayLine("沖發票", sign * 50.01m, s2), new PayLine("沖發票", sign * -100m, big));
            (await BankRowsAsync(w.Acc)).Skip(before).Should().Equal((sign * -0.02m, sign * -1m));
            var sums = await PaymentSumsAsync(w, payment);
            sums.Should().BeEquivalentTo(sign > 0
                ? new[] { await PCr(w, "1113", 1), await PDr(w, "2141", 1550), await PDr(w, "2141", 1550), await PCr(w, "2141", 3100), await PDr(w, "7531", 1) }
                : new[] { await PDr(w, "1113", 1), await PCr(w, "2141", 1550), await PCr(w, "2141", 1550), await PDr(w, "2141", 3100), await PCr(w, "7131", 1) });
            sums.Sum(x => x.Item2).Should().Be(sums.Sum(x => x.Item3));
        }

        /// <summary>
        /// 兩列 50.01（各 1,550）加手續費 0.03（換算 1）：銀行用原幣淨額換算，三段各自取整差 1，差額進匯兌損益，傳票照樣平衡。
        /// 收 99.99 → 3,100；退 100.05 → 3,102。
        /// </summary>
        [Theory]
        [InlineData(1)]
        [InlineData(-1)]
        public async Task Foreign_receipt_with_fee_books_the_rounding_difference(int sign)
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var bank = await UsdBankAsync(w);
            await SetFeeCapAsync(w.Acc, bank, 1);
            var header = await UsdHeaderAsync(w.Acc);
            Task<long> Side() => sign > 0 ? IssuedInvoiceAsync(w, 50.01m, header) : OverpaidUsdAsync(w, bank, 50.01m, header);
            var (s1, s2) = (await Side(), await Side());
            var before = (await BankRowsAsync(w.Acc)).Count;

            var receipt = await PostedReceiptAsync(w, bank, 0.03m, 0, 31m, new RLine("沖發票", sign * 50.01m, s1), new RLine("沖發票", sign * 50.01m, s2));
            (await BankRowsAsync(w.Acc)).Skip(before).Should().Equal(sign > 0 ? (99.99m, 3100m) : (-100.05m, -3102m));
            var sums = await ReceiptSumsAsync(w, receipt);
            sums.Should().BeEquivalentTo(sign > 0
                ? new[] { await Dr(w, "1113", 3100), await Dr(w, "6131", 1), await Cr(w, "1141", 1550), await Cr(w, "1141", 1550), await Cr(w, "7131", 1) }
                : new[] { await Cr(w, "1113", 3102), await Dr(w, "6131", 1), await Dr(w, "1141", 1550), await Dr(w, "1141", 1550), await Dr(w, "7531", 1) });
            sums.Sum(x => x.Item2).Should().Be(sums.Sum(x => x.Item3));
        }

        /// <summary>付款側：付 100.05 → 3,102；收回退款 99.99 → 3,100。</summary>
        [Theory]
        [InlineData(1)]
        [InlineData(-1)]
        public async Task Foreign_payment_with_fee_books_the_rounding_difference(int sign)
        {
            var w = await OpenPurchaseAsync(purchase: false, inventory: false);
            var bank = await UsdPaymentBankAsync(w);
            await SetFeeCapAsync(w.Acc, bank, 1);
            var header = await UsdHeaderAsync(w.Acc);
            Task<long> Side() => sign > 0 ? PostedPinvAsync(w, 50.01m, header) : OverpaidUsdPinvAsync(w, bank, 50.01m, header);
            var (s1, s2) = (await Side(), await Side());
            var before = (await BankRowsAsync(w.Acc)).Count;

            var payment = await PaidAsync(w, bank, 0.03m, 0, 31m, new PayLine("沖發票", sign * 50.01m, s1), new PayLine("沖發票", sign * 50.01m, s2));
            (await BankRowsAsync(w.Acc)).Skip(before).Should().Equal(sign > 0 ? (-100.05m, -3102m) : (99.99m, 3100m));
            var sums = await PaymentSumsAsync(w, payment);
            sums.Should().BeEquivalentTo(sign > 0
                ? new[] { await PCr(w, "1113", 3102), await PDr(w, "6131", 1), await PDr(w, "2141", 1550), await PDr(w, "2141", 1550), await PDr(w, "7531", 1) }
                : new[] { await PDr(w, "1113", 3100), await PDr(w, "6131", 1), await PCr(w, "2141", 1550), await PCr(w, "2141", 1550), await PCr(w, "7131", 1) });
            sums.Sum(x => x.Item2).Should().Be(sums.Sum(x => x.Item3));
        }

        /// <summary>原幣還有收付、換算成本位幣卻是 0：分錄記不下來，過帳時擋下並說明，不默默略過；草稿先存得住，改好再過帳。</summary>
        [Theory]
        [InlineData(1)]
        [InlineData(-1)]
        public async Task Foreign_net_amount_that_converts_to_zero_is_refused(int sign)
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var bank = await UsdBankAsync(w);
            var header = await UsdHeaderAsync(w.Acc);
            var over = await OverpaidUsdAsync(w, bank, sign > 0 ? 100m : 100.01m, header);
            var open = await IssuedInvoiceAsync(w, sign > 0 ? 100.01m : 100m, header);
            var draft = await ReceiptDraftAsync(w, bank, 0, 0, 31m,
                new RLine("沖發票", sign > 0 ? 100.01m : 100m, open), new RLine("沖發票", sign > 0 ? -100m : -100.01m, over));
            var vouchers = await VoucherCountAsync(w);
            var res = await MoveReceiptAsync(w, draft, "已過帳");
            res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await BodyOf(res));
            (await BodyOf(res)).Should().Contain(BaseIsZero);
            (await VoucherCountAsync(w)).Should().Be(vouchers);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(-1)]
        public async Task Foreign_net_payment_that_converts_to_zero_is_refused(int sign)
        {
            var w = await OpenPurchaseAsync(purchase: false, inventory: false);
            var bank = await UsdPaymentBankAsync(w);
            var header = await UsdHeaderAsync(w.Acc);
            var over = await OverpaidUsdPinvAsync(w, bank, sign > 0 ? 100m : 100.01m, header);
            var open = await PostedPinvAsync(w, sign > 0 ? 100.01m : 100m, header);
            var draft = await PaymentDraftAsync(w, bank, 0, 0, 31m,
                new PayLine("沖發票", sign > 0 ? 100.01m : 100m, open), new PayLine("沖發票", sign > 0 ? -100m : -100.01m, over));
            var vouchers = (await w.Acc.ListAsync("voucher")).Count;
            var res = await MovePaymentAsync(w, draft, "已付款");
            res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await BodyOf(res));
            (await BodyOf(res)).Should().Contain(BaseIsZero);
            (await w.Acc.ListAsync("voucher")).Should().HaveCount(vouchers);
        }

        /// <summary>手續費上限只收空白或非負數；0 等於不准帶手續費。</summary>
        [Fact]
        public async Task Refund_fee_limit_cannot_be_negative()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var bank = await TwdBankAsync(w);
            var negative = await PutFeeCapAsync(w.Acc, bank, -1);
            negative.StatusCode.Should().Be(HttpStatusCode.BadRequest, await BodyOf(negative));
            (await BodyOf(negative)).Should().Contain("退款手續費上限不能是負數");
            var zero = await PutFeeCapAsync(w.Acc, bank, 0);
            zero.StatusCode.Should().Be(HttpStatusCode.OK, await BodyOf(zero));
            await SetFeeCapAsync(w.Acc, bank, null);
        }
    }

    /// <summary>並行案例單獨一類，進 PostgreSQL 雙跑集。</summary>
    [Trait("Category", "Postgres")]
    public sealed class OverpaidRace : AccountingSalesInvoiceTests
    {
        /// <summary>
        /// 兩張全額退款草稿從兩個獨立請求（各自的 scope 與連線）同時過帳：恰好一張成功，輸的那張整筆回滾——
        /// 沒有傳票、沒有銀行收支、還是草稿，發票的退款累計只算一次。
        /// </summary>
        [Fact]
        public async Task Two_refunds_posted_at_the_same_time_only_one_succeeds()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var bank = await TwdBankAsync(w);
            var (a, _, _) = await OverpaidAsync(w, bank);
            var ids = new[]
            {
                await ReceiptDraftAsync(w, bank, 0, 0, null, new RLine("沖發票", -1050, a)), await ReceiptDraftAsync(w, bank, 0, 0, null, new RLine("沖發票", -1050, a))
            };
            var f = await w.Acc.F("receipt");
            var (posted, draft) = (await w.Acc.Opt("receipt", "狀態", "已過帳"), await w.Acc.Opt("receipt", "狀態", "草稿"));
            var versions = new List<string?>();
            foreach (var id in ids) versions.Add((await w.Acc.GetAsync(id)).GetProperty("rowVersion").GetString());
            var (vouchers, bankRows) = (await VoucherCountAsync(w), (await BankRowsAsync(w.Acc)).Count);

            using var start = new Barrier(2);
            var results = await Task.WhenAll(ids.Select((id, i) => Task.Run(async () =>
            {
                var client = As(Cashier);
                start.SignalAndWait();
                return await client.PutAsJsonAsync($"{Base}/records/{id}",
                    new { values = new Dictionary<string, object> { [f["狀態"]] = posted }, rowVersion = versions[i] });
            })));

            results.Count(r => r.StatusCode == HttpStatusCode.OK).Should().Be(1, string.Join(" | ", await Task.WhenAll(results.Select(BodyOf))));
            var lost = results.Single(r => r.StatusCode != HttpStatusCode.OK);
            lost.StatusCode.Should().BeOneOf(HttpStatusCode.BadRequest, HttpStatusCode.Conflict);
            (await BodyOf(lost)).Should().Contain(RefundNotReopen);
            (await HeaderAsync(w, a, "已退款或抵用")).Should().Be(1050);
            await ExpectOpenAsync(w, a, 0, "已結清");
            (await VoucherCountAsync(w)).Should().Be(vouchers + 1);
            (await BankRowsAsync(w.Acc)).Skip(bankRows).Should().Equal((-1050m, -1050m));
            var loser = ids[Array.IndexOf(results, lost)];
            Str(await w.Acc.GetAsync(loser), f["狀態"]).Should().Be(draft);
            (await ReceiptEntriesAsync(w, ids.Single(x => x != loser))).Should().HaveCount(2);
        }
    }
}
