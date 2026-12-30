using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.AccountingRig;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s3c6 會計進項（設計 §7.8、§8、§9、§17 s3c6；驗收 T-PI1～T-PI5、T-VA1～T-VA3 進項、付款、應付帳齡）：
/// 進項發票（採購轉、進貨轉、手開）、進貨折讓、付款、營業稅明細帳進項與 401 對照。
/// 業務單據（採購、進貨、退回）用管理者；發票入帳用會計人員 buyer01，付款用出納 keeper01，作廢與取消用會計主管 ops01。
/// </summary>
public abstract partial class AccountingSalesInvoiceTests
{
    private const string PoToReceipt = "inv-po-to-receipt", ReceiptToReturn = "inv-receipt-to-preturn";
    private const string ReceiptToPinv = "acc-receipt-to-pinv", PoToPinv = "acc-po-to-pinv", ReturnToPallow = "acc-preturn-to-pallow";
    private const string SellerTaxId = "24681357";

    private sealed record PWorld(AccountingRig Acc, InventoryRig? Inv, long Main, long Goods, long Supplier);

    /// <summary>開採購＋庫存（可不開）、會計；品項 B-200（進價 80）、主倉、供應商青嵐五金。</summary>
    private async Task<PWorld> OpenPurchaseAsync(bool purchase = true, bool inventory = true)
    {
        InventoryRig? inv = null;
        if (purchase || inventory) inv = await InventoryRig.OpenAsync(_admin, purchase: purchase, inventory: inventory);
        var acc = await AccountingRig.OpenAsync(_admin);
        var goods = await ItemAsync(_admin, "不鏽鋼板", no: "B-200", price: 120, cost: 80, unit: "片", supply: "外購");
        var main = inventory ? await inv!.WarehouseAsync("WH-A", "主倉") : 0;
        return new PWorld(acc, inv, main, goods, await PartnerAsync(_admin, "青嵐五金", "供應商"));
    }

    private static Dictionary<string, object> PLine(string name, decimal qty, decimal price) => new() { ["品名"] = name, ["數量"] = qty, ["單價"] = price };

    private async Task<HttpResponseMessage> PostPinvAsync(PWorld w, long? supplier, Dictionary<string, object>? header, params Dictionary<string, object>[] lines)
    {
        var h = await w.Acc.F("pinv");
        var l = await w.Acc.F("pinv-line");
        var values = new Dictionary<string, object> { [h["供應商"]] = supplier ?? w.Supplier, [h["賣方統編"]] = SellerTaxId };
        foreach (var (k, v) in header ?? []) values[h[k]] = v;
        return await _admin.PostAsJsonAsync($"{Base}/modules/{w.Acc.Key("pinv")}/records", new
        {
            values,
            details = new Dictionary<string, object[]>
            {
                [w.Acc.Key("pinv-line")] = lines.Select(x => (object)new { values = x.ToDictionary(kv => l[kv.Key], kv => kv.Value) }).ToArray()
            }
        });
    }

    private async Task<long> PinvDraftAsync(PWorld w, Dictionary<string, object>? header, params Dictionary<string, object>[] lines)
    {
        var res = await PostPinvAsync(w, null, header, lines);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await BodyOf(res));
        return Id(await JsonOf(res));
    }

    /// <summary>入帳（同時填發票號碼與賣方統編）；回傳原始回應。</summary>
    private async Task<HttpResponseMessage> PostPinvStateAsync(PWorld w, long id, string invoiceNo, HttpClient? c = null)
    {
        var f = await w.Acc.F("pinv");
        var current = await w.Acc.GetAsync(id);
        var values = new Dictionary<string, object> { [f["狀態"]] = await w.Acc.Opt("pinv", "狀態", "已入帳"), [f["發票號碼"]] = invoiceNo, [f["賣方統編"]] = SellerTaxId };
        return await (c ?? As(Clerk)).PutAsJsonAsync($"{Base}/records/{id}", new { values, rowVersion = current.GetProperty("rowVersion").GetString() });
    }

    private async Task<JsonElement> PinvPostOk(PWorld w, long id, string? invoiceNo = null)
    {
        var res = await PostPinvStateAsync(w, id, invoiceNo ?? NextInvoiceNo());
        res.StatusCode.Should().Be(HttpStatusCode.OK, await BodyOf(res));
        return await w.Acc.GetAsync(id);
    }

    private async Task<long> PostedPinvAsync(PWorld w, decimal amount, Dictionary<string, object>? header = null)
    {
        var id = await PinvDraftAsync(w, header, PLine("五金零件", 1, amount));
        await PinvPostOk(w, id);
        return id;
    }

    private static List<JsonElement> PLines(PWorld w, JsonElement record, string lineCode) =>
        record.GetProperty("details").GetProperty(w.Acc.Key(lineCode)).EnumerateArray().OrderBy(Id).ToList();

    private async Task<decimal?> PinvAsync(PWorld w, long id, string label, string code = "pinv") => Num(await w.Acc.GetAsync(id), (await w.Acc.F(code))[label]);

    private async Task<List<JsonElement>> VouchersBySourceAsync(PWorld w, long id, string code, string noLabel)
    {
        var no = Str(await w.Acc.GetAsync(id), (await w.Acc.F(code))[noLabel]);
        var v = await w.Acc.F("voucher");
        var list = new List<JsonElement>();
        foreach (var x in (await w.Acc.ListAsync("voucher")).Where(x => Str(x, v["來源單號"]) == no)) list.Add(await w.Acc.GetAsync(Id(x)));
        return list;
    }

    private async Task<List<(long Account, decimal Debit, decimal Credit, JsonElement Row)>> PEntriesAsync(PWorld w, long id, string code = "pinv", string noLabel = "內部單號")
    {
        var l = await w.Acc.F("voucher-line");
        var voucher = (await VouchersBySourceAsync(w, id, code, noLabel)).Should().ContainSingle().Subject;
        return w.Acc.VoucherLines(voucher).Select(r => ((long)Num(r, l["科目"])!.Value, Num(r, l["借方"]) ?? 0, Num(r, l["貸方"]) ?? 0, r)).ToList();
    }

    // ---- 採購與進貨 ----

    /// <summary>已確認的採購單（一列）；回傳採購單與明細 Id。</summary>
    private async Task<(long Po, long Line)> ConfirmedPoAsync(PWorld w, decimal qty, long? item = null)
    {
        var po = await w.Inv!.ConfirmPoAsync(_admin, await w.Inv.PoDraftAsync(w.Supplier, item ?? w.Goods, qty), _admin, "admin");
        return (Id(po), Id(po.GetProperty("details").GetProperty(w.Inv.Key("po-line"))[0]));
    }

    /// <summary>採購單轉進貨 <paramref name="qty"/> 並過帳；回傳進貨單與明細 Id。</summary>
    private async Task<(long Receipt, long Line)> ReceiveAsync(PWorld w, long po, long poLine, decimal qty)
    {
        var created = await R.OkAsync(await _admin.PostAsJsonAsync(R.ConvertUrl(po, PoToReceipt), new
        {
            values = new Dictionary<string, object> { [(await w.Inv!.F("receipt"))["入庫倉"]] = w.Main },
            lines = new[] { new { sourceLineId = poLine, quantity = qty } }
        }));
        var posted = await w.Inv.TransitionOk(_admin, await w.Inv.GetAsync(Id(created)), "receipt", "已過帳");
        return (Id(posted), Id((await w.Inv.GetAsync(Id(posted))).GetProperty("details").GetProperty(w.Inv.Key("receipt-line"))[0]));
    }

    private async Task<decimal> InvLineAsync(PWorld w, long header, string lineCode, string label)
    {
        var key = (await w.Inv!.F(lineCode))[label];
        return Num((await w.Inv.GetAsync(header)).GetProperty("details").GetProperty(w.Inv.Key(lineCode))[0], key) ?? 0m;
    }

    private async Task<HttpResponseMessage> VoidPinvAsync(PWorld w, long id)
    {
        var f = await w.Acc.F("pinv");
        var current = await w.Acc.GetAsync(id);
        return await As(Manager).PutAsJsonAsync($"{Base}/records/{id}", new
        {
            values = new Dictionary<string, object> { [f["狀態"]] = await w.Acc.Opt("pinv", "狀態", "已作廢"), [f["作廢原因"]] = "供應商開錯" },
            rowVersion = current.GetProperty("rowVersion").GetString()
        });
    }

    // ---- 最終審查建議 4：手開挑選的權限負向案例（I-55）、新報表無會計權限被擋 ----

    private T Db<T>(Func<DynamicDbContext, T> body)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var result = body(db);
        db.SaveForTests();
        return result;
    }

    private long GroupNamed(string zh) => Db(db => db.Set<PermissionGroup>().AsEnumerable().Single(g => g.NameI18n.Resolve("zh-TW") == zh).Id);

    /// <summary>會計人員可以讀進貨單（表頭與明細），但進貨明細的單價對他隱藏。</summary>
    private void ClerkReadsReceiptsWithoutPrice(PWorld w, string priceKey)
    {
        var clerk = GroupNamed("會計人員");
        Db(db =>
        {
            foreach (var key in new[] { w.Inv!.Key("receipt"), w.Inv.Key("receipt-line") })
            {
                var program = db.Set<Module>().Single(m => m.Key == key).ProgramCode;
                db.Set<GroupProgramPrivilege>().RemoveRange(db.Set<GroupProgramPrivilege>().Where(p => p.GroupId == clerk && p.ProgramCode == program));
                db.Set<GroupProgramPrivilege>().Add(new GroupProgramPrivilege { GroupId = clerk, ProgramCode = program, CanRead = true });
            }
            db.Set<FieldPermission>().Add(new FieldPermission { GroupId = clerk, FieldId = long.Parse(priceKey["f_".Length..]), Access = FieldAccess.Hidden });
            return 0;
        });
    }

    // ---- 付款 ----

    private sealed record PayLine(string Kind, decimal Amount, long? Invoice = null, long? Account = null);

    private async Task<HttpResponseMessage> PostPaymentAsync(PWorld w, long bank, decimal fee, decimal shortfall, decimal? rate, params PayLine[] lines)
    {
        var h = await w.Acc.F("payment");
        var l = await w.Acc.F("payment-line");
        var values = new Dictionary<string, object> { [h["供應商"]] = w.Supplier, [h["付款帳戶"]] = bank, [h["手續費"]] = fee, [h["少付"]] = shortfall };
        if (rate is { } r) values[h["付款匯率"]] = r;
        var rows = new List<object>();
        foreach (var x in lines)
        {
            var v = new Dictionary<string, object> { [l["類別"]] = await w.Acc.Opt("payment-line", "類別", x.Kind), [l["金額"]] = x.Amount };
            if (x.Invoice is { } inv) v[l["進項發票"]] = inv;
            if (x.Account is { } acc) v[l["科目"]] = acc;
            rows.Add(new { values = v });
        }
        return await As(Cashier).PostAsJsonAsync($"{Base}/modules/{w.Acc.Key("payment")}/records", new
        {
            values, details = new Dictionary<string, object[]> { [w.Acc.Key("payment-line")] = [.. rows] }
        });
    }

    private async Task<long> PaymentDraftAsync(PWorld w, long bank, decimal fee, decimal shortfall, decimal? rate, params PayLine[] lines)
    {
        var res = await PostPaymentAsync(w, bank, fee, shortfall, rate, lines);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await BodyOf(res));
        return Id(await JsonOf(res));
    }

    private async Task<HttpResponseMessage> MovePaymentAsync(PWorld w, long id, string state, string user = Cashier) =>
        await w.Acc.TransitionAsync(As(user), await w.Acc.GetAsync(id), "payment", state);

    private async Task<long> PaidAsync(PWorld w, long bank, decimal fee, decimal shortfall, decimal? rate, params PayLine[] lines)
    {
        var id = await PaymentDraftAsync(w, bank, fee, shortfall, rate, lines);
        var paid = await MovePaymentAsync(w, id, "已付款");
        paid.StatusCode.Should().Be(HttpStatusCode.OK, await BodyOf(paid));
        return id;
    }

    private async Task<string?> PinvStatusAsync(PWorld w, long id) => Str(await w.Acc.GetAsync(id), (await w.Acc.F("pinv"))["狀態"]);

    // ---- 進貨折讓 ----

    private async Task<HttpResponseMessage> PostPallowAsync(PWorld w, long invoice, params (JsonElement Line, string Kind, decimal Qty, decimal Discount)[] lines)
    {
        var h = await w.Acc.F("pallow");
        var l = await w.Acc.F("pallow-line");
        var rows = new List<object>();
        foreach (var x in lines)
            rows.Add(new
            {
                values = new Dictionary<string, object>
                {
                    [l["發票明細"]] = Id(x.Line), [l["折讓類別"]] = await w.Acc.Opt("pallow-line", "折讓類別", x.Kind),
                    [l["退出數量"]] = x.Qty, [l["價格折讓金額"]] = x.Discount
                }
            });
        return await _admin.PostAsJsonAsync($"{Base}/modules/{w.Acc.Key("pallow")}/records", new
        {
            values = new Dictionary<string, object> { [h["進項發票"]] = invoice },
            details = new Dictionary<string, object[]> { [w.Acc.Key("pallow-line")] = [.. rows] }
        });
    }

    private async Task IssuePallowOk(PWorld w, long id)
    {
        var res = await w.Acc.TransitionAsync(As(Clerk), await w.Acc.GetAsync(id), "pallow", "已開立");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await BodyOf(res));
    }

    /// <summary>某列第一欄的值：空白回 null；不是數字也不是空白就讓測試失敗，不當 0。</summary>
    private static decimal? Value(List<JsonElement> lines, string id)
    {
        var v = lines.Single(l => l.GetProperty("id").GetString() == id).GetProperty("values").EnumerateArray().First();
        return v.ValueKind switch
        {
            JsonValueKind.Number => v.GetDecimal(),
            JsonValueKind.Null => null,
            _ => throw new Xunit.Sdk.XunitException($"401 對照的 {id} 列不是數字：{v}"),
        };
    }

    /// <summary>xUnit 同一類別內的測試依序跑；拆成巢狀類別才能和其他類別平行、分到不同 CI 分片（s3c6 CI 第 4 份逾時）。</summary>
    public sealed class Purchases : AccountingSalesInvoiceTests
    {
        // ---- T-PI1：採購 10 → 進貨 8 → 進貨轉進項發票；已開票進貨不能取消 ----
        [Fact]
        public async Task T_PI1_ReceiptToPurchaseInvoice_CountsReceiptAndPoLines_AndBlocksCancellingTheReceipt()
        {
            var w = await OpenPurchaseAsync();
            IntegrationReport().Should().Be("fromInventory=Active;fromPurchase=Active;fromReceipt=Active;fromReceiptPurchase=Active;fromSales=Waiting（waiting: 等待 sales）;fromSalesInventory=Waiting（waiting: 等待 sales）",
                "開採購與庫存時進項三個整合都要啟用");
            var (po, poLine) = await ConfirmedPoAsync(w, 10);
            var (receipt, receiptLine) = await ReceiveAsync(w, po, poLine, 8);

            var draft = await R.OkAsync(await ConvertAsync(_admin, receipt, ReceiptToPinv, (receiptLine, 8)));
            var l = await w.Acc.F("pinv-line");
            var row = PLines(w, await w.Acc.GetAsync(Id(draft)), "pinv-line")[0];
            Num(row, l["進貨明細"]).Should().Be(receiptLine);
            Num(row, l["進貨的採購明細"]).Should().Be(poLine, "採購明細由進貨明細推得");
            Num(row, l["單價"]).Should().Be(80);
            Num(await w.Acc.GetAsync(Id(draft)), (await w.Acc.F("pinv"))["來源進貨單"]).Should().Be(receipt);
            (await InvLineAsync(w, receipt, "receipt-line", "已開票量")).Should().Be(0, "草稿不計");

            var posted = await PinvPostOk(w, Id(draft));
            (await InvLineAsync(w, receipt, "receipt-line", "已開票量")).Should().Be(8);
            (await InvLineAsync(w, po, "po-line", "已開票量")).Should().Be(8, "依進貨開票同時扣推得的採購明細");

            var over = await ConvertAsync(_admin, receipt, ReceiptToPinv, (receiptLine, 1));
            over.StatusCode.Should().NotBe(HttpStatusCode.Created, "進貨明細已全數開票");

            var cancel = await w.Inv!.TransitionAsync(_admin, await w.Inv.GetAsync(receipt), "receipt", "已取消");
            cancel.StatusCode.Should().Be(HttpStatusCode.Conflict, await BodyOf(cancel));
            (await BodyOf(cancel)).Should().Contain(Str(posted, (await w.Acc.F("pinv"))["內部單號"])!, "列出擋住的進項發票");

            var voided = await VoidPinvAsync(w, Id(draft));
            voided.StatusCode.Should().Be(HttpStatusCode.OK, await BodyOf(voided));
            (await InvLineAsync(w, receipt, "receipt-line", "已開票量")).Should().Be(0, "作廢減回");
            (await InvLineAsync(w, po, "po-line", "已開票量")).Should().Be(0);
        }

        [Fact]
        public async Task PoToPurchaseInvoice_ForOrderedQtyItems_CountsThePoLine()
        {
            var w = await OpenPurchaseAsync(inventory: false);
            var service = await ItemAsync(_admin, "設備保養", no: "S-300", price: 2000, cost: 1500, type: "服務");
            var (po, poLine) = await ConfirmedPoAsync(w, 2, service);
            var draft = await R.OkAsync(await ConvertAsync(_admin, po, PoToPinv, (poLine, 2)));
            await PinvPostOk(w, Id(draft));
            (await InvLineAsync(w, po, "po-line", "已開票量")).Should().Be(2, "服務列依採購量開票");
            var goodsPo = await ConfirmedPoAsync(w, 3);
            var notOrdered = await ConvertAsync(_admin, goodsPo.Po, PoToPinv, (goodsPo.Line, 3));
            notOrdered.StatusCode.Should().NotBe(HttpStatusCode.Created, "依進貨量開票的實物品項不能從採購單轉");
        }

        // ---- 手開挑進貨明細 ----
        [Fact]
        public async Task ManualPurchaseInvoice_PicksReceiptLines_OfTheSameSupplier()
        {
            var w = await OpenPurchaseAsync();
            var (po, poLine) = await ConfirmedPoAsync(w, 10);
            var (receipt, receiptLine) = await ReceiveAsync(w, po, poLine, 5);
            var pick = (await w.Acc.F("pinv-line"))["進貨明細"];
            var h = await w.Acc.F("pinv");
            var url = $"{Base}/fields/{pick["f_".Length..]}/line-options?match.{h["供應商"]}={w.Supplier}&match.{h["幣別"]}={await w.Acc.CurrencyAsync("TWD")}";
            var options = await JsonOf(await _admin.GetAsync(url));   // 挑選看操作者對進貨單的讀權（I-55），會計人員沒有庫存權限
            options.GetProperty("items").EnumerateArray().Select(i => long.Parse(i.GetProperty("id").GetString()!)).Should().Equal([receiptLine]);

            var other = await PartnerAsync(_admin, "遠岫供應", "供應商");
            var wrong = await PostPinvAsync(w, other, null, new Dictionary<string, object> { ["進貨明細"] = receiptLine, ["數量"] = 5 });
            wrong.StatusCode.Should().Be(HttpStatusCode.BadRequest, "別家供應商的進貨明細不能挑：" + await BodyOf(wrong));

            var pinv = await PinvDraftAsync(w, null, new Dictionary<string, object> { ["進貨明細"] = receiptLine, ["數量"] = 5 });
            await PinvPostOk(w, pinv);
            (await InvLineAsync(w, receipt, "receipt-line", "已開票量")).Should().Be(5);
            (await InvLineAsync(w, po, "po-line", "已開票量")).Should().Be(5);
        }

        /// <summary>
        /// 進貨明細的單價對會計人員隱藏：挑選清單不帶單價；明細試算不回推得的單價；存檔不推得（用他自己填的 99），回應與重讀都不是 80。
        /// </summary>
        [Fact]
        public async Task ManualPick_ReceiptPriceHidden_NotDerived_InOptionsPreviewSaveOrReread()
        {
            var w = await OpenPurchaseAsync();
            var (po, poLine) = await ConfirmedPoAsync(w, 10);
            var (_, receiptLine) = await ReceiveAsync(w, po, poLine, 5);
            var sourcePrice = (await w.Inv!.F("receipt-line"))["單價"];
            ClerkReadsReceiptsWithoutPrice(w, sourcePrice);
            var (l, h) = (await w.Acc.F("pinv-line"), await w.Acc.F("pinv"));
            var twd = await w.Acc.CurrencyAsync("TWD");

            var url = $"{Base}/fields/{l["進貨明細"]["f_".Length..]}/line-options?match.{h["供應商"]}={w.Supplier}&match.{h["幣別"]}={twd}";
            var options = await As(Clerk).GetAsync(url);
            var optionsBody = await BodyOf(options);
            options.StatusCode.Should().Be(HttpStatusCode.OK, optionsBody);
            var items = JsonDocument.Parse(optionsBody).RootElement.GetProperty("items").EnumerateArray().ToList();
            items.Select(i => long.Parse(i.GetProperty("id").GetString()!)).Should().Equal([receiptLine], "讀得到進貨單就挑得到");
            optionsBody.Should().NotContain(sourcePrice, "挑選清單不帶隱藏的單價欄");

            var preview = await As(Clerk).PostAsJsonAsync($"{Base}/modules/{w.Acc.Key("pinv-line")}/rows/preview", new
            {
                values = new Dictionary<string, object> { [l["進貨明細"]] = receiptLine, [l["數量"]] = 5 },
                headerValues = new Dictionary<string, object> { [h["供應商"]] = w.Supplier, [h["幣別"]] = twd },
            });
            preview.StatusCode.Should().Be(HttpStatusCode.OK, await BodyOf(preview));
            var patch = (await JsonOf(preview)).GetProperty("patch");
            patch.TryGetProperty(l["單價"], out _).Should().BeFalse("試算不回推得的單價：" + patch);
            patch.GetProperty(l["品名"]).GetString().Should().Be("不鏽鋼板", "讀得到的欄位照常推得");

            var created = await As(Clerk).PostAsJsonAsync($"{Base}/modules/{w.Acc.Key("pinv")}/records", new
            {
                values = new Dictionary<string, object> { [h["供應商"]] = w.Supplier, [h["賣方統編"]] = SellerTaxId },
                details = new Dictionary<string, object[]>
                {
                    [w.Acc.Key("pinv-line")] = [new { values = new Dictionary<string, object> { [l["進貨明細"]] = receiptLine, [l["數量"]] = 5, [l["單價"]] = 99 } }]
                }
            });
            var body = await BodyOf(created);
            created.StatusCode.Should().Be(HttpStatusCode.Created, body);
            var record = JsonDocument.Parse(body).RootElement;
            var saved = PLines(w, record, "pinv-line").Single();
            Num(saved, l["單價"]).Should().Be(99, "來源單價隱藏，不推得、留操作者填的值");
            var reread = PLines(w, await w.Acc.GetAsync(Id(record), As(Clerk)), "pinv-line").Single();
            Num(reread, l["單價"]).Should().Be(99);
            Str(reread, l["品名"]).Should().Be("不鏽鋼板");
        }

        /// <summary>會計人員完全讀不到進貨單：挑選清單被擋，存檔時不推得來源單價（I-55），之後由讀得到的同事挑選照常推得。</summary>
        [Fact]
        public async Task ManualPick_NoReadOnReceipts_OptionsDenied_NothingDerived()
        {
            var w = await OpenPurchaseAsync();
            var (po, poLine) = await ConfirmedPoAsync(w, 10);
            var (_, receiptLine) = await ReceiveAsync(w, po, poLine, 5);
            var (l, h) = (await w.Acc.F("pinv-line"), await w.Acc.F("pinv"));
            var twd = await w.Acc.CurrencyAsync("TWD");

            var url = $"{Base}/fields/{l["進貨明細"]["f_".Length..]}/line-options?match.{h["供應商"]}={w.Supplier}&match.{h["幣別"]}={twd}";
            var options = await As(Clerk).GetAsync(url);
            var optionsBody = await BodyOf(options);
            if (options.StatusCode == HttpStatusCode.OK)
                JsonDocument.Parse(optionsBody).RootElement.GetProperty("items").EnumerateArray().Should().BeEmpty("讀不到進貨單就沒有可挑的明細：" + optionsBody);
            else options.StatusCode.Should().BeOneOf(HttpStatusCode.Forbidden, HttpStatusCode.NotFound);

            var created = await As(Clerk).PostAsJsonAsync($"{Base}/modules/{w.Acc.Key("pinv")}/records", new
            {
                values = new Dictionary<string, object> { [h["供應商"]] = w.Supplier, [h["賣方統編"]] = SellerTaxId },
                details = new Dictionary<string, object[]>
                {
                    [w.Acc.Key("pinv-line")] = [new { values = new Dictionary<string, object> { [l["進貨明細"]] = receiptLine, [l["數量"]] = 5, [l["單價"]] = 99, [l["品名"]] = "自填品名" } }]
                }
            });
            var body = await BodyOf(created);
            if (created.StatusCode == HttpStatusCode.Created)
            {
                var row = PLines(w, await w.Acc.GetAsync(Id(JsonDocument.Parse(body).RootElement)), "pinv-line").Single();
                Num(row, l["單價"]).Should().Be(99, "讀不到來源，不推得");
                Str(row, l["品名"]).Should().Be("自填品名");
            }
            else created.StatusCode.Should().BeOneOf([HttpStatusCode.BadRequest, HttpStatusCode.Forbidden], body);
            body.Should().NotContain("\"不鏽鋼板\"", "回應不帶讀不到的來源品名");
        }

        /// <summary>沒有會計權限的人執行、匯出應付帳齡、401 對照、進銷項彙總都被擋，回應不帶任何數字。</summary>
        [Fact]
        public async Task NewReports_WithoutAccountingPermission_RunAndExportDenied()
        {
            var w = await OpenPurchaseAsync(purchase: false, inventory: false);
            await PostedPinvAsync(w, 60000);
            foreach (var name in new[] { "應付帳齡", "營業稅申報彙總（401 對照）", "進銷項彙總" })
            {
                var id = await w.Acc.ReportIdAsync(name);
                (await w.Acc.RunAsync(name, as_: As(Viewer))).GetProperty("state").GetString().Should().NotBeNullOrEmpty("會計查詢有分享，能看");
                var run = await As("sales01").PostAsJsonAsync($"{Base}/reports/{id}/run", new { range = new { kind = "thisMonth", n = (int?)null } });
                var runBody = await BodyOf(run);
                run.StatusCode.Should().BeOneOf([HttpStatusCode.Forbidden, HttpStatusCode.NotFound], $"{name}：{runBody}");
                runBody.Should().NotContain("60000").And.NotContain("3000");
                var export = await As("sales01").GetAsync($"{Base}/reports/{id}/export");
                export.StatusCode.Should().BeOneOf([HttpStatusCode.Forbidden, HttpStatusCode.NotFound], name);
            }
        }

        /// <summary>
        /// s3c6 走查 6：已全數開票的進貨明細仍出現在「從進貨明細帶入」的清單（同銷項 I-40：挑選條件沒有數量比較），
        /// 但不會重複開票：再挑一次存檔就被來源明細的數量上限擋下（409），已開票量不變。
        /// </summary>
        [Fact]
        public async Task ManualPick_FullyBilledReceiptLine_StillListed_ButSavingIsBlocked()
        {
            var w = await OpenPurchaseAsync();
            var (po, poLine) = await ConfirmedPoAsync(w, 10);
            var (receipt, receiptLine) = await ReceiveAsync(w, po, poLine, 5);
            await PinvPostOk(w, Id(await R.OkAsync(await ConvertAsync(_admin, receipt, ReceiptToPinv, (receiptLine, 5)))));
            (await InvLineAsync(w, receipt, "receipt-line", "已開票量")).Should().Be(5);

            var blocked = await PostPinvAsync(w, null, null, new Dictionary<string, object> { ["進貨明細"] = receiptLine, ["數量"] = 5 });
            var blockedBody = await BodyOf(blocked);
            blocked.StatusCode.Should().Be(HttpStatusCode.Conflict, "已全數開票，連草稿都存不進去：" + blockedBody);
            blockedBody.Should().Contain("超過來源明細的數量");
            (await InvLineAsync(w, receipt, "receipt-line", "已開票量")).Should().Be(5, "被擋下的存檔不計");
        }

        // ---- T-PI2：可扣抵與不可扣抵 ----
        [Fact]
        public async Task T_PI2_Deductible_DebitsInputTax_NonDeductible_DebitsTheNonDeductibleRole()
        {
            var w = await OpenPurchaseAsync(purchase: false, inventory: false);
            (await w.Acc.F("pinv-line")).Keys.Should().NotContain(["進貨明細", "採購明細"], "T-SW2：只開會計時整合欄位不出現，手開照常入帳");
            var deductible = await PinvDraftAsync(w, null, new Dictionary<string, object> { ["品項"] = w.Goods, ["品名"] = "不鏽鋼板", ["數量"] = 8, ["單價"] = 80 });
            await PinvPostOk(w, deductible);
            var entries = await PEntriesAsync(w, deductible);
            entries.Select(e => (e.Account, e.Debit, e.Credit)).Should().BeEquivalentTo(new[]
            {
                (await w.Acc.AccountAsync("5121"), 640m, 0m),
                (await w.Acc.AccountAsync("1281"), 32m, 0m),
                (await w.Acc.AccountAsync("2141"), 0m, 672m),
            });
            var l = await w.Acc.F("voucher-line");
            var ap = entries.Single(e => e.Credit == 672).Row;
            Num(ap, l["來源進項發票"]).Should().Be(deductible, "應付分錄帶來源發票，付款才沖得到");
            Num(ap, l["往來對象"]).Should().Be(w.Supplier);

            var non = await PinvDraftAsync(w, new() { ["可扣抵"] = false }, PLine("交際用禮品", 1, 1000));
            await PinvPostOk(w, non);
            (await PEntriesAsync(w, non)).Select(e => (e.Account, e.Debit, e.Credit)).Should().BeEquivalentTo(new[]
            {
                (await w.Acc.AccountAsync("5121"), 1000m, 0m),
                (await w.Acc.AccountAsync("6188"), 50m, 0m),
                (await w.Acc.AccountAsync("2141"), 0m, 1050m),
            });
        }

        // ---- T-PI3：費用列無品項選科目；唯一依供應商＋號碼 ----
        [Fact]
        public async Task T_PI3_ExpenseLine_UsesTheChosenAccount_InvoiceNoUniquePerSupplier()
        {
            var w = await OpenPurchaseAsync(purchase: false, inventory: false);
            var rent = await w.Acc.AccountAsync("6112");
            var pinv = await PinvDraftAsync(w, null, new Dictionary<string, object> { ["品名"] = "12 月房租", ["數量"] = 1, ["單價"] = 20000, ["進貨或費用科目"] = rent });
            await PinvPostOk(w, pinv, "QA12345678");
            (await PEntriesAsync(w, pinv)).Should().Contain(e => e.Account == rent && e.Debit == 20000);

            var again = await PinvDraftAsync(w, null, PLine("12 月房租", 1, 20000));
            var duplicate = await PostPinvStateAsync(w, again, "QA12345678");
            duplicate.StatusCode.Should().Be(HttpStatusCode.BadRequest, await BodyOf(duplicate));
            (await BodyOf(duplicate)).Should().Contain("這個供應商的發票號碼已登錄過");

            var other = await PartnerAsync(_admin, "遠岫供應", "供應商");
            var res = await PostPinvAsync(w, other, null, PLine("零件", 1, 100));
            var otherId = Id(await JsonOf(res));
            (await PostPinvStateAsync(w, otherId, "QA12345678")).StatusCode.Should().Be(HttpStatusCode.OK, "不同供應商可以同號");

            (await VoidPinvAsync(w, pinv)).StatusCode.Should().Be(HttpStatusCode.OK);
            (await PostPinvStateAsync(w, again, "QA12345678")).StatusCode.Should().Be(HttpStatusCode.BadRequest, "作廢的號碼也不能再用");
        }
    }


    /// <summary>xUnit 同一類別內的測試依序跑；拆成巢狀類別才能和其他類別平行、分到不同 CI 分片（s3c6 CI 第 4 份逾時）。</summary>
    public sealed class PurchasePayments : AccountingSalesInvoiceTests
    {
        // ---- T-PI4：少付記進貨折讓、已結清自動轉移 ----
        [Fact]
        public async Task T_PI4_ShortPayment_CreditsPurchaseDiscount_AndSettlesTheInvoice()
        {
            var w = await OpenPurchaseAsync(purchase: false, inventory: false);
            var bank = await w.Acc.BankAsync("一銀活存", await w.Acc.AccountAsync("1113"));
            var pinv = await PostedPinvAsync(w, 10000);   // 含稅 10500
            (await PinvAsync(w, pinv, "未付金額")).Should().Be(10500);

            var payment = await PaidAsync(w, bank, 30, 100, null, new PayLine("沖發票", 10500, pinv));
            (await PinvAsync(w, payment, "實付金額", "payment")).Should().Be(10430, "10500 + 手續費 30 − 少付 100");
            var entries = await PEntriesAsync(w, payment, "payment", "付款單號");
            entries.Select(e => (e.Account, e.Debit, e.Credit)).Should().BeEquivalentTo(new[]
            {
                (await w.Acc.AccountAsync("2141"), 10500m, 0m),
                (await w.Acc.AccountAsync("6131"), 30m, 0m),
                (await w.Acc.AccountAsync("1113"), 0m, 10430m),
                (await w.Acc.AccountAsync("5161"), 0m, 100m),
            });
            var l = await w.Acc.F("voucher-line");
            Num(entries.Single(e => e.Debit == 10500).Row, l["來源進項發票"]).Should().Be(pinv);
            Num(entries.Single(e => e.Credit == 10430).Row, l["銀行帳戶"]).Should().Be(bank);
            (await PinvStatusAsync(w, pinv)).Should().Be(await w.Acc.Opt("pinv", "狀態", "已結清"), "未付 0 自動轉已結清");

            var allowance = await PostPallowAsync(w, pinv, (PLines(w, await w.Acc.GetAsync(pinv), "pinv-line")[0], "價格折讓", 0, 100));
            allowance.StatusCode.Should().Be(HttpStatusCode.Created, "ac2r（#529）：已結清的發票可以開折讓（取代 I-44）：" + await BodyOf(allowance));

            (await MovePaymentAsync(w, payment, "已取消")).StatusCode.Should().Be(HttpStatusCode.BadRequest, "出納不能取消已付款的付款單");
            (await MovePaymentAsync(w, payment, "已取消", Manager)).StatusCode.Should().Be(HttpStatusCode.OK);
            (await PinvStatusAsync(w, pinv)).Should().Be(await w.Acc.Opt("pinv", "狀態", "已入帳"), "取消付款後自動轉回已入帳");
        }

        /// <summary>
        /// 修正第二輪建議 2（I-55）＋ac2r R-01：進項發票的未付金額（含本位幣）對出納隱藏時，挑發票的條件「未付不是 0」判斷不了，
        /// 清單是空的、存檔被擋；清單、明細試算與錯誤訊息都不帶該值。只隱藏本位幣時照常挑得到，「挑選時發票未付本位幣」不推得。
        /// 先付一部分，讓未付與應付不同數字。
        /// </summary>
        [Fact]
        public async Task PaymentPick_InvoiceOpenAmountHidden_NotLeakedInOptionsPreviewSaveOrReread()
        {
            var w = await OpenPurchaseAsync(purchase: false, inventory: false);
            var bank = await w.Acc.BankAsync("一銀活存", await w.Acc.AccountAsync("1113"));
            var pinv = await PostedPinvAsync(w, 12340);   // 含稅 12957
            await PaidAsync(w, bank, 0, 0, null, new PayLine("沖發票", 1000, pinv));
            (await PinvAsync(w, pinv, "未付金額")).Should().Be(11957);
            const string open = "11957";

            var cashier = GroupNamed("出納");
            var hf = await w.Acc.F("pinv");
            Db(db =>
            {
                foreach (var label in new[] { "未付金額", "未付本位幣" })
                    db.Set<FieldPermission>().Add(new FieldPermission { GroupId = cashier, FieldId = long.Parse(hf[label]["f_".Length..]), Access = FieldAccess.Hidden });
                return 0;
            });
            var asCashier = await As(Cashier).GetAsync($"{Base}/records/{pinv}");
            asCashier.StatusCode.Should().Be(HttpStatusCode.OK);
            (await BodyOf(asCashier)).Should().NotContain(open, "前提：出納讀發票時看不到未付金額");

            var (h, l) = (await w.Acc.F("payment"), await w.Acc.F("payment-line"));
            var twd = await w.Acc.CurrencyAsync("TWD");
            var options = await As(Cashier).GetAsync($"{Base}/fields/{l["進項發票"]["f_".Length..]}/line-options?match.{h["供應商"]}={w.Supplier}&match.{h["幣別"]}={twd}");
            var optionsBody = await BodyOf(options);
            options.StatusCode.Should().Be(HttpStatusCode.OK, optionsBody);
            JsonDocument.Parse(optionsBody).RootElement.GetProperty("items").EnumerateArray().Select(i => long.Parse(i.GetProperty("id").GetString()!))
                .Should().BeEmpty("條件欄位看不到，一列都不列（R-01）");
            optionsBody.Should().NotContain(open, "挑選清單不帶隱藏的未付金額");
            JsonDocument.Parse(optionsBody).RootElement.GetProperty("reason").GetString().Should().NotBeNullOrEmpty("挑選器要說明為什麼是空的");

            var kind = await w.Acc.Opt("payment-line", "類別", "沖發票");
            var preview = await As(Cashier).PostAsJsonAsync($"{Base}/modules/{w.Acc.Key("payment-line")}/rows/preview", new
            {
                values = new Dictionary<string, object> { [l["類別"]] = kind, [l["進項發票"]] = pinv },
                headerValues = new Dictionary<string, object> { [h["供應商"]] = w.Supplier, [h["付款帳戶"]] = bank },
            });
            var previewBody = await BodyOf(preview);
            preview.StatusCode.Should().Be(HttpStatusCode.Forbidden, "看不到挑選條件，試算整個拒絕（vg1 §7.3）：" + previewBody);
            previewBody.Should().NotContain(open, "試算不回推得的未付金額");

            var refused = await PostPaymentAsync(w, bank, 0, 0, null, new PayLine("沖發票", 500, pinv));
            var refusedBody = await BodyOf(refused);
            refused.StatusCode.Should().Be(HttpStatusCode.Forbidden, "挑不到的發票，直接送也存不了：" + refusedBody);
            refusedBody.Should().NotContain(open, "錯誤訊息不帶隱藏的未付金額");

            var openKey = long.Parse(hf["未付金額"]["f_".Length..]);
            Db(db =>
            {
                db.Set<FieldPermission>().Remove(db.Set<FieldPermission>().Single(p => p.GroupId == cashier && p.FieldId == openKey));
                return 0;
            });
            // 走查 r2 項 4：金額類的挑選欄位帶格式設定，前端照清單、詳情同一套顯示；文字欄位沒有。仍隱藏的未付本位幣在欄資訊裡缺席
            var shown = await BodyOf(await As(Cashier).GetAsync($"{Base}/fields/{l["進項發票"]["f_".Length..]}/line-options?match.{h["供應商"]}={w.Supplier}&match.{h["幣別"]}={twd}"));
            var columns = JsonDocument.Parse(shown).RootElement.GetProperty("columns").EnumerateArray().ToList();
            var collectible = columns.Single(c => c.GetProperty("key").GetString() == hf["應付金額"]).GetProperty("format");
            (collectible.GetProperty("type").GetString(), collectible.GetProperty("resultType").GetString(), collectible.GetProperty("scaleFrom").GetBoolean())
                .Should().Be(("formula", "currency", true));
            columns.Single(c => c.GetProperty("key").GetString() == hf["發票號碼"]).TryGetProperty("format", out _).Should().BeFalse();
            columns.Select(c => c.GetProperty("key").GetString()).Should().NotContain(hf["未付本位幣"], "隱藏欄位在欄資訊裡也缺席");

            var created = await PostPaymentAsync(w, bank, 0, 0, null, new PayLine("沖發票", 500, pinv));
            var body = await BodyOf(created);
            created.StatusCode.Should().Be(HttpStatusCode.Created, body);
            // 目的欄位直接斷言缺席或 JSON null（修正第三輪建議 3），不只靠字串比對
            static void AbsentOrNull(JsonElement row, string key, string where) =>
                (!row.GetProperty("values").TryGetProperty(key, out var v) || v.ValueKind == JsonValueKind.Null).Should().BeTrue($"{where}：{row}");
            AbsentOrNull(PLines(w, JsonDocument.Parse(body).RootElement, "payment-line").Single(), l["挑選時發票未付本位幣"], "存檔回應");
            var id = Id(JsonDocument.Parse(body).RootElement);
            var reread = await As(Cashier).GetAsync($"{Base}/records/{id}");
            var rereadBody = await BodyOf(reread);
            reread.StatusCode.Should().Be(HttpStatusCode.OK, rereadBody);
            var row = PLines(w, JsonDocument.Parse(rereadBody).RootElement, "payment-line").Single();
            AbsentOrNull(row, l["挑選時發票未付本位幣"], "重讀（出納讀不到來源的未付本位幣，不推得）");
            Num(row, l["金額"]).Should().Be(500);
        }

        [Fact]
        public async Task Payment_OverpayBlocked_AdvanceInBaseOnly_ForeignPaymentRealisesFx()
        {
            var w = await OpenPurchaseAsync(purchase: false, inventory: false);
            var bank = await w.Acc.BankAsync("一銀活存", await w.Acc.AccountAsync("1113"));
            var pinv = await PostedPinvAsync(w, 10000);

            var over = await PaymentDraftAsync(w, bank, 0, 0, null, new PayLine("沖發票", 11000, pinv));
            var paid = await MovePaymentAsync(w, over, "已付款");
            paid.StatusCode.Should().Be(HttpStatusCode.Conflict, "超付：" + await BodyOf(paid));
            (await BodyOf(paid)).Should().Contain("上限 10500");

            var split = await PaidAsync(w, bank, 0, 0, null, new PayLine("沖發票", 10500, pinv), new PayLine("預付", 500));
            (await PEntriesAsync(w, split, "payment", "付款單號")).Should().Contain(e => e.Account == w.Acc.AccountAsync("1261").Result && e.Debit == 500, "多付的記預付貨款");

            var usdRes = await w.Acc.PostBankAsync("一銀美金", await w.Acc.AccountAsync("1112"), currency: "USD");
            var usdBank = Id(await JsonOf(usdRes));
            var foreignAdvance = await PostPaymentAsync(w, usdBank, 0, 0, 31m, new PayLine("預付", 100));
            foreignAdvance.StatusCode.Should().Be(HttpStatusCode.BadRequest, "外幣不收預付");

            var usd = await w.Acc.CurrencyAsync("USD");
            var usdInv = await PostedPinvAsync(w, 1000, new() { ["幣別"] = usd, ["匯率"] = 31.0m, ["稅別"] = await TaxAsync("零稅率") });
            var fx = await PaidAsync(w, usdBank, 0, 0, 31.5m, new PayLine("沖發票", 1000, usdInv));
            (await PEntriesAsync(w, fx, "payment", "付款單號")).Select(e => (e.Account, e.Debit, e.Credit)).Should().BeEquivalentTo(new[]
            {
                (await w.Acc.AccountAsync("2141"), 31000m, 0m),
                (await w.Acc.AccountAsync("7531"), 500m, 0m),
                (await w.Acc.AccountAsync("1112"), 0m, 31500m),
            }, "付款時匯率上升，多付的本位幣是兌換損失");
        }

        // ---- T-PI5：採購退回 2 → 轉進貨折讓 → 已開票量減 2 ----
        [Fact]
        public async Task T_PI5_PurchaseReturn_ToAllowance_ReducesBilledQty_AndReversesInputTax()
        {
            var w = await OpenPurchaseAsync();
            var (po, poLine) = await ConfirmedPoAsync(w, 10);
            var (receipt, receiptLine) = await ReceiveAsync(w, po, poLine, 10);
            var pinv = await R.OkAsync(await ConvertAsync(_admin, receipt, ReceiptToPinv, (receiptLine, 10)));
            var posted = await PinvPostOk(w, Id(pinv));

            var ret = await R.OkAsync(await ConvertAsync(_admin, receipt, ReceiptToReturn, (receiptLine, 2)));
            await w.Inv!.TransitionOk(_admin, await w.Inv.GetAsync(Id(ret)), "preturn", "已過帳");
            var returnLine = Id((await w.Inv.GetAsync(Id(ret))).GetProperty("details").GetProperty(w.Inv.Key("preturn-line"))[0]);

            var allowance = await R.OkAsync(await ConvertAsync(_admin, Id(ret), ReturnToPallow, (returnLine, 2)));
            var h = await w.Acc.F("pallow");
            var l = await w.Acc.F("pallow-line");
            var draft = await w.Acc.GetAsync(Id(allowance));
            var row = PLines(w, draft, "pallow-line")[0];
            Num(draft, h["來源採購退回單"]).Should().Be(Id(ret));
            Num(row, l["採購退回明細"]).Should().Be(returnLine);
            var put = await _admin.PutAsJsonAsync($"{Base}/records/{Id(allowance)}", new
            {
                values = new Dictionary<string, object> { [h["進項發票"]] = Id(pinv) },
                details = new Dictionary<string, object[]>
                {
                    [w.Acc.Key("pallow-line")] = [new { id = Id(row), values = new Dictionary<string, object> { [l["發票明細"]] = Id(PLines(w, posted, "pinv-line")[0]) }, rowVersion = row.GetProperty("rowVersion").GetString() }]
                },
                rowVersion = draft.GetProperty("rowVersion").GetString()
            });
            put.StatusCode.Should().Be(HttpStatusCode.OK, await BodyOf(put));
            await IssuePallowOk(w, Id(allowance));

            (await InvLineAsync(w, receipt, "receipt-line", "已開票量")).Should().Be(8, "退出折讓減回進貨明細的已開票量");
            (await InvLineAsync(w, po, "po-line", "已開票量")).Should().Be(8, "推得的採購明細也減回");
            (await PinvAsync(w, Id(pinv), "已折讓金額")).Should().Be(168, "160 外加 5%");
            (await PinvAsync(w, Id(pinv), "應付金額")).Should().Be(672);

            var entries = await PEntriesAsync(w, Id(allowance), "pallow", "折讓單號");
            entries.Select(e => (e.Account, e.Debit, e.Credit)).Should().BeEquivalentTo(new[]
            {
                (await w.Acc.AccountAsync("2141"), 168m, 0m),
                (await w.Acc.AccountAsync("5151"), 0m, 160m),
                (await w.Acc.AccountAsync("1281"), 0m, 8m),
            });
            Num(entries.Single(e => e.Debit == 168).Row, (await w.Acc.F("voucher-line"))["來源進項發票"]).Should().Be(Id(pinv), "沖原發票的應付");
            var t = await w.Acc.F("vat");
            (await w.Acc.ListAsync("vat")).Should().Contain(r => Num(r, t["本位幣未稅金額"]) == -160 && Num(r, t["本位幣稅額"]) == -8
                && Str(r, t["方向"]) == w.Acc.Opt("vat", "方向", "進項").Result);
        }

        // ---- T-VA1、T-VA3：進項的申報所屬日期 ----
        [Fact]
        public async Task T_VA1_PurchaseSide_FilingDateDefaultsToInvoiceDate_VoidMirrors()
        {
            var w = await OpenPurchaseAsync(purchase: false, inventory: false);
            var pinv = await PostedPinvAsync(w, 2000, new() { ["發票日期"] = "2026-12-05" });
            var t = await w.Acc.F("vat");
            var row = (await w.Acc.ListAsync("vat")).Should().ContainSingle().Subject;
            Str(row, t["方向"]).Should().Be(await w.Acc.Opt("vat", "方向", "進項"));
            Str(row, t["申報日期"]).Should().Be("2026-12-05", "沒填申報所屬日期就用發票日期");
            Str(row, t["統一編號"]).Should().Be(SellerTaxId);
            Num(row, t["本位幣未稅金額"]).Should().Be(2000);
            Num(row, t["本位幣稅額"]).Should().Be(100);
            Num(row, t["進項發票"]).Should().Be(pinv);
            (await VoidPinvAsync(w, pinv)).StatusCode.Should().Be(HttpStatusCode.OK);
            (await w.Acc.ListAsync("vat")).Select(x => Num(x, t["本位幣未稅金額"])).Should().BeEquivalentTo(new decimal?[] { 2000, -2000 }, "作廢鏡像負數");
        }

        [Fact]
        public async Task T_VA3_FilingDateInTheNextPeriod_OnlyCountsThere()
        {
            var w = await OpenPurchaseAsync(purchase: false, inventory: false);
            var early = await PostPinvAsync(w, null, new() { ["發票日期"] = "2026-12-05", ["申報所屬日期"] = "2026-12-01" }, PLine("零件", 1, 100));
            early.StatusCode.Should().Be(HttpStatusCode.BadRequest, "申報所屬日期不能早於發票日期");

            await PostedPinvAsync(w, 60000, new() { ["發票日期"] = "2026-12-05", ["申報所屬日期"] = "2027-01-10" });
            var t = await w.Acc.F("vat");
            Str((await w.Acc.ListAsync("vat")).Single(), t["申報日期"]).Should().Be("2027-01-10");
            async Task<List<JsonElement>> Form401() =>
                (await w.Acc.RunAsync("營業稅申報彙總（401 對照）")).GetProperty("statement").GetProperty("lines").EnumerateArray().ToList();
            var december = await Form401();
            Value(december, "inGoods").Should().BeNull("申報所屬日期在下一期，本期（12 月）沒有進項");
            Value(december, "inGoodsTax").Should().BeNull();
            Value(december, "payable").Should().Be(0);

            _app.Clock.Fixed = new DateTime(2027, 1, 16, 10, 0, 0);   // 下一期（1 月）
            var january = await Form401();
            Value(january, "inGoods").Should().Be(60000, "下一期計入");
            Value(january, "inGoodsTax").Should().Be(3000);
            Value(january, "payable").Should().Be(-3000, "只有進項，留抵");
        }

        // ---- T-VA2：401 對照 ----
        [Fact]
        public async Task T_VA2_Form401_Summary_PayableIs1900_AndCountsPendingCertificates()
        {
            var w = await OpenAsync(sales: false, inventory: false);
            var taxable = await InvoiceDraftAsync(w, null, Line("顧問費", 1, 100000));
            var issued = await IssueOk(w, taxable);
            await IssueOk(w, await InvoiceDraftAsync(w, new() { ["稅別"] = await TaxAsync("零稅率") }, Line("外銷", 1, 20000)));
            var allowance = await AllowanceDraftAsync(w, taxable, (Lines(w, issued)[0], "價格折讓", 0, 2000));
            await IssueOk(w, allowance, null, "sallow");

            var pw = new PWorld(w.Acc, null, 0, w.Goods, await PartnerAsync(_admin, "青嵐五金", "供應商"));
            await PostedPinvAsync(pw, 60000);

            var report = await w.Acc.RunAsync("營業稅申報彙總（401 對照）");
            var lines = report.GetProperty("statement").GetProperty("lines").EnumerateArray().ToList();
            Value(lines, "outTaxable").Should().Be(98000, "應稅 100,000 − 折讓 2,000");
            Value(lines, "outTax").Should().Be(4900);
            Value(lines, "outZero").Should().Be(20000);
            Value(lines, "outAllow").Should().Be(-2000);
            Value(lines, "outAllowTax").Should().Be(-100);
            Value(lines, "inGoods").Should().Be(60000);
            Value(lines, "inGoodsTax").Should().Be(3000);
            Value(lines, "payable").Should().Be(1900, "5,000 − 100 − 3,000");
            Value(lines, "certPending").Should().Be(1, "折讓證明單還沒收回");
            report.ToString().Should().Contain("上期累積留抵稅額請自行加計；本表僅供對照，申報以財政部系統為準");
        }

        // ---- 應付帳齡 ----
        [Fact]
        public async Task ApAging_BucketsOpenAmountByDueDate()
        {
            _app.Clock.Fixed = new DateTime(2026, 12, 31, 10, 0, 0);
            var w = await OpenPurchaseAsync(purchase: false, inventory: false);
            var bank = await w.Acc.BankAsync("一銀活存", await w.Acc.AccountAsync("1113"));
            var late = await PostedPinvAsync(w, 1000, new() { ["發票日期"] = "2026-10-16", ["付款天數"] = 30 });
            await PostedPinvAsync(w, 2000, new() { ["發票日期"] = "2026-12-20", ["付款天數"] = 30 });
            var paid = await PostedPinvAsync(w, 4000, new() { ["發票日期"] = "2026-09-01" });
            await PaidAsync(w, bank, 0, 0, null, new PayLine("沖發票", 4200, paid));
            await PaidAsync(w, bank, 0, 0, null, new PayLine("沖發票", 50, late));

            var statement = (await w.Acc.RunAsync("應付帳齡")).GetProperty("statement");
            statement.GetProperty("columns").EnumerateArray().Select(c => c.GetProperty("label").GetString()).Should().Equal(["未到期", "31–60 天", "合計"]);
            var ap = statement.GetProperty("lines").EnumerateArray().Single(l => l.GetProperty("id").GetString() == "ap");
            ap.GetProperty("values").EnumerateArray().Select(v => v.GetDecimal()).Should().Equal([2100m, 1000m, 3100m]);
        }

        /// <summary>T-SW1：開採購、沒開會計時，採購明細的已開票量沒有來源，不能手填。</summary>
        [Fact]
        public async Task PurchaseWithoutAccounting_BilledQtyStaysZero_AndIsNotManual()
        {
            var rig = await InventoryRig.OpenAsync(_admin, inventory: false);
            var supplier = await PartnerAsync(_admin, "青嵐五金", "供應商");
            var item = await ItemAsync(_admin, "不鏽鋼板", no: "B-200", price: 120, cost: 80, unit: "片", supply: "外購");
            var h = await rig.F("po");
            var l = await rig.F("po-line");
            var manual = await _admin.PostAsJsonAsync($"{Base}/modules/{rig.Key("po")}/records", new
            {
                values = new Dictionary<string, object> { [h["供應商"]] = supplier },
                details = new Dictionary<string, object[]> { [rig.Key("po-line")] = [new { values = new Dictionary<string, object> { [l["品項"]] = item, [l["數量"]] = 5, [l["已開票量"]] = 5 } }] }
            });
            manual.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await BodyOf(manual)).Should().Contain("已開票量由系統依下游單據計算，不能手動修改");
            var po = await rig.PoDraftAsync(supplier, item, 5);
            (Num(po.GetProperty("details").GetProperty(rig.Key("po-line"))[0], l["已開票量"]) ?? 0).Should().Be(0, "沒開會計就沒有開票來源");
        }
    }
}
