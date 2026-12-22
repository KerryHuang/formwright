using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.AccountingRig;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// fl1 T-AN10～T-AN12、T-AN14、T-AN15：銷貨折讓「證明單已收回」入帳後仍可補，401 的未收回筆數經營業稅明細帳的 sallow 參照讀折讓目前的勾選。
/// </summary>
public abstract partial class AccountingSalesInvoiceTests
{
    private async Task<HttpResponseMessage> SetAsync(World w, long id, Dictionary<string, object?> values, HttpClient? c = null, Dictionary<string, object[]>? details = null) =>
        await (c ?? As(Clerk)).PutAsJsonAsync($"{Base}/records/{id}", new
        {
            values, details, rowVersion = (await w.Acc.GetAsync(id)).GetProperty("rowVersion").GetString()
        });

    private async Task<decimal?> CertPendingAsync(World w) =>
        Value((await w.Acc.RunAsync("營業稅申報彙總（401 對照）")).GetProperty("statement").GetProperty("lines").EnumerateArray().ToList(), "certPending");

    /// <summary>開一張發票與一張價格折讓並開立（returned＝開立時勾證明單已收回），回傳折讓 Id。</summary>
    private async Task<long> IssuedAllowanceAsync(World w, bool returned = false)
    {
        var invoice = await InvoiceDraftAsync(w, null, Line("顧問費", 1, 10000));
        var issued = await IssueOk(w, invoice);
        var allowance = await AllowanceDraftAsync(w, invoice, (Lines(w, issued)[0], "價格折讓", 0, 100));
        if (returned) (await SetAsync(w, allowance, new() { [(await w.Acc.F("sallow"))["證明單已收回"]] = true })).StatusCode.Should().Be(HttpStatusCode.OK);
        await IssueOk(w, allowance, null, "sallow");
        return allowance;
    }

    [Trait("Category", "Postgres")]
    public sealed class Annotations : AccountingSalesInvoiceTests
    {
        [Fact]
        public async Task T_AN10_TickingReturnedAfterIssue_LowersThe401Count_WithoutNewVatRows()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var first = await IssuedAllowanceAsync(w);
            await IssuedAllowanceAsync(w);
            (await CertPendingAsync(w)).Should().Be(2);
            var vatRows = (await w.Acc.ListAsync("vat")).Count;
            var t = await w.Acc.F("vat");
            (await w.Acc.ListAsync("vat")).Where(r => Num(r, t["銷貨折讓"]) is not null).Select(r => Num(r, t["銷貨折讓"])).Should().Contain(first);

            var res = await SetAsync(w, first, new() { [(await w.Acc.F("sallow"))["證明單已收回"]] = true });
            res.StatusCode.Should().Be(HttpStatusCode.OK, await BodyOf(res));

            (await CertPendingAsync(w)).Should().Be(1, "補勾的那張不再算未收回");
            (await w.Acc.ListAsync("vat")).Count.Should().Be(vatRows, "補註記不進帳");
        }

        [Fact]
        public async Task T_AN11_UntickingAMistake_CountsItAgain()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var allowance = await IssuedAllowanceAsync(w, returned: true);
            (await CertPendingAsync(w)).Should().BeNull("沒有符合的列，報表格子留白");

            (await SetAsync(w, allowance, new() { [(await w.Acc.F("sallow"))["證明單已收回"]] = false })).StatusCode.Should().Be(HttpStatusCode.OK);
            (await CertPendingAsync(w)).Should().Be(1);
        }

        [Fact]
        public async Task T_AN12_VoidedAllowance_NetsToZero_AndTheReversalKeepsTheReference()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var allowance = await IssuedAllowanceAsync(w);
            (await VoidAsync(w, allowance, "sallow")).StatusCode.Should().Be(HttpStatusCode.OK);

            (await CertPendingAsync(w)).Should().Be(0, "原列 +1、沖銷列 −1");
            var t = await w.Acc.F("vat");
            var rows = (await w.Acc.ListAsync("vat")).Where(r => Num(r, t["銷貨折讓"]) == allowance).ToList();
            rows.Select(r => Num(r, t["折讓證明單（筆）"])).Should().BeEquivalentTo(new decimal?[] { 1, -1 });

            var tick = await SetAsync(w, allowance, new() { [(await w.Acc.F("sallow"))["證明單已收回"]] = true }, As(Manager));
            tick.StatusCode.Should().Be(HttpStatusCode.BadRequest, "作廢（唯讀狀態）優先，不能補勾");
        }

        [Fact]
        public async Task T_AN14_CashierCannotTick()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var allowance = await IssuedAllowanceAsync(w);
            var res = await SetAsync(w, allowance, new() { [(await w.Acc.F("sallow"))["證明單已收回"]] = true }, As(Cashier));
            res.StatusCode.Should().Be(HttpStatusCode.Forbidden, await BodyOf(res));
        }

        [Fact]
        public async Task T_AN15_RemarkAndLineAmountStayLocked()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var allowance = await IssuedAllowanceAsync(w);
            var remark = await SetAsync(w, allowance, new() { [(await w.Acc.F("sallow"))["備註"]] = "改備註" });
            remark.StatusCode.Should().Be(HttpStatusCode.Conflict, await BodyOf(remark));
            (await BodyOf(remark)).Should().Contain("只能變更狀態或補註記欄位");

            var current = await w.Acc.GetAsync(allowance);
            var row = Lines(w, current, "sallow-line")[0];
            var l = await w.Acc.F("sallow-line");
            var line = await SetAsync(w, allowance, new(), details: new()
            {
                [w.Acc.Key("sallow-line")] = [new { id = Id(row), values = new Dictionary<string, object> { [l["價格折讓金額"]] = 50 }, rowVersion = row.GetProperty("rowVersion").GetString() }]
            });
            line.StatusCode.Should().Be(HttpStatusCode.Conflict, await BodyOf(line));
        }
    }
}
