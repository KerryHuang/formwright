using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.AccountingRig;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>T-AL1～T-AL4：銷貨折讓（退貨折讓、價格折讓、守衛、外幣）。</summary>
public abstract partial class AccountingSalesInvoiceTests
{
    /// <summary>折讓草稿：發票與明細（發票明細、類別、數量、價格折讓金額）。</summary>
    private async Task<HttpResponseMessage> PostAllowanceAsync(World w, long invoice, params (JsonElement Line, string Kind, decimal Qty, decimal Discount)[] lines)
    {
        var h = await w.Acc.F("sallow");
        var l = await w.Acc.F("sallow-line");
        var rows = new List<object>();
        foreach (var x in lines)
            rows.Add(new
            {
                values = new Dictionary<string, object>
                {
                    [l["發票明細"]] = Id(x.Line), [l["折讓類別"]] = await w.Acc.Opt("sallow-line", "折讓類別", x.Kind),
                    [l["退貨數量"]] = x.Qty, [l["價格折讓金額"]] = x.Discount
                }
            });
        return await _admin.PostAsJsonAsync($"{Base}/modules/{w.Acc.Key("sallow")}/records", new
        {
            values = new Dictionary<string, object> { [h["銷項發票"]] = invoice },
            details = new Dictionary<string, object[]> { [w.Acc.Key("sallow-line")] = [.. rows] }
        });
    }

    private async Task<long> AllowanceDraftAsync(World w, long invoice, params (JsonElement Line, string Kind, decimal Qty, decimal Discount)[] lines)
    {
        var res = await PostAllowanceAsync(w, invoice, lines);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await BodyOf(res));
        return Id(await JsonOf(res));
    }

    /// <summary>內含稅反例的前半：原票含稅 210（JPY、匯率 1.5）、甲折 126 開立、乙草稿記下快照、作廢甲、乙改折 126。回傳（發票, 發票明細, 乙）。</summary>
    private async Task<(long Invoice, JsonElement Line, long Stale)> StaleInclusiveDraftAsync(World w)
    {
        var invoice = await InvoiceDraftAsync(w, new() { ["幣別"] = await w.Acc.CurrencyAsync("JPY"), ["匯率"] = 1.5m, ["稅別"] = await TaxAsync("應稅 5%（內含）") }, Line("A", 1, 210));
        var line = Lines(w, await IssueOk(w, invoice))[0];
        (await HeaderAsync(w, invoice, "稅額")).Should().Be(10);
        (await HeaderAsync(w, invoice, "本位幣稅額")).Should().Be(15);
        var first = await AllowanceDraftAsync(w, invoice, (line, "價格折讓", 0, 126));
        await IssueOk(w, first, null, "sallow");
        var stale = await AllowanceDraftAsync(w, invoice, (line, "價格折讓", 0, 10));
        (await VoidAsync(w, first, "sallow")).StatusCode.Should().Be(HttpStatusCode.OK);
        var l = await w.Acc.F("sallow-line");
        var draft = await w.Acc.GetAsync(stale);
        var row = Lines(w, draft, "sallow-line")[0];
        var put = await _admin.PutAsJsonAsync($"{Base}/records/{stale}", new
        {
            values = new Dictionary<string, object>(),
            details = new Dictionary<string, object[]>
            {
                [w.Acc.Key("sallow-line")] = [new { id = Id(row), values = new Dictionary<string, object> { [l["價格折讓金額"]] = 126 }, rowVersion = row.GetProperty("rowVersion").GetString() }]
            },
            rowVersion = draft.GetProperty("rowVersion").GetString()
        });
        put.StatusCode.Should().Be(HttpStatusCode.OK, await BodyOf(put));
        return (invoice, line, stale);
    }

    private async Task SetAllowanceInvoiceAsync(World w, long allowance, long? invoice)
    {
        var h = await w.Acc.F("sallow");
        var current = await w.Acc.GetAsync(allowance);
        var res = await _admin.PutAsJsonAsync($"{Base}/records/{allowance}", new
        {
            values = new Dictionary<string, object?> { [h["銷項發票"]] = invoice },
            rowVersion = current.GetProperty("rowVersion").GetString()
        });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await BodyOf(res));
    }

    /// <summary>JPY、匯率 1.5、應稅 5%（內含）、含稅 210 的已開立發票：稅 10、本位幣含稅 315、本位幣稅 15。回傳（發票, 明細列）。</summary>
    private async Task<(long Invoice, JsonElement Line)> InclusiveJpyInvoiceAsync(World w)
    {
        var invoice = await InvoiceDraftAsync(w, new() { ["幣別"] = await w.Acc.CurrencyAsync("JPY"), ["匯率"] = 1.5m, ["稅別"] = await TaxAsync("應稅 5%（內含）") }, Line("A", 1, 210));
        var line = Lines(w, await IssueOk(w, invoice))[0];
        return (invoice, line);
    }

    /// <summary>新增三位小數的外幣（金額位數 3），回傳 Id。</summary>
    private async Task<long> ThreeDecimalCurrencyAsync()
    {
        var f = await FieldsByLabel(_admin, "master-currency");
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/master-currency/records", new
        {
            values = new Dictionary<string, object>
            {
                [f["代碼"]] = "KWD", [f["名稱"]] = "科威特幣", [f["單價位數"]] = 3, [f["金額位數"]] = 3, [f["匯率單位"]] = 1, [f["本位幣"]] = false, [f["啟用"]] = true
            }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await BodyOf(res));
        return Id(await JsonOf(res));
    }

    /// <summary>xUnit 同一類別內的測試依序跑；拆成巢狀類別才能和其他類別平行、分到不同 CI 分片（s3c6 CI 第 4 份逾時）。</summary>
    public sealed class Allowances : AccountingSalesInvoiceTests
    {
        [Fact]
        public async Task T_AL1_ReturnAllowance_FromTheSalesReturn_ReducesInvoicedQty()
        {
            var w = await OpenAsync();
            var (order, lines) = await OrderAsync(w, (w.Goods, 10, 100));
            var (shipment, shipLine) = await ShipAsync(w, order, lines[0], 10);
            var sinv = await R.OkAsync(await ConvertAsync(_admin, shipment, ShipmentToInvoice, (shipLine, 10)));
            var issued = await IssueOk(w, Id(sinv));

            // 退回 2：庫存的銷貨退回單過帳後，訂單列已出貨量 8、已開票量 10 → 待開折讓 2
            var ret = await R.OkAsync(await ConvertAsync(_admin, shipment, ShipToReturn, (shipLine, 2)));
            await w.Inv!.TransitionOk(_admin, await w.Inv.GetAsync(Id(ret)), "sreturn", "已過帳");
            (await OrderLineAsync(w, order, lines[0], "待開折讓")).Should().Be(2);

            var returnLine = Id((await w.Inv.GetAsync(Id(ret))).GetProperty("details").GetProperty(w.Inv.Key("sreturn-line"))[0]);
            var allowance = await R.OkAsync(await ConvertAsync(_admin, Id(ret), ReturnToAllowance, (returnLine, 2)));
            // 退回單轉來的折讓：表頭挑原發票、明細挑原發票明細
            var h = await w.Acc.F("sallow");
            var l = await w.Acc.F("sallow-line");
            var draft = await w.Acc.GetAsync(Id(allowance));
            var row = Lines(w, draft, "sallow-line")[0];
            Num(draft, h["來源銷貨退回單"]).Should().Be(Id(ret));
            Num(row, l["銷貨退回明細"]).Should().Be(returnLine);
            Num(row, l["退貨數量"]).Should().Be(2);
            var put = await _admin.PutAsJsonAsync($"{Base}/records/{Id(allowance)}", new
            {
                values = new Dictionary<string, object> { [h["銷項發票"]] = Id(sinv) },
                details = new Dictionary<string, object[]>
                {
                    [w.Acc.Key("sallow-line")] = [new { id = Id(row), values = new Dictionary<string, object> { [l["發票明細"]] = Id(Lines(w, issued)[0]) }, rowVersion = row.GetProperty("rowVersion").GetString() }]
                },
                rowVersion = draft.GetProperty("rowVersion").GetString()
            });
            put.StatusCode.Should().Be(HttpStatusCode.OK, await BodyOf(put));
            await IssueOk(w, Id(allowance), null, "sallow");

            (await OrderLineAsync(w, order, lines[0], "已開票量")).Should().Be(8, "訂單明細經 shipOrderLine 減回");
            (await OrderLineAsync(w, order, lines[0], "待開折讓")).Should().Be(0);
            (await ShipmentLineAsync(w, shipment, "已開票量")).Should().Be(8);
            (await HeaderAsync(w, Id(sinv), "已折讓金額")).Should().Be(210, "200 外加 5%");
            (await HeaderAsync(w, Id(sinv), "應收金額")).Should().Be(840);

            var entries = await EntriesAsync(w, (await VouchersOfAsync(w, Id(allowance), "sallow")).Single());
            entries.Select(e => (e.Account, e.Debit, e.Credit)).Should().BeEquivalentTo(new[]
            {
                (await w.Acc.AccountAsync("4171"), 200m, 0m),
                (await w.Acc.AccountAsync("2161"), 10m, 0m),
                (await w.Acc.AccountAsync("1141"), 0m, 210m),
            });
            Num(entries.Single(e => e.Credit == 210).Row, (await w.Acc.F("voucher-line"))["來源銷項發票"]).Should().Be(Id(sinv), "沖原發票的應收");
            var t = await w.Acc.F("vat");
            (await w.Acc.ListAsync("vat")).Should().Contain(r => Num(r, t["本位幣未稅金額"]) == -200 && Num(r, t["本位幣稅額"]) == -10);
        }

        [Fact]
        public async Task T_AL2_PriceAllowance_LeavesCounts_AndIsCappedByTheLineAmount()
        {
            var w = await OpenAsync();
            var (order, lines) = await OrderAsync(w, (w.Goods, 10, 100));
            var (shipment, shipLine) = await ShipAsync(w, order, lines[0], 10);
            var sinv = await R.OkAsync(await ConvertAsync(_admin, shipment, ShipmentToInvoice, (shipLine, 10)));
            var issued = await IssueOk(w, Id(sinv));
            var line = Lines(w, issued)[0];

            var allowance = await AllowanceDraftAsync(w, Id(sinv), (line, "價格折讓", 0, 500));
            await IssueOk(w, allowance, null, "sallow");
            (await OrderLineAsync(w, order, lines[0], "已開票量")).Should().Be(10, "價格折讓不動數量");
            (await ShipmentLineAsync(w, shipment, "已開票量")).Should().Be(10);
            Num(Lines(w, await w.Acc.GetAsync(Id(sinv)))[0], (await w.Acc.F("sinv-line"))["已折讓金額"]).Should().Be(500);
            (await EntriesAsync(w, (await VouchersOfAsync(w, allowance, "sallow")).Single()))
                .Should().Contain(e => e.Account == w.Acc.AccountAsync("4191").Result && e.Debit == 500, "價格折讓記 sales-discount");

            var over = await AllowanceDraftAsync(w, Id(sinv), (line, "價格折讓", 0, 600));
            var blocked = await IssueAsync(w, over, null, code: "sallow");
            blocked.StatusCode.Should().Be(HttpStatusCode.Conflict, "折讓超過明細金額 1000：" + await BodyOf(blocked));

            var mixed = await PostAllowanceAsync(w, Id(sinv), (line, "價格折讓", 1, 100));
            mixed.StatusCode.Should().Be(HttpStatusCode.BadRequest, "價格折讓的數量要是 0");
        }

        [Fact]
        public async Task T_AL3_AllowanceNeedsAnIssuedInvoice_AndBlocksVoidingIt()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var draft = await InvoiceDraftAsync(w, null, Line("顧問費", 1, 1000));
            var draftLine = Lines(w, await w.Acc.GetAsync(draft))[0];
            (await PostAllowanceAsync(w, draft, (draftLine, "價格折讓", 0, 100))).StatusCode.Should().Be(HttpStatusCode.BadRequest, "草稿發票不能折讓");

            var issued = await IssueOk(w, draft);
            var allowance = await AllowanceDraftAsync(w, draft, (Lines(w, issued)[0], "價格折讓", 0, 100));
            await IssueOk(w, allowance, null, "sallow");
            var voidInvoice = await VoidAsync(w, draft);
            voidInvoice.StatusCode.Should().Be(HttpStatusCode.Conflict, "有已開立的折讓，發票不能作廢：" + await BodyOf(voidInvoice));

            (await VoidAsync(w, allowance, "sallow")).StatusCode.Should().Be(HttpStatusCode.OK);
            (await HeaderAsync(w, draft, "已折讓金額")).Should().Be(0);
            (await VoidAsync(w, draft)).StatusCode.Should().Be(HttpStatusCode.OK, "折讓作廢後發票可作廢");

            var other = await InvoiceDraftAsync(w, null, Line("顧問費", 1, 1000));
            var otherIssued = await IssueOk(w, other);
            (await PostAllowanceAsync(w, draft, (Lines(w, otherIssued)[0], "價格折讓", 0, 100))).StatusCode
                .Should().Be(HttpStatusCode.BadRequest, "作廢的發票不能折讓");
        }

        [Fact]
        public async Task T_AL4_ForeignAllowance_UsesTheInvoiceRate_NoExchangeLine()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var usd = await w.Acc.CurrencyAsync("USD");
            var sinv = await InvoiceDraftAsync(w, new() { ["幣別"] = usd, ["匯率"] = 30.5m }, Line("A", 10, 100));
            var issued = await IssueOk(w, sinv);
            var allowance = await AllowanceDraftAsync(w, sinv, (Lines(w, issued)[0], "價格折讓", 0, 100));
            var h = await w.Acc.F("sallow");
            var record = await w.Acc.GetAsync(allowance);
            Num(record, h["匯率"]).Should().Be(30.5m, "折讓沿用原發票匯率");
            Num(record, h["幣別"]).Should().Be(usd);
            await IssueOk(w, allowance, null, "sallow");
            var entries = await EntriesAsync(w, (await VouchersOfAsync(w, allowance, "sallow")).Single());
            var fx = new[] { await w.Acc.AccountAsync("7131"), await w.Acc.AccountAsync("7531") };
            entries.Should().NotContain(e => fx.Contains(e.Account), "沒有匯差列");
            entries.Select(e => (e.Debit, e.Credit)).Should().BeEquivalentTo(new[] { (3050m, 0m), (153m, 0m), (0m, 3203m) },
                "100 × 30.5 = 3050；稅 5 × 30.5 = 152.5 → 總計 105 × 30.5 = 3202.5 → 3203、稅額 3203 − 3050 = 153");
        }

        [Fact]
        public async Task T_AL5_EveryLineNeedsAnInvoiceLine_ToIssue_DraftsMayWait()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var invoice = await InvoiceDraftAsync(w, null, Line("顧問費", 1, 1000));
            var issued = await IssueOk(w, invoice);
            var h = await w.Acc.F("sallow");
            var l = await w.Acc.F("sallow-line");
            // 一列追溯發票明細、一列沒選：草稿存得進去（退回單轉來的列要等使用者再選），開立要擋，否則可繞過明細的已折讓上限
            var res = await _admin.PostAsJsonAsync($"{Base}/modules/{w.Acc.Key("sallow")}/records", new
            {
                values = new Dictionary<string, object> { [h["銷項發票"]] = invoice },
                details = new Dictionary<string, object[]>
                {
                    [w.Acc.Key("sallow-line")] =
                    [
                        new { values = new Dictionary<string, object> { [l["發票明細"]] = Id(Lines(w, issued)[0]), [l["折讓類別"]] = await w.Acc.Opt("sallow-line", "折讓類別", "價格折讓"), [l["退貨數量"]] = 0, [l["價格折讓金額"]] = 100 } },
                        new { values = new Dictionary<string, object> { [l["品名"]] = "顧問費", [l["折讓類別"]] = await w.Acc.Opt("sallow-line", "折讓類別", "價格折讓"), [l["退貨數量"]] = 0, [l["價格折讓金額"]] = 5000 } },
                    ]
                }
            });
            res.StatusCode.Should().Be(HttpStatusCode.Created, "沒選發票明細的草稿可以存：" + await BodyOf(res));
            var allowance = Id(await JsonOf(res));
            var blocked = await IssueAsync(w, allowance, null, code: "sallow");
            blocked.StatusCode.Should().Be(HttpStatusCode.BadRequest, "有列沒選發票明細不能開立：" + await BodyOf(blocked));
            ((await HeaderAsync(w, invoice, "已折讓金額")) ?? 0).Should().Be(0, "沒開立就不累計");
        }

        [Fact]
        public async Task T_AL6_SplitAllowances_TaxFollowsTheInvoiceRemainingTax_TotalsNeverExceedTheInvoice()
        {
            // 審查反例：位數 0、稅 5%，原票未稅 20、稅 1；兩次各折 10，各自取位會是稅 1、1，累計含稅 22 超過原票 21
            var w = await OpenAsync(sales: false, inventory: false);
            var invoice = await InvoiceDraftAsync(w, null, Line("顧問費", 1, 20));
            var issued = await IssueOk(w, invoice);
            (await HeaderAsync(w, invoice, "稅額")).Should().Be(1);
            var line = Lines(w, issued)[0];

            var first = await AllowanceDraftAsync(w, invoice, (line, "價格折讓", 0, 10));
            await IssueOk(w, first, null, "sallow");
            (await HeaderAsync(w, first, "稅額", "sallow")).Should().Be(1);
            var second = await AllowanceDraftAsync(w, invoice, (line, "價格折讓", 0, 10));
            (await HeaderAsync(w, second, "稅額", "sallow")).Should().Be(0, "原票只剩稅額 0");
            (await HeaderAsync(w, second, "含稅總計", "sallow")).Should().Be(10);
            await IssueOk(w, second, null, "sallow");
            (await HeaderAsync(w, invoice, "已折讓金額")).Should().Be(21, "累計含稅等於原票，不超過");
        }

        [Fact]
        public async Task T_AL6_DraftsPickedBeforeEitherIssued_TheSecondIsBlockedByTheCumulativeCaps()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var invoice = await InvoiceDraftAsync(w, null, Line("顧問費", 1, 20));
            var line = Lines(w, await IssueOk(w, invoice))[0];
            // 兩張草稿同時挑同一張發票：剩餘稅額都是 1，先開立的成立，後開立的累計稅額 2、含稅 22 超過原票，要擋
            var first = await AllowanceDraftAsync(w, invoice, (line, "價格折讓", 0, 10));
            var second = await AllowanceDraftAsync(w, invoice, (line, "價格折讓", 0, 10));
            await IssueOk(w, first, null, "sallow");
            var blocked = await IssueAsync(w, second, null, code: "sallow");
            blocked.IsSuccessStatusCode.Should().BeFalse("累計稅額超過原票：" + await BodyOf(blocked));
            (await HeaderAsync(w, invoice, "已折讓金額")).Should().Be(11);
        }

        [Fact]
        public async Task InvoiceTitle_IsTheInvoiceNumberThenTheInternalNo_SoAllowancePickersShowIt()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var invoice = await InvoiceDraftAsync(w, null, Line("顧問費", 1, 1000));
            var draftTitle = (await w.Acc.GetAsync(invoice)).GetProperty("title").GetString();
            draftTitle.Should().StartWith("SI-", "草稿還沒有發票號碼，只顯示內部單號");
            var issued = await IssueOk(w, invoice, "QA20261216");
            issued.GetProperty("title").GetString().Should().Be($"QA20261216 {draftTitle}", "挑發票時看得到發票號碼");
        }
    }


    /// <summary>xUnit 同一類別內的測試依序跑；拆成巢狀類別才能和其他類別平行、分到不同 CI 分片（s3c6 CI 第 4 份逾時）。</summary>
    public sealed class AllowanceSplits : AccountingSalesInvoiceTests
    {
        [Fact]
        public async Task T_AL6_TwentySmallForeignAllowances_BaseTaxAndBaseTotalNeverExceedTheInvoice()
        {
            // 複審反例：原幣、本位幣都取到整數，外加 5%、匯率 1.5。原票未稅 200、稅 10、含稅 210；本位幣未稅 300、稅 15、含稅 315。
            // 二十張各折未稅 10，各張自己取位時本位幣累計稅 20、含稅 320，超過原票；要依原票剩餘本位幣額取小者，最後一張吸收尾差
            var w = await OpenAsync(sales: false, inventory: false);
            var jpy = await w.Acc.CurrencyAsync("JPY");
            var invoice = await InvoiceDraftAsync(w, new() { ["幣別"] = jpy, ["匯率"] = 1.5m }, Line("A", 1, 200));
            var issued = await IssueOk(w, invoice);
            (await HeaderAsync(w, invoice, "本位幣稅額")).Should().Be(15);
            (await HeaderAsync(w, invoice, "本位幣含稅")).Should().Be(315);
            var line = Lines(w, issued)[0];
            decimal baseTax = 0, baseTotal = 0, baseNet = 0;
            for (var i = 0; i < 20; i++)
            {
                var allowance = await AllowanceDraftAsync(w, invoice, (line, "價格折讓", 0, 10));
                await IssueOk(w, allowance, null, "sallow");
                baseTax += (await HeaderAsync(w, allowance, "本位幣稅額", "sallow"))!.Value;
                baseTotal += (await HeaderAsync(w, allowance, "本位幣含稅", "sallow"))!.Value;
                baseNet += (await HeaderAsync(w, allowance, "本位幣未稅", "sallow"))!.Value;
            }
            (await HeaderAsync(w, invoice, "已折讓金額")).Should().Be(210, "原幣全額折讓");
            baseTax.Should().Be(15, "本位幣累計稅額等於原票");
            baseTotal.Should().Be(315, "本位幣累計含稅等於原票，全額折讓的最後一張吸收尾差");
            baseNet.Should().Be(300);
        }

        [Fact]
        public async Task T_AL6_StaleDraftSnapshot_FullAllowance_CannotLeaveBaseCurrencyUnreversed()
        {
            // 複審反例：稅率 0、匯率 1.5。原票 200／本位幣 300；甲折 100 開立後，乙草稿快照剩餘 100／150；作廢甲，剩餘回到 200／300，
            // 乙的快照仍是 100／150。乙改成折 200 開立：原幣全額折完，本位幣只沖 150，留下 150。要擋下，請使用者重新選發票
            var w = await OpenAsync(sales: false, inventory: false);
            var invoice = await InvoiceDraftAsync(w, new() { ["幣別"] = await w.Acc.CurrencyAsync("JPY"), ["匯率"] = 1.5m, ["稅別"] = await TaxAsync("零稅率") }, Line("A", 1, 200));
            var line = Lines(w, await IssueOk(w, invoice))[0];
            (await HeaderAsync(w, invoice, "本位幣含稅")).Should().Be(300);

            var first = await AllowanceDraftAsync(w, invoice, (line, "價格折讓", 0, 100));
            await IssueOk(w, first, null, "sallow");
            var second = await AllowanceDraftAsync(w, invoice, (line, "價格折讓", 0, 10));
            (await VoidAsync(w, first, "sallow")).StatusCode.Should().Be(HttpStatusCode.OK);

            var l = await w.Acc.F("sallow-line");
            var draft = await w.Acc.GetAsync(second);
            var row = Lines(w, draft, "sallow-line")[0];
            var put = await _admin.PutAsJsonAsync($"{Base}/records/{second}", new
            {
                values = new Dictionary<string, object>(),
                details = new Dictionary<string, object[]>
                {
                    [w.Acc.Key("sallow-line")] = [new { id = Id(row), values = new Dictionary<string, object> { [l["價格折讓金額"]] = 200 }, rowVersion = row.GetProperty("rowVersion").GetString() }]
                },
                rowVersion = draft.GetProperty("rowVersion").GetString()
            });
            put.StatusCode.Should().Be(HttpStatusCode.OK, await BodyOf(put));
            (await HeaderAsync(w, second, "含稅總計", "sallow")).Should().Be(200);

            var blocked = await IssueAsync(w, second, null, code: "sallow");
            blocked.StatusCode.Should().Be(HttpStatusCode.BadRequest, "快照過期：原幣折完但本位幣只沖 150：" + await BodyOf(blocked));
            (await BodyOf(blocked)).Should().Contain("過期");
            ((await HeaderAsync(w, invoice, "已折讓金額")) ?? 0).Should().Be(0);

            // 重新開一張（快照是最新的）就能全額折讓，本位幣沖足 300
            var fresh = await AllowanceDraftAsync(w, invoice, (line, "價格折讓", 0, 200));
            await IssueOk(w, fresh, null, "sallow");
            (await HeaderAsync(w, fresh, "本位幣含稅", "sallow")).Should().Be(300);
        }

        [Fact]
        public async Task T_AL6_StaleSnapshotAfterAVoid_InclusiveTax_IsBlockedAtIssue()
        {
            // 第四輪複審反例：乙的稅額被舊快照壓成 4、本位幣取 126／6；之後丙用新快照折剩下的 84，累計含稅 210 但稅額只有 8（本位幣 12）。
            // 乙開立時就要認出快照過期（選發票後有別張折讓作廢）
            var w = await OpenAsync(sales: false, inventory: false);
            var (invoice, _, stale) = await StaleInclusiveDraftAsync(w);
            var blocked = await IssueAsync(w, stale, null, code: "sallow");
            blocked.StatusCode.Should().Be(HttpStatusCode.BadRequest, "快照在作廢甲之後過期：" + await BodyOf(blocked));
            (await BodyOf(blocked)).Should().Contain("過期");
            ((await HeaderAsync(w, invoice, "已折讓金額")) ?? 0).Should().Be(0);
        }

        [Fact]
        public async Task T_AL6_StaleSnapshot_PickTheInvoiceAgain_ThenIssue_AmountsAreRight()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var (invoice, line, stale) = await StaleInclusiveDraftAsync(w);
            // 清空發票存檔、再選回：快照更新成作廢甲之後的剩餘額
            await SetAllowanceInvoiceAsync(w, stale, null);
            await SetAllowanceInvoiceAsync(w, stale, invoice);
            await IssueOk(w, stale, null, "sallow");
            (await HeaderAsync(w, stale, "稅額", "sallow")).Should().Be(6, "126 內含 5%：未稅 120、稅 6");
            (await HeaderAsync(w, stale, "本位幣含稅", "sallow")).Should().Be(189);
            (await HeaderAsync(w, stale, "本位幣稅額", "sallow")).Should().Be(9);

            var last = await AllowanceDraftAsync(w, invoice, (line, "價格折讓", 0, 84));
            await IssueOk(w, last, null, "sallow");
            (await HeaderAsync(w, last, "稅額", "sallow")).Should().Be(4);
            (await HeaderAsync(w, last, "本位幣含稅", "sallow")).Should().Be(126);
            (await HeaderAsync(w, last, "本位幣稅額", "sallow")).Should().Be(6, "全額折讓吸收本位幣稅額 15 − 9");
            (await HeaderAsync(w, invoice, "已折讓金額")).Should().Be(210);
        }

        [Fact]
        public async Task T_AL6_HeaderSwitchedToAnotherInvoice_KeepingLines_IsRejectedOnSave()
        {
            // 第五輪複審反例：乙先選 A 與 A 的明細，再把表頭換成 B、保留明細。s3c5 修正第一輪（#516）起換表頭存檔就被擋下（400），
            // 不必等到開立時由「折讓明細要屬於表頭的發票」兜底
            var w = await OpenAsync(sales: false, inventory: false);
            var (a, aLine) = await InclusiveJpyInvoiceAsync(w);
            var (b, _) = await InclusiveJpyInvoiceAsync(w);
            var draft = await AllowanceDraftAsync(w, a, (aLine, "價格折讓", 0, 10));
            var h = await w.Acc.F("sallow");
            var current = await w.Acc.GetAsync(draft);
            var res = await _admin.PutAsJsonAsync($"{Base}/records/{draft}", new
            {
                values = new Dictionary<string, object?> { [h["銷項發票"]] = b }, rowVersion = current.GetProperty("rowVersion").GetString()
            });
            res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await BodyOf(res));
            (await BodyOf(res)).Should().Contain("不再符合挑選條件");
            Num(await w.Acc.GetAsync(draft), h["銷項發票"]).Should().Be(a);
        }

        [Fact]
        public async Task T_AL7_ThreeDecimalCurrency_AllowanceOf1001_IssuesAndVoids()
        {
            // 第六輪複審必修 1：表頭明細合計先按預設 2 位取位成 1.00，明細的已折讓金額是 1.001，被誤判成「不屬於表頭」
            var w = await OpenAsync(sales: false, inventory: false);
            var invoice = await InvoiceDraftAsync(w, new() { ["幣別"] = await ThreeDecimalCurrencyAsync(), ["匯率"] = 100m, ["稅別"] = await TaxAsync("零稅率") }, Line("A", 1, 100));
            var line = Lines(w, await IssueOk(w, invoice))[0];
            var allowance = await AllowanceDraftAsync(w, invoice, (line, "價格折讓", 0, 1.001m));
            (await HeaderAsync(w, allowance, "含稅總計", "sallow")).Should().Be(1.001m);
            await IssueOk(w, allowance, null, "sallow");
            (await HeaderAsync(w, invoice, "已折讓金額")).Should().Be(1.001m);
            (await VoidAsync(w, allowance, "sallow")).StatusCode.Should().Be(HttpStatusCode.OK);
            ((await HeaderAsync(w, invoice, "已折讓金額")) ?? 0).Should().Be(0);
        }

        [Fact]
        public async Task T_AL7_NegativeAllowanceLine_IsRejected()
        {
            // 第六輪複審必修 2：B 有金額 100 與 −0.01 兩列；同一張折讓放 B 正列的價格折讓 +0.01 與 B 負列的退貨折讓（單價 −0.01），
            // 再把表頭換成 A、加 A 的價格折讓 10 開立：B 的兩條累計 0.01 − 0.01 = 0 相抵而放行。折讓明細的金額與退貨單價不能是負數
            var w = await OpenAsync(sales: false, inventory: false);
            var b = await InvoiceDraftAsync(w, new() { ["幣別"] = await w.Acc.CurrencyAsync("USD"), ["匯率"] = 30.5m, ["稅別"] = await TaxAsync("零稅率") },
                Line("A", 1, 100), Line("B", 1, -0.01m));
            var bLines = Lines(w, await IssueOk(w, b));
            var negative = bLines.Single(l => l.GetProperty("values").EnumerateObject().Any(p => p.Value.ValueKind == JsonValueKind.Number && p.Value.GetDecimal() == -0.01m));
            var positive = bLines.Single(l => Id(l) != Id(negative));

            var res = await PostAllowanceAsync(w, b, (positive, "價格折讓", 0, 0.01m), (negative, "退貨折讓", 1, 0));
            res.StatusCode.Should().Be(HttpStatusCode.BadRequest, "退貨折讓的單價 −0.01、金額 −0.01：" + await BodyOf(res));
            (await BodyOf(res)).Should().Contain("負數");
            // 只有正列的價格折讓照常可以存
            (await PostAllowanceAsync(w, b, (positive, "價格折讓", 0, 0.01m))).StatusCode.Should().Be(HttpStatusCode.Created);
        }
    }
}
