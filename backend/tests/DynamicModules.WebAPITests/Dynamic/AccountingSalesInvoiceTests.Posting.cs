using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.AccountingRig;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>T-IN7～T-IN11、T-VA1 銷項、T-GL6 發票半段：開立的分錄、號碼規則、作廢、期初發票、營業稅明細帳、過帳設定。</summary>
public abstract partial class AccountingSalesInvoiceTests
{

    /// <summary>xUnit 同一類別內的測試依序跑；拆成巢狀類別才能和其他類別平行、分到不同 CI 分片（s3c6 CI 第 4 份逾時）。</summary>
    public sealed class Posting : AccountingSalesInvoiceTests
    {
        [Fact]
        public async Task T_IN7_IssuePostsArRevenueAndOutputTax_WithTheSourceInvoiceOnTheArLine()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var sinv = await InvoiceDraftAsync(w, null, Line("顧問費", 1, 10000));
            await IssueOk(w, sinv);

            var voucher = (await VouchersOfAsync(w, sinv)).Should().ContainSingle().Subject;
            var entries = await EntriesAsync(w, voucher);
            entries.Select(e => (e.Account, e.Debit, e.Credit)).Should().BeEquivalentTo(new[]
            {
                (await w.Acc.AccountAsync("1141"), 10500m, 0m),
                (await w.Acc.AccountAsync("4111"), 0m, 10000m),
                (await w.Acc.AccountAsync("2161"), 0m, 500m),
            });
            var l = await w.Acc.F("voucher-line");
            var ar = entries.Single(e => e.Debit == 10500).Row;
            Num(ar, l["來源銷項發票"]).Should().Be(sinv, "應收分錄帶來源發票（格式 34：$self），日後收款沖帳用");
            Num(ar, l["往來對象"]).Should().Be(w.Customer);
            var v = await w.Acc.F("voucher");
            Str(voucher, v["入帳日期"]).Should().Be(Today);
            Str(voucher, v["傳票類別"]).Should().Be(await w.Acc.Opt("voucher", "傳票類別", "轉帳"));
        }

        [Fact]
        public async Task T_IN7_ZeroRated_HasNoTaxLine()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var sinv = await InvoiceDraftAsync(w, new() { ["稅別"] = await TaxAsync("零稅率") }, Line("外銷貨品", 1, 10000));
            await IssueOk(w, sinv);
            var entries = await EntriesAsync(w, (await VouchersOfAsync(w, sinv)).Single());
            entries.Select(e => (e.Debit, e.Credit)).Should().BeEquivalentTo(new[] { (10000m, 0m), (0m, 10000m) }, "稅額 0 的分錄略過（skipIfZero）");
        }

        [Fact]
        public async Task T_IN7_LineRevenueAccount_ComesFromTheItem_ThenTheLine()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var other = await w.Acc.AccountAsync("4611");
            var sinv = await InvoiceDraftAsync(w, null, Line("顧問費", 1, 1000), new Dictionary<string, object> { ["品名"] = "維修", ["數量"] = 1, ["單價"] = 2000, ["收入科目"] = other });
            await IssueOk(w, sinv);
            var entries = await EntriesAsync(w, (await VouchersOfAsync(w, sinv)).Single());
            entries.Should().Contain(e => e.Account == other && e.Credit == 2000);
            entries.Should().Contain(e => e.Account == w.Acc.AccountAsync("4111").Result && e.Credit == 1000, "沒填收入科目的列用過帳設定 sales-revenue");
        }

        [Fact]
        public async Task T_IN8_ForeignCurrency_RoundingDifferenceGoesToSalesRounding()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var usd = await w.Acc.CurrencyAsync("USD");
            var sinv = await InvoiceDraftAsync(w, new() { ["幣別"] = usd, ["匯率"] = 30.5m },
                Line("A", 1, 10.01m), Line("B", 1, 10.01m), Line("C", 1, 10.01m));
            var record = await w.Acc.GetAsync(sinv);
            var h = await w.Acc.F("sinv");
            Num(record, h["本位幣未稅"]).Should().Be(916, "30.03 × 30.5 = 915.915");
            Num(record, h["明細本位幣淨額合計"]).Should().Be(915, "每列 10.01 × 30.5 = 305.305 → 305");
            Num(record, h["本位幣尾差"]).Should().Be(1);
            await IssueOk(w, sinv);

            var entries = await EntriesAsync(w, (await VouchersOfAsync(w, sinv)).Single());
            entries.Sum(e => e.Debit).Should().Be(entries.Sum(e => e.Credit), "傳票平衡");
            entries.Should().Contain(e => e.Account == w.Acc.AccountAsync("4111").Result && e.Credit == 1 && e.Debit == 0, "尾差 1 元記 sales-rounding（出廠對到 4111）");
            entries.Where(e => e.Credit == 305).Should().HaveCount(3);
        }

        [Fact]
        public async Task T_IN9_ThreePartFormatNeedsTaxId_NumbersAreUnique_OpeningNeedsNoNumber()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var threePart = await InvoiceDraftAsync(w, new() { ["發票格式"] = await FormatAsync(w, "31") }, Line("顧問費", 1, 1000));
            var noTaxId = await IssueAsync(w, threePart, NextInvoiceNo());
            noTaxId.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await BodyOf(noTaxId)).Should().Contain("這個發票格式要填買受人統編");

            var badTaxId = await PostInvoiceAsync(w, new() { ["買受人統編"] = "1234567" }, Line("顧問費", 1, 1000));
            badTaxId.StatusCode.Should().Be(HttpStatusCode.BadRequest, "統編格式一律檢查 8 碼數字（使用者裁決 2026-12-16）");

            var noNumber = await InvoiceDraftAsync(w, null, Line("顧問費", 1, 1000));
            var missing = await IssueAsync(w, noNumber, null);
            missing.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await BodyOf(missing)).Should().Contain("開立前要填發票號碼");

            var first = await InvoiceDraftAsync(w, null, Line("顧問費", 1, 1000));
            await IssueOk(w, first, "XY00000001");
            (await VoidAsync(w, first)).StatusCode.Should().Be(HttpStatusCode.OK);
            var second = await InvoiceDraftAsync(w, null, Line("顧問費", 1, 1000));
            var duplicate = await IssueAsync(w, second, "XY00000001");
            duplicate.StatusCode.Should().Be(HttpStatusCode.BadRequest, "號碼含作廢不重複；平台檢查一律 400（I-12 先例）");
            (await BodyOf(duplicate)).Should().Contain("發票號碼已使用過");

            var opening = await InvoiceDraftAsync(w, new() { ["期初發票"] = true }, Line("期初應收", 1, 5000));
            await IssueOk(w, opening, null);

            var receipt = await InvoiceDraftAsync(w, new() { ["發票格式"] = await FormatAsync(w, "99") }, Line("零售", 1, 500));
            await IssueOk(w, receipt, null);
        }

        [Fact]
        public async Task T_IN10_IssuedIsReadOnly_VoidReversesVoucherAndVat()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var sinv = await InvoiceDraftAsync(w, null, Line("顧問費", 1, 1000));
            var issued = await IssueOk(w, sinv);
            var line = Lines(w, issued)[0];
            var l = await w.Acc.F("sinv-line");
            var edit = await As(Clerk).PutAsJsonAsync($"{Base}/records/{sinv}", new
            {
                values = new Dictionary<string, object>(),
                details = new Dictionary<string, object[]>
                {
                    [w.Acc.Key("sinv-line")] = [new { id = Id(line), values = new Dictionary<string, object> { [l["單價"]] = 9999 }, rowVersion = line.GetProperty("rowVersion").GetString() }]
                },
                rowVersion = issued.GetProperty("rowVersion").GetString()
            });
            edit.IsSuccessStatusCode.Should().BeFalse("開立後唯讀：" + await BodyOf(edit));
            (await HeaderAsync(w, sinv, "含稅總計")).Should().Be(1050);

            var noReason = await As(Manager).PutAsJsonAsync($"{Base}/records/{sinv}", new
            {
                values = new Dictionary<string, object> { [(await w.Acc.F("sinv"))["狀態"]] = await w.Acc.Opt("sinv", "狀態", "已作廢") },
                rowVersion = (await w.Acc.GetAsync(sinv)).GetProperty("rowVersion").GetString()
            });
            noReason.StatusCode.Should().Be(HttpStatusCode.BadRequest, "作廢要填原因");
            var voided = await VoidAsync(w, sinv);
            voided.StatusCode.Should().Be(HttpStatusCode.OK, await BodyOf(voided));

            var v = await w.Acc.F("voucher");
            var vouchers = await w.Acc.ListAsync("voucher");
            vouchers.Should().HaveCount(2, "開立一張、作廢沖銷一張");
            vouchers.Should().ContainSingle(x => Num(x, v["沖銷的傳票"]) != null);
            var vat = await w.Acc.ListAsync("vat");
            var t = await w.Acc.F("vat");
            vat.Select(x => Num(x, t["本位幣未稅金額"])).Should().BeEquivalentTo(new decimal?[] { 1000, -1000 }, "營業稅明細帳鏡像負數");
            vat.Should().ContainSingle(x => Num(x, t["沖銷的明細"]) != null);
        }

        [Fact]
        public async Task T_IN11_OpeningInvoice_CreditsOpeningBalance_AndSkipsTheVatRegister()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var sinv = await InvoiceDraftAsync(w, new() { ["期初發票"] = true, ["發票日期"] = "2026-11-30" }, Line("期初應收", 1, 5000));
            await IssueOk(w, sinv, "ZZ00000001");
            var voucher = (await VouchersOfAsync(w, sinv)).Should().ContainSingle().Subject;
            Str(voucher, (await w.Acc.F("voucher"))["傳票類別"]).Should().Be(await w.Acc.Opt("voucher", "傳票類別", "期初"));
            var entries = await EntriesAsync(w, voucher);
            entries.Select(e => (e.Account, e.Debit, e.Credit)).Should().BeEquivalentTo(new[]
            {
                (await w.Acc.AccountAsync("1141"), 5250m, 0m),
                (await w.Acc.AccountAsync("3999"), 0m, 5250m),
            });
            Num(entries.Single(e => e.Debit > 0).Row, (await w.Acc.F("voucher-line"))["來源銷項發票"]).Should().Be(sinv, "期初應收也帶來源發票，收款（s3c5）才沖得到");
            (await w.Acc.ListAsync("vat")).Should().BeEmpty("期初發票不進營業稅明細帳");

            (await VoidAsync(w, sinv)).StatusCode.Should().Be(HttpStatusCode.OK);
            (await w.Acc.ListAsync("voucher")).Should().HaveCount(2, "作廢沖銷期初分錄");
        }

        [Fact]
        public async Task T_VA1_SalesSide_InvoiceAndAllowance_FilingDateAndSigns()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var threePart = await FormatAsync(w, "31");
            var sinv = await InvoiceDraftAsync(w, new() { ["發票格式"] = threePart, ["買受人統編"] = "12345675", ["發票日期"] = "2026-12-10" }, Line("顧問費", 2, 1000));
            var issued = await IssueOk(w, sinv);
            var allowance = await AllowanceDraftAsync(w, sinv, (Lines(w, issued)[0], "價格折讓", 0, 300));
            await IssueOk(w, allowance, null, "sallow");

            var t = await w.Acc.F("vat");
            var rows = await w.Acc.ListAsync("vat");
            rows.Should().HaveCount(2);
            var invoiceKind = await w.Acc.Opt("vat", "單據類別", "發票");
            var inv = rows.Single(r => Str(r, t["單據類別"]) == invoiceKind);
            Str(inv, t["方向"]).Should().Be(await w.Acc.Opt("vat", "方向", "銷項"));
            Str(inv, t["申報日期"]).Should().Be("2026-12-10");
            Num(inv, t["發票格式"]).Should().Be(threePart);
            Str(inv, t["統一編號"]).Should().Be("12345675");
            Num(inv, t["本位幣未稅金額"]).Should().Be(2000);
            Num(inv, t["本位幣稅額"]).Should().Be(100);
            Num(inv, t["銷項發票"]).Should().Be(sinv);
            var allowanceKind = await w.Acc.Opt("vat", "單據類別", "折讓");
            var al = rows.Single(r => Str(r, t["單據類別"]) == allowanceKind);
            Str(al, t["申報日期"]).Should().Be(Today, "折讓以折讓日期申報");
            Num(al, t["本位幣未稅金額"]).Should().Be(-300);
            Num(al, t["本位幣稅額"]).Should().Be(-15);
            Num(al, t["銷項發票"]).Should().Be(sinv);

            var report = await w.Acc.RunAsync("進銷項彙總");
            report.ToString().Should().Contain("1700", "銷項淨額 2000 − 300");
        }

        [Fact]
        public async Task T_GL6_InvoiceHalf_RemappedArIsUsedNext_OldVoucherUnchanged()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var first = await InvoiceDraftAsync(w, null, Line("顧問費", 1, 1000));
            await IssueOk(w, first);
            var oldAr = await w.Acc.AccountAsync("1141");

            var f = await w.Acc.F("posting");
            var ar = (await w.Acc.ListAsync("posting")).Single(r => Str(r, f["角色代碼"]) == "ar");
            var newAr = await w.Acc.NewAccountAsync("1142", "應收帳款－經銷", "資產");
            var remap = await As(Manager).PutAsJsonAsync($"{Base}/records/{Id(ar)}", new
            {
                values = new Dictionary<string, object> { [f["科目"]] = newAr }, rowVersion = ar.GetProperty("rowVersion").GetString()
            });
            remap.StatusCode.Should().Be(HttpStatusCode.OK, await BodyOf(remap));

            var second = await InvoiceDraftAsync(w, null, Line("顧問費", 1, 1000));
            await IssueOk(w, second);
            (await EntriesAsync(w, (await VouchersOfAsync(w, second)).Single())).Should().Contain(e => e.Account == newAr && e.Debit == 1050);
            (await EntriesAsync(w, (await VouchersOfAsync(w, first)).Single())).Should().Contain(e => e.Account == oldAr && e.Debit == 1050, "舊傳票不變");

            // 停用對應的科目：開立被擋（分錄的科目守衛 fail closed）
            var a = await w.Acc.F("account");
            var account = await w.Acc.GetAsync(newAr);
            (await _admin.PutAsJsonAsync($"{Base}/records/{newAr}", new
            {
                values = new Dictionary<string, object> { [a["啟用"]] = false }, rowVersion = account.GetProperty("rowVersion").GetString()
            })).StatusCode.Should().Be(HttpStatusCode.OK);
            var third = await InvoiceDraftAsync(w, null, Line("顧問費", 1, 1000));
            var blocked = await IssueAsync(w, third, NextInvoiceNo());
            blocked.IsSuccessStatusCode.Should().BeFalse("過帳設定指到停用科目，不能開立：" + await BodyOf(blocked));
            (await VouchersOfAsync(w, third)).Should().BeEmpty();
        }
    }
}
