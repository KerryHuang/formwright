using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.AccountingRig;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s3c5 收款（設計 §7.6、§9、§20 T-RC1～T-RC7）：收款單沖發票、手續費與短收、已實現匯差、預收與沖預收、發票自動結清、應收帳齡。
/// 收款由出納 keeper01 建立與過帳，取消已過帳收款用會計主管 ops01。
/// </summary>
public abstract partial class AccountingSalesInvoiceTests
{
    private sealed record RLine(string Kind, decimal Amount, long? Invoice = null, long? Account = null);

    private async Task<long> TwdBankAsync(World w) => await w.Acc.BankAsync("一銀活存", await w.Acc.AccountAsync("1113"));

    /// <summary>美金帳戶；一個科目只對應一個銀行帳戶，同一測試已有新台幣帳戶時給別的銀行類科目。</summary>
    private async Task<long> UsdBankAsync(World w, string account = "1113")
    {
        var res = await w.Acc.PostBankAsync("一銀美金", await w.Acc.AccountAsync(account), currency: "USD");
        res.StatusCode.Should().Be(HttpStatusCode.Created, await BodyOf(res));
        return Id(await JsonOf(res));
    }

    /// <summary>出納建收款單草稿；<paramref name="rate"/> 不給就用預設（本位幣是 1）。</summary>
    private async Task<HttpResponseMessage> PostReceiptAsync(World w, long bank, decimal fee, decimal shortfall, decimal? rate, params RLine[] lines)
    {
        var h = await w.Acc.F("receipt");
        var l = await w.Acc.F("receipt-line");
        var values = new Dictionary<string, object> { [h["客戶"]] = w.Customer, [h["收款帳戶"]] = bank, [h["手續費"]] = fee, [h["短收"]] = shortfall };
        if (rate is { } r) values[h["收款匯率"]] = r;
        var rows = new List<object>();
        foreach (var x in lines)
        {
            var v = new Dictionary<string, object> { [l["類別"]] = await w.Acc.Opt("receipt-line", "類別", x.Kind), [l["金額"]] = x.Amount };
            if (x.Invoice is { } inv) v[l["銷項發票"]] = inv;
            if (x.Account is { } acc) v[l["科目"]] = acc;
            rows.Add(new { values = v });
        }
        return await As(Cashier).PostAsJsonAsync($"{Base}/modules/{w.Acc.Key("receipt")}/records", new
        {
            values, details = new Dictionary<string, object[]> { [w.Acc.Key("receipt-line")] = [.. rows] }
        });
    }

    private async Task<long> ReceiptDraftAsync(World w, long bank, decimal fee, decimal shortfall, decimal? rate, params RLine[] lines)
    {
        var res = await PostReceiptAsync(w, bank, fee, shortfall, rate, lines);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await BodyOf(res));
        return Id(await JsonOf(res));
    }

    private async Task<HttpResponseMessage> MoveReceiptAsync(World w, long id, string state, string user = Cashier) =>
        await w.Acc.TransitionAsync(As(user), await w.Acc.GetAsync(id), "receipt", state);

    private async Task<long> PostedReceiptAsync(World w, long bank, decimal fee, decimal shortfall, decimal? rate, params RLine[] lines)
    {
        var id = await ReceiptDraftAsync(w, bank, fee, shortfall, rate, lines);
        var posted = await MoveReceiptAsync(w, id, "已過帳");
        posted.StatusCode.Should().Be(HttpStatusCode.OK, await BodyOf(posted));
        return id;
    }

    private async Task<string?> InvoiceStatusAsync(World w, long sinv) =>
        Str(await w.Acc.GetAsync(sinv), (await w.Acc.F("sinv"))["狀態"]);

    private async Task<long> IssuedInvoiceAsync(World w, decimal amount, Dictionary<string, object>? header = null)
    {
        var sinv = await InvoiceDraftAsync(w, header, Line("顧問費", 1, amount));
        await IssueOk(w, sinv);
        return sinv;
    }

    private async Task<List<(long Account, decimal Debit, decimal Credit, JsonElement Row)>> ReceiptEntriesAsync(World w, long receipt) =>
        await EntriesAsync(w, (await VouchersOfReceiptAsync(w, receipt)).Should().ContainSingle().Subject);

    private async Task<List<JsonElement>> VouchersOfReceiptAsync(World w, long receipt)
    {
        var no = Str(await w.Acc.GetAsync(receipt), (await w.Acc.F("receipt"))["收款單號"]);
        var v = await w.Acc.F("voucher");
        var list = new List<JsonElement>();
        foreach (var x in (await w.Acc.ListAsync("voucher")).Where(x => Str(x, v["來源單號"]) == no)) list.Add(await w.Acc.GetAsync(Id(x)));
        return list;
    }

    /// <summary>照過期訊息復原：刪掉收款單上這張發票的明細，同一次存檔重新挑選它（新列重新記下剩餘額）。</summary>
    private async Task RepickAsync(World w, long receipt, long sinv, decimal amount)
    {
        var l = await w.Acc.F("receipt-line");
        var record = await w.Acc.GetAsync(receipt);
        var old = Lines(w, record, "receipt-line").Single(r => Num(r, l["銷項發票"]) == sinv);
        var res = await As(Cashier).PutAsJsonAsync($"{Base}/records/{receipt}", new
        {
            values = new Dictionary<string, object>(),
            details = new Dictionary<string, object[]>
            {
                [w.Acc.Key("receipt-line")] =
                [
                    new { id = Id(old), values = new Dictionary<string, object>(), rowVersion = old.GetProperty("rowVersion").GetString(), _delete = true },
                    new { values = new Dictionary<string, object> { [l["類別"]] = await w.Acc.Opt("receipt-line", "類別", "沖發票"), [l["銷項發票"]] = sinv, [l["金額"]] = amount } },
                ]
            },
            rowVersion = record.GetProperty("rowVersion").GetString()
        });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await BodyOf(res));
    }

    /// <summary>xUnit 同一類別內的測試依序跑；拆成巢狀類別才能和其他類別平行、分到不同 CI 分片（s3c6 CI 第 4 份逾時）。</summary>
    public sealed class Receipts : AccountingSalesInvoiceTests
    {
        // ---- T-RC1：部分收款、收足結清、取消回到已開立 ----
        [Fact]
        public async Task T_RC1_PartialThenFull_SettlesTheInvoice_CancelReopensIt()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var bank = await TwdBankAsync(w);
            var sinv = await IssuedInvoiceAsync(w, 10000);   // 含稅 10500
            (await HeaderAsync(w, sinv, "未收金額")).Should().Be(10500);

            await PostedReceiptAsync(w, bank, 0, 0, null, new RLine("沖發票", 5000, sinv));
            (await HeaderAsync(w, sinv, "已收金額")).Should().Be(5000);
            (await HeaderAsync(w, sinv, "未收金額")).Should().Be(5500);
            (await InvoiceStatusAsync(w, sinv)).Should().Be(await w.Acc.Opt("sinv", "狀態", "已開立"));

            var second = await PostedReceiptAsync(w, bank, 0, 0, null, new RLine("沖發票", 5500, sinv));
            (await HeaderAsync(w, sinv, "未收金額")).Should().Be(0);
            (await InvoiceStatusAsync(w, sinv)).Should().Be(await w.Acc.Opt("sinv", "狀態", "已結清"), "未收金額 ≤ 0 自動轉已結清（K-05）");

            (await MoveReceiptAsync(w, second, "已取消")).StatusCode.Should().Be(HttpStatusCode.BadRequest, "出納不能取消已過帳的收款（轉移只開放會計主管）");
            var cancelled = await MoveReceiptAsync(w, second, "已取消", Manager);
            cancelled.StatusCode.Should().Be(HttpStatusCode.OK, await BodyOf(cancelled));
            (await HeaderAsync(w, sinv, "未收金額")).Should().Be(5500);
            (await InvoiceStatusAsync(w, sinv)).Should().Be(await w.Acc.Opt("sinv", "狀態", "已開立"), "取消收款後自動轉回已開立");
            (await VouchersOfReceiptAsync(w, second)).Should().HaveCount(2, "取消以沖銷傳票反轉，原傳票保留");
        }

        // ---- T-RC2：手續費與短收 ----
        [Fact]
        public async Task T_RC2_FeeAndShortfall_PostToTheirAccounts()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var bank = await TwdBankAsync(w);
            var sinv = await IssuedInvoiceAsync(w, 10000);
            var receipt = await PostedReceiptAsync(w, bank, 30, 20, null, new RLine("沖發票", 10500, sinv));
            (await HeaderAsync(w, receipt, "實收金額", "receipt")).Should().Be(10450);

            var entries = await ReceiptEntriesAsync(w, receipt);
            entries.Select(e => (e.Account, e.Debit, e.Credit)).Should().BeEquivalentTo(new[]
            {
                (await w.Acc.AccountAsync("1113"), 10450m, 0m),
                (await w.Acc.AccountAsync("6131"), 30m, 0m),
                (await w.Acc.AccountAsync("4191"), 20m, 0m),
                (await w.Acc.AccountAsync("1141"), 0m, 10500m),
            });
            var l = await w.Acc.F("voucher-line");
            var ar = entries.Single(e => e.Credit == 10500).Row;
            Num(ar, l["來源銷項發票"]).Should().Be(sinv);
            Num(ar, l["往來對象"]).Should().Be(w.Customer);
            Num(entries.Single(e => e.Debit == 10450).Row, l["銀行帳戶"]).Should().Be(bank);
            (await InvoiceStatusAsync(w, sinv)).Should().Be(await w.Acc.Opt("sinv", "狀態", "已結清"), "手續費與短收不影響沖帳金額");

            var tooMuch = await PostReceiptAsync(w, bank, 600, 0, null, new RLine("其他", 500, Account: await w.Acc.AccountAsync("4611")));
            tooMuch.StatusCode.Should().Be(HttpStatusCode.BadRequest, "手續費超過明細合計，實收是負數");
        }

        // ---- T-RC3：已實現匯差（§7.6.2 的例子） ----
        [Fact]
        public async Task T_RC3_ForeignReceipt_RealisedExchangeGainAndLoss()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var usd = await w.Acc.CurrencyAsync("USD");
            var bank = await UsdBankAsync(w);
            var zero = await TaxAsync("零稅率");
            var sinv = await IssuedInvoiceAsync(w, 1000, new() { ["幣別"] = usd, ["匯率"] = 31.0m, ["稅別"] = zero });

            var receipt = await PostedReceiptAsync(w, bank, 10, 0, 31.5m, new RLine("沖發票", 1000, sinv));
            var record = await w.Acc.GetAsync(receipt);
            var h = await w.Acc.F("receipt");
            Num(record, h["實收金額"]).Should().Be(990);
            Num(record, h["明細本位幣合計"]).Should().Be(31500);
            Num(record, h["本位幣手續費"]).Should().Be(315);
            Num(record, h["本位幣實收"]).Should().Be(31185);
            Num(record, h["匯差合計"]).Should().Be(500);
            Num(record, h["幣別"]).Should().Be(usd, "表頭幣別由收款帳戶鎖定");

            var entries = await ReceiptEntriesAsync(w, receipt);
            entries.Select(e => (e.Account, e.Debit, e.Credit)).Should().BeEquivalentTo(new[]
            {
                (await w.Acc.AccountAsync("1113"), 31185m, 0m),
                (await w.Acc.AccountAsync("6131"), 315m, 0m),
                (await w.Acc.AccountAsync("1141"), 0m, 31000m),
                (await w.Acc.AccountAsync("7131"), 0m, 500m),
            });
            var l = await w.Acc.F("voucher-line");
            Num(entries.Single(e => e.Credit == 31000).Row, l["原幣金額（借正貸負）"]).Should().Be(-1000);

            // 匯率下降：同樣 1000 美金在 30.6 收到，記兌換損失 400
            var second = await IssuedInvoiceAsync(w, 1000, new() { ["幣別"] = usd, ["匯率"] = 31.0m, ["稅別"] = zero });
            var loss = await PostedReceiptAsync(w, bank, 0, 0, 30.6m, new RLine("沖發票", 1000, second));
            (await ReceiptEntriesAsync(w, loss)).Select(e => (e.Account, e.Debit, e.Credit)).Should().BeEquivalentTo(new[]
            {
                (await w.Acc.AccountAsync("1113"), 30600m, 0m),
                (await w.Acc.AccountAsync("7531"), 400m, 0m),
                (await w.Acc.AccountAsync("1141"), 0m, 31000m),
            });
        }

        // ---- T-RC4：超收、多收改預收、外幣預收 ----
        [Fact]
        public async Task T_RC4_OverReceipt409_ExtraAsAdvanceOk_ForeignAdvance400()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var bank = await TwdBankAsync(w);
            var sinv = await IssuedInvoiceAsync(w, 10000);

            var over = await ReceiptDraftAsync(w, bank, 0, 0, null, new RLine("沖發票", 11000, sinv));
            var posted = await MoveReceiptAsync(w, over, "已過帳");
            posted.StatusCode.Should().Be(HttpStatusCode.Conflict, "超過發票未收金額：" + await BodyOf(posted));
            (await BodyOf(posted)).Should().Contain("累計收款（不含退款）會是 11000，上限 10500");
            (await HeaderAsync(w, sinv, "已收金額")).Should().Be(0, "被擋下的過帳不留痕跡");

            var split = await PostedReceiptAsync(w, bank, 0, 0, null, new RLine("沖發票", 10500, sinv), new RLine("預收", 500));
            var entries = await ReceiptEntriesAsync(w, split);
            entries.Should().Contain(e => e.Account == w.Acc.AccountAsync("2311").Result && e.Credit == 500, "多收的改記預收貨款");
            entries.Should().Contain(e => e.Account == w.Acc.AccountAsync("1113").Result && e.Debit == 11000);

            var usdBank = await UsdBankAsync(w, "1112");
            var foreign = await PostReceiptAsync(w, usdBank, 0, 0, 31m, new RLine("預收", 100));
            foreign.StatusCode.Should().Be(HttpStatusCode.BadRequest, "外幣不收預收");
            (await BodyOf(foreign)).Should().Contain("本位幣");
        }

        // ---- T-RC5：預收與沖預收 ----
        [Fact]
        public async Task T_RC5_AdvanceThenOffset_NoBankLineNoBankEntry()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var bank = await TwdBankAsync(w);
            var advance = await PostedReceiptAsync(w, bank, 0, 0, null, new RLine("預收", 3000));
            (await ReceiptEntriesAsync(w, advance)).Select(e => (e.Account, e.Debit, e.Credit)).Should().BeEquivalentTo(new[]
            {
                (await w.Acc.AccountAsync("1113"), 3000m, 0m), (await w.Acc.AccountAsync("2311"), 0m, 3000m),
            });
            var bankEntries = (await w.Acc.ListAsync("bank-entry")).Count;

            var sinv = await IssuedInvoiceAsync(w, 3000, new() { ["稅別"] = await TaxAsync("零稅率") });
            (await HeaderAsync(w, sinv, "未收金額")).Should().Be(3000);
            var offset = await PostedReceiptAsync(w, bank, 0, 0, null, new RLine("沖發票", 3000, sinv), new RLine("預收", -3000));
            (await HeaderAsync(w, offset, "實收金額", "receipt")).Should().Be(0);
            (await ReceiptEntriesAsync(w, offset)).Select(e => (e.Account, e.Debit, e.Credit)).Should().BeEquivalentTo(new[]
            {
                (await w.Acc.AccountAsync("2311"), 3000m, 0m), (await w.Acc.AccountAsync("1141"), 0m, 3000m),
            }, "沖預收沒有銀行分錄");
            (await w.Acc.ListAsync("bank-entry")).Should().HaveCount(bankEntries, "沒有新的銀行收支");
            (await InvoiceStatusAsync(w, sinv)).Should().Be(await w.Acc.Opt("sinv", "狀態", "已結清"));
        }

        // ---- T-RC6：收款幣別要等於發票幣別 ----
        [Fact]
        public async Task T_RC6_UsdReceiptCannotPickTwdInvoice()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var twdInvoice = await IssuedInvoiceAsync(w, 1000);
            var usdInvoice = await IssuedInvoiceAsync(w, 100, new() { ["幣別"] = await w.Acc.CurrencyAsync("USD"), ["匯率"] = 31m, ["稅別"] = await TaxAsync("零稅率") });
            var usdBank = await UsdBankAsync(w);

            var pick = (await w.Acc.F("receipt-line"))["銷項發票"];
            var h = await w.Acc.F("receipt");
            var url = $"{Base}/fields/{pick["f_".Length..]}/line-options?match.{h["客戶"]}={w.Customer}&match.{h["幣別"]}={await w.Acc.CurrencyAsync("USD")}";
            var options = await JsonOf(await As(Cashier).GetAsync(url));
            options.GetProperty("items").EnumerateArray().Select(i => long.Parse(i.GetProperty("id").GetString()!)).Should().Equal([usdInvoice], "挑選器只列同客戶、同幣別、已開立的發票");
            var amount = (await w.Acc.F("receipt-line"))["金額"];
            options.GetProperty("items")[0].GetProperty("defaults").GetProperty(amount).GetDecimal().Should().Be(100, "選入時帶未收金額");

            var direct = await PostReceiptAsync(w, usdBank, 0, 0, 31m, new RLine("沖發票", 1000, twdInvoice));
            direct.StatusCode.Should().Be(HttpStatusCode.BadRequest, "直接送新台幣發票：" + await BodyOf(direct));
        }

        // ---- T-RC7：應收帳齡 ----
        [Fact]
        public async Task T_RC7_Aging_BucketsOpenAmountByDueDate_SettledExcluded()
        {
            _app.Clock.Fixed = new DateTime(2026, 12, 31, 10, 0, 0);
            var w = await OpenAsync(sales: false, inventory: false);
            var bank = await TwdBankAsync(w);
            // 到期日 11-15（發票日 10-16＋30 天）的未收 → 31–60 天；12-20 開立、30 天的未到期；已結清的不出現
            var late = await IssuedInvoiceAsync(w, 1000, new() { ["發票日期"] = "2026-10-16", ["收款天數"] = 30 });
            Str(await w.Acc.GetAsync(late), (await w.Acc.F("sinv"))["到期日"]).Should().Be("2026-11-15");
            await IssuedInvoiceAsync(w, 2000, new() { ["發票日期"] = "2026-12-20", ["收款天數"] = 30 });
            var paid = await IssuedInvoiceAsync(w, 4000, new() { ["發票日期"] = "2026-09-01" });
            await PostedReceiptAsync(w, bank, 0, 0, null, new RLine("沖發票", 4200, paid));
            await PostedReceiptAsync(w, bank, 0, 0, null, new RLine("沖發票", 50, late));

            var report = await w.Acc.RunAsync("應收帳齡");
            var statement = report.GetProperty("statement");
            statement.GetProperty("columns").EnumerateArray().Select(c => c.GetProperty("label").GetString())
                .Should().Equal(["未到期", "31–60 天", "合計"]);
            var ar = statement.GetProperty("lines").EnumerateArray().Single(l => l.GetProperty("id").GetString() == "ar");
            ar.GetProperty("values").EnumerateArray().Select(v => v.GetDecimal()).Should().Equal([2100m, 1000m, 3100m], "1050 − 50 收款；已結清的 4200 不出現");
        }
    }

    /// <summary>收款的到期日、匯率、快照過期與換客戶等細節。</summary>
    public sealed class ReceiptDetails : AccountingSalesInvoiceTests
    {
        /// <summary>月結：到期日是發票日月底再加天數（§5.6），天數與月結從客戶帶入。</summary>
        [Fact]
        public async Task DueDate_MonthEndTerm_FromTheCustomer()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var p = await FieldsByLabel(_admin, "master-partner");
            var current = await JsonOf(await _admin.GetAsync($"{Base}/records/{w.Customer}"));
            var put = await _admin.PutAsJsonAsync($"{Base}/records/{w.Customer}", new
            {
                values = new Dictionary<string, object> { [p["收款天數"]] = 30, [p["收款月結起算"]] = true }, rowVersion = current.GetProperty("rowVersion").GetString()
            });
            put.StatusCode.Should().Be(HttpStatusCode.OK, await BodyOf(put));
            var sinv = await InvoiceDraftAsync(w, new() { ["發票日期"] = "2026-12-05" }, Line("顧問費", 1, 1000));
            var f = await w.Acc.F("sinv");
            var record = await w.Acc.GetAsync(sinv);
            Num(record, f["收款天數"]).Should().Be(30);
            Str(record, f["到期日"]).Should().Be("2027-01-30", "12 月底＋30 天");
        }

        /// <summary>§6.7：發票的開立日期在已鎖定的期間，收款日期在未鎖定的期間時，照樣能收款、自動轉已結清，取消收款也能轉回已開立。</summary>
        [Fact]
        public async Task LockedInvoicePeriod_ReceiptInOpenPeriod_StillSettlesAndReopens()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var bank = await TwdBankAsync(w);
            var sinv = await IssuedInvoiceAsync(w, 1000, new() { ["發票日期"] = "2026-10-15" });
            var group = (await JsonOf(await _admin.GetAsync($"{Base}/period-locks"))).GetProperty("groups").EnumerateArray()
                .Single(g => g.GetProperty("code").GetString() == "acc-period");
            var locked = await As(Manager).PutAsJsonAsync($"{Base}/period-locks/acc-period/through",
                new { through = "2026-10-31", reason = (string?)null, rowVersion = group.GetProperty("rowVersion").GetString() });
            locked.StatusCode.Should().Be(HttpStatusCode.OK, await BodyOf(locked));

            var receipt = await PostedReceiptAsync(w, bank, 0, 0, null, new RLine("沖發票", 1050, sinv));
            (await InvoiceStatusAsync(w, sinv)).Should().Be(await w.Acc.Opt("sinv", "狀態", "已結清"), "發票在鎖定期間也能自動轉已結清");
            var cancelled = await MoveReceiptAsync(w, receipt, "已取消", Manager);
            cancelled.StatusCode.Should().Be(HttpStatusCode.OK, await BodyOf(cancelled));
            (await InvoiceStatusAsync(w, sinv)).Should().Be(await w.Acc.Opt("sinv", "狀態", "已開立"));
        }

        /// <summary>審查必修 1：收款匯率 0 或負數會讓銀行入帳變 0、整筆記兌換損失，後端要擋。</summary>
        [Theory]
        [InlineData(0)]
        [InlineData(-31)]
        public async Task ReceiptRate_ZeroOrNegative_Rejected(decimal rate)
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var usdBank = await UsdBankAsync(w);
            var res = await PostReceiptAsync(w, usdBank, 0, 0, rate, new RLine("其他", 100, Account: await w.Acc.AccountAsync("7131")));
            res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await BodyOf(res));
            (await BodyOf(res)).Should().Contain("收款匯率要大於 0");
        }

        /// <summary>
        /// 審查必修 2：外幣分次收款逐列取位會留本位幣尾差（反例：零稅率 USD 1、匯率 31.4，應收本位幣 31；兩次各收 0.50 各算 16，合計 32）。
        /// 把原幣收足的那一列改沖發票剩餘本位幣，差額進匯差：分次收足、同一張收款沖多張發票、取消後重收，本位幣應收都回到 0。
        /// </summary>
        [Fact]
        public async Task ForeignPartialReceipts_LastOneClearsTheBaseRemainder()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var usd = await w.Acc.CurrencyAsync("USD");
            var bank = await UsdBankAsync(w);
            var zero = await TaxAsync("零稅率");
            async Task<long> Usd1() => await IssuedInvoiceAsync(w, 1, new() { ["幣別"] = usd, ["匯率"] = 31.4m, ["稅別"] = zero });
            async Task<decimal> ArCreditAsync(long receipt)
            {
                var ar = await w.Acc.AccountAsync("1141");
                return (await ReceiptEntriesAsync(w, receipt)).Where(e => e.Account == ar).Sum(e => e.Credit - e.Debit);
            }

            var sinv = await Usd1();
            (await HeaderAsync(w, sinv, "未收本位幣")).Should().Be(31);
            var first = await PostedReceiptAsync(w, bank, 0, 0, 31.4m, new RLine("沖發票", 0.5m, sinv));
            (await ArCreditAsync(first)).Should().Be(16, "部分收款照發票匯率取位");
            var second = await PostedReceiptAsync(w, bank, 0, 0, 31.4m, new RLine("沖發票", 0.5m, sinv));
            (await ArCreditAsync(second)).Should().Be(15, "原幣收足的那一筆沖剩餘本位幣");
            (await HeaderAsync(w, sinv, "未收金額")).Should().Be(0);
            (await HeaderAsync(w, sinv, "未收本位幣")).Should().Be(0);
            (await InvoiceStatusAsync(w, sinv)).Should().Be(await w.Acc.Opt("sinv", "狀態", "已結清"));

            // 取消第二筆後重收：重新挑選時記下的剩餘本位幣是 15
            (await MoveReceiptAsync(w, second, "已取消", Manager)).StatusCode.Should().Be(HttpStatusCode.OK);
            (await HeaderAsync(w, sinv, "未收本位幣")).Should().Be(15);
            var again = await PostedReceiptAsync(w, bank, 0, 0, 31.4m, new RLine("沖發票", 0.5m, sinv));
            (await ArCreditAsync(again)).Should().Be(15);
            (await HeaderAsync(w, sinv, "未收本位幣")).Should().Be(0);

            // 同一張收款沖多張發票：每張各自收足
            var (a, b) = (await Usd1(), await Usd1());
            await PostedReceiptAsync(w, bank, 0, 0, 31.4m, new RLine("沖發票", 0.5m, a), new RLine("沖發票", 0.5m, b));
            var both = await PostedReceiptAsync(w, bank, 0, 0, 31.4m, new RLine("沖發票", 0.5m, a), new RLine("沖發票", 0.5m, b));
            (await ArCreditAsync(both)).Should().Be(30);
            (await HeaderAsync(w, a, "未收本位幣")).Should().Be(0);
            (await HeaderAsync(w, b, "未收本位幣")).Should().Be(0);

            // 同一張發票在同一張收款分兩列收足：本位幣會留尾差，過帳擋下、請合併成一列
            var c = await Usd1();
            var split = await ReceiptDraftAsync(w, bank, 0, 0, 31.4m, new RLine("沖發票", 0.5m, c), new RLine("沖發票", 0.5m, c));
            var blocked = await MoveReceiptAsync(w, split, "已過帳");
            blocked.StatusCode.Should().NotBe(HttpStatusCode.OK);
            (await BodyOf(blocked)).Should().Contain("合併成一列");
            (await HeaderAsync(w, c, "未收本位幣")).Should().Be(31, "被擋下的過帳不留痕跡");
        }

        /// <summary>
        /// 複審必修 2：挑選後發票被別張收款或折讓異動，收款單記下的剩餘額過期，過帳被擋；照訊息「刪掉這一列、重新挑選這張發票」就能過帳，
        /// 原幣與本位幣都歸 0。USD 1、匯率 31.4、零稅率。
        /// </summary>
        [Fact]
        public async Task StaleReceiptSnapshot_IsBlocked_ThenRepickingTheInvoiceRecovers()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var usd = await w.Acc.CurrencyAsync("USD");
            var bank = await UsdBankAsync(w);
            var zero = await TaxAsync("零稅率");
            async Task<long> Usd1() => await IssuedInvoiceAsync(w, 1, new() { ["幣別"] = usd, ["匯率"] = 31.4m, ["稅別"] = zero });
            async Task Cleared(long sinv)
            {
                (await HeaderAsync(w, sinv, "未收金額")).Should().Be(0);
                (await HeaderAsync(w, sinv, "未收本位幣")).Should().Be(0);
            }
            async Task Blocked(long receipt)
            {
                var res = await MoveReceiptAsync(w, receipt, "已過帳");
                res.StatusCode.Should().NotBe(HttpStatusCode.OK);
                (await BodyOf(res)).Should().Contain("重新挑選這張發票");
            }

            // 兩張預建草稿交錯過帳：第二張記下的是收第一張之前的剩餘額
            var sinv = await Usd1();
            var d1 = await ReceiptDraftAsync(w, bank, 0, 0, 31.4m, new RLine("沖發票", 0.5m, sinv));
            var d2 = await ReceiptDraftAsync(w, bank, 0, 0, 31.4m, new RLine("沖發票", 0.5m, sinv));
            (await MoveReceiptAsync(w, d1, "已過帳")).StatusCode.Should().Be(HttpStatusCode.OK);
            await Blocked(d2);
            (await HeaderAsync(w, sinv, "未收本位幣")).Should().Be(15, "被擋下的過帳不留痕跡");
            await RepickAsync(w, d2, sinv, 0.5m);
            (await MoveReceiptAsync(w, d2, "已過帳")).StatusCode.Should().Be(HttpStatusCode.OK);
            await Cleared(sinv);

            // 0.30／0.30／0.40，取消中間一張後重收 0.30
            var three = await Usd1();
            await PostedReceiptAsync(w, bank, 0, 0, 31.4m, new RLine("沖發票", 0.3m, three));
            var middle = await PostedReceiptAsync(w, bank, 0, 0, 31.4m, new RLine("沖發票", 0.3m, three));
            await PostedReceiptAsync(w, bank, 0, 0, 31.4m, new RLine("沖發票", 0.4m, three));
            await Cleared(three);
            (await MoveReceiptAsync(w, middle, "已取消", Manager)).StatusCode.Should().Be(HttpStatusCode.OK);
            await PostedReceiptAsync(w, bank, 0, 0, 31.4m, new RLine("沖發票", 0.3m, three));
            await Cleared(three);

            // 收 0.50、折讓 0.25、再收 0.25：末張在折讓前就挑好
            var allowed = await Usd1();
            await PostedReceiptAsync(w, bank, 0, 0, 31.4m, new RLine("沖發票", 0.5m, allowed));
            var last = await ReceiptDraftAsync(w, bank, 0, 0, 31.4m, new RLine("沖發票", 0.25m, allowed));
            var line = Lines(w, await w.Acc.GetAsync(allowed))[0];
            var allowance = await AllowanceDraftAsync(w, allowed, (line, "價格折讓", 0, 0.25m));
            await IssueOk(w, allowance, null, "sallow");
            await Blocked(last);
            await RepickAsync(w, last, allowed, 0.25m);
            (await MoveReceiptAsync(w, last, "已過帳")).StatusCode.Should().Be(HttpStatusCode.OK);
            await Cleared(allowed);
        }

        /// <summary>
        /// s3c5 走查：收款匯率是表頭帶值鏈（匯率表）由伺服器求值；畫面留空送出時後端帶出匯率，匯率表查不到時後端 400。
        /// </summary>
        [Fact]
        public async Task ReceiptRate_LeftBlank_IsLookedUpByTheServer_AndRejectedWhenMissing()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var bank = await UsdBankAsync(w);
            var other = await w.Acc.AccountAsync("7131");
            var missing = await PostReceiptAsync(w, bank, 0, 0, null, new RLine("其他", 10, Account: other));
            missing.StatusCode.Should().Be(HttpStatusCode.BadRequest, await BodyOf(missing));

            var f = await FieldsByLabel(_admin, "master-rate");
            var types = await FieldsByLabel(_admin, "master-rate-type");
            var list = await JsonOf(await _admin.GetAsync($"{Base}/modules/master-rate-type/records/paged?currentPage=1&pagesSize=100"));
            var spotBuy = list.GetProperty("items").EnumerateArray().Single(r => r.GetProperty("values").GetProperty(types["代碼"]).GetString() == "spot-buy");
            var rate = await _admin.PostAsJsonAsync($"{Base}/modules/master-rate/records", new
            {
                values = new Dictionary<string, object>
                {
                    [f["幣別"]] = await w.Acc.CurrencyAsync("USD"), [f["匯率種類"]] = Id(spotBuy), [f["日期"]] = "2020-01-01", [f["匯率"]] = 31.8m
                }
            });
            rate.StatusCode.Should().Be(HttpStatusCode.Created, await BodyOf(rate));
            var ok = await PostReceiptAsync(w, bank, 0, 0, null, new RLine("其他", 10, Account: other));
            ok.StatusCode.Should().Be(HttpStatusCode.Created, await BodyOf(ok));
            Num(await JsonOf(ok), (await w.Acc.F("receipt"))["收款匯率"]).Should().Be(31.8m);
        }

        /// <summary>
        /// 審查必修 3（#516）：草稿挑好甲客戶的發票後，只改表頭客戶成乙（不送明細）會讓收款沖掉甲的發票、記在乙名下；
        /// 表頭的挑選依據欄位改了，後端要重驗已挑的明細，不符回 400。改回同客戶、或連明細一起刪掉才可以存。
        /// </summary>
        [Fact]
        public async Task ChangingTheHeaderCustomer_AfterPicking_Rejected()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var bank = await TwdBankAsync(w);
            var sinv = await IssuedInvoiceAsync(w, 1000);
            var draft = await ReceiptDraftAsync(w, bank, 0, 0, null, new RLine("沖發票", 1050, sinv));
            var other = await PartnerAsync(_admin, "遠見電子");
            var h = await w.Acc.F("receipt");
            var record = await w.Acc.GetAsync(draft);
            var res = await As(Cashier).PutAsJsonAsync($"{Base}/records/{draft}", new
            {
                values = new Dictionary<string, object> { [h["客戶"]] = other }, rowVersion = record.GetProperty("rowVersion").GetString()
            });
            res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await BodyOf(res));
            (await BodyOf(res)).Should().Contain("不再符合挑選條件");
            Num(await w.Acc.GetAsync(draft), h["客戶"]).Should().Be(w.Customer);

            // 備註之類與挑選無關的表頭欄位照常可改
            var remark = await As(Cashier).PutAsJsonAsync($"{Base}/records/{draft}", new
            {
                values = new Dictionary<string, object> { [h["備註"]] = "改備註" }, rowVersion = record.GetProperty("rowVersion").GetString()
            });
            remark.StatusCode.Should().Be(HttpStatusCode.OK, await BodyOf(remark));
        }

        /// <summary>s3c5 走查必修 B：收款明細挑了發票，試算就回發票幣別（推得），畫面的「幣別相同」檢查才不會誤擋。</summary>
        [Fact]
        public async Task ReceiptLinePreview_ReturnsTheInvoiceCurrency()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var sinv = await IssuedInvoiceAsync(w, 1000);
            var (l, h) = (await w.Acc.F("receipt-line"), await w.Acc.F("receipt"));
            var twd = await w.Acc.CurrencyAsync("TWD");
            var res = await As(Cashier).PostAsJsonAsync($"{Base}/modules/{w.Acc.Key("receipt-line")}/rows/preview", new
            {
                values = new Dictionary<string, object> { [l["類別"]] = await w.Acc.Opt("receipt-line", "類別", "沖發票"), [l["銷項發票"]] = sinv, [l["金額"]] = 1050 },
                headerValues = new Dictionary<string, object> { [h["客戶"]] = w.Customer, [h["幣別"]] = twd },
            });
            res.StatusCode.Should().Be(HttpStatusCode.OK, await BodyOf(res));
            var patch = (await JsonOf(res)).GetProperty("patch");
            patch.GetProperty(l["發票幣別"]).GetInt64().Should().Be(twd);
            patch.GetProperty(l["發票匯率"]).GetDecimal().Should().Be(1);
        }
    }
}
