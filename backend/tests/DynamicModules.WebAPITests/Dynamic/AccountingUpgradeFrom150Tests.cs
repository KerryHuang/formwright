using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static DynamicModules.WebAPITests.Dynamic.AccountingRig;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 會計 1.5.0（fl1，格式 39；Fixtures/apps-prev/accounting-1.5.0.json 取自 65459d019）升到 1.6.0（ac2r，格式 42；設計 §5.9、T-AR35、T-AR36）：
/// 舊版目錄的主機開啟、真的過帳收付款，再接同一個資料庫用目前的內建目錄升級。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class AccountingUpgradeFrom150Tests : IDisposable
{
    private const string Apps = Base + "/apps";
    private readonly string _oldDir = Path.Combine(Path.GetTempPath(), $"dm-acc150-{Guid.NewGuid():N}");
    private readonly TestApp _old;
    private TestApp? _new;

    public AccountingUpgradeFrom150Tests()
    {
        Directory.CreateDirectory(_oldDir);
        foreach (var file in Directory.GetFiles(AppCatalog.DefaultDirectory, "*.app.json"))
            File.Copy(file, Path.Combine(_oldDir, Path.GetFileName(file)));
        File.Copy(Path.Combine(AppContext.BaseDirectory, "apps-prev", "accounting-1.5.0.json"), Path.Combine(_oldDir, "accounting.app.json"), true);
        var catalog = AppCatalog.Load(_oldDir);
        _old = new TestApp { ExtraServices = s => { s.RemoveAll<AppCatalog>(); s.AddSingleton(catalog); } };
        _old.Clock.Fixed = new DateTime(2026, 12, 16, 10, 0, 0);
    }

    public void Dispose()
    {
        _new?.Dispose();
        _old.Dispose();
        Directory.Delete(_oldDir, true);
    }

    private HttpClient NewAdmin()
    {
        if (_new is null)
        {
            _new = new TestApp(seedDemoPeople: false, sharedConnectionString: _old.ConnectionString);
            _new.Clock.Fixed = _old.Clock.Fixed;
        }
        return _new.AsUser();
    }

    private T Db<T>(TestApp app, Func<DynamicDbContext, T> body)
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var result = body(db);
        db.SaveForTests();
        return result;
    }

    /// <summary>舊版開好的資料：一張銷項與一張進項發票（各含稅 10,500），各已收付 6,000。</summary>
    private sealed record Seeded(long Customer, long Supplier, long Bank, long Sinv, long Pinv, long DraftOther);

    private async Task<Seeded> SeedOldAsync()
    {
        var admin = _old.AsUser();
        var acc = await AccountingRig.OpenAsync(admin);
        var customer = await PartnerAsync(admin, "晨曦機械");
        var supplier = await PartnerAsync(admin, "青嵐五金", "供應商");
        var bank = await acc.BankAsync("一銀活存", await acc.AccountAsync("1113"));
        var sinv = await DocAsync(acc, admin, "sinv", "sinv-line", new() { ["客戶"] = customer },
            new() { ["品名"] = "顧問費", ["數量"] = 1, ["單價"] = 10000 });
        await MoveAsync(acc, _old.AsUser(Clerk), "sinv", sinv, "已開立", new() { ["發票號碼"] = "AB00000001" });
        var pinv = await DocAsync(acc, admin, "pinv", "pinv-line", new() { ["供應商"] = supplier, ["賣方統編"] = "24681357" },
            new() { ["品名"] = "五金零件", ["數量"] = 1, ["單價"] = 10000 });
        await MoveAsync(acc, _old.AsUser(Clerk), "pinv", pinv, "已入帳", new() { ["發票號碼"] = "QB00000001", ["賣方統編"] = "24681357" });
        await MoveAsync(acc, _old.AsUser(Cashier), "receipt", await ReceiptAsync(acc, _old.AsUser(Cashier), customer, bank, sinv, 6000), "已過帳", []);
        await MoveAsync(acc, _old.AsUser(Cashier), "payment", await PaymentAsync(acc, _old.AsUser(Cashier), supplier, bank, pinv, 6000), "已付款", []);
        // 升級前「其他」列已選需填往來對象的科目（舊版存得進去、過帳會失敗；升級後由過帳前的檢查擋）
        var draft = await DocAsync(acc, _old.AsUser(Cashier), "receipt", "receipt-line", new() { ["客戶"] = customer, ["收款帳戶"] = bank },
            new() { ["類別"] = await acc.Opt("receipt-line", "類別", "其他"), ["科目"] = await acc.AccountAsync("1141"), ["金額"] = 500 });
        return new Seeded(customer, supplier, bank, sinv, pinv, draft);
    }

    private static async Task<long> DocAsync(AccountingRig acc, HttpClient c, string header, string line, Dictionary<string, object> values,
        Dictionary<string, object> row)
    {
        var h = await acc.F(header);
        var l = await acc.F(line);
        var res = await c.PostAsJsonAsync($"{Base}/modules/{acc.Key(header)}/records", new
        {
            values = values.ToDictionary(kv => h[kv.Key], kv => kv.Value),
            details = new Dictionary<string, object[]> { [acc.Key(line)] = [new { values = row.ToDictionary(kv => l[kv.Key], kv => kv.Value) }] }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return Id(await JsonOf(res));
    }

    private static async Task<long> ReceiptAsync(AccountingRig acc, HttpClient c, long customer, long bank, long sinv, decimal amount) =>
        await DocAsync(acc, c, "receipt", "receipt-line", new() { ["客戶"] = customer, ["收款帳戶"] = bank },
            new() { ["類別"] = await acc.Opt("receipt-line", "類別", "沖發票"), ["銷項發票"] = sinv, ["金額"] = amount });

    private static async Task<long> PaymentAsync(AccountingRig acc, HttpClient c, long supplier, long bank, long pinv, decimal amount) =>
        await DocAsync(acc, c, "payment", "payment-line", new() { ["供應商"] = supplier, ["付款帳戶"] = bank },
            new() { ["類別"] = await acc.Opt("payment-line", "類別", "沖發票"), ["進項發票"] = pinv, ["金額"] = amount });

    private static async Task<HttpResponseMessage> TryMoveAsync(AccountingRig acc, HttpClient c, string code, long id, string state, Dictionary<string, object> values)
    {
        var f = await acc.F(code);
        var body = values.ToDictionary(kv => f[kv.Key], kv => kv.Value);
        body[f["狀態"]] = await acc.Opt(code, "狀態", state);
        var current = await acc.GetAsync(id);
        return await c.PutAsJsonAsync($"{Base}/records/{id}", new { values = body, rowVersion = current.GetProperty("rowVersion").GetString() });
    }

    private static async Task MoveAsync(AccountingRig acc, HttpClient c, string code, long id, string state, Dictionary<string, object> values)
    {
        var res = await TryMoveAsync(acc, c, code, id, state, values);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    private static async Task<(string Token, List<JsonElement> Items)> PreviewAsync(HttpClient admin)
    {
        var res = await admin.PostAsJsonAsync($"{Apps}/accounting/upgrade/preview", new { });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var preview = await JsonOf(res);
        return (preview.GetProperty("token").GetString()!, preview.GetProperty("items").EnumerateArray().ToList());
    }

    private static bool Selected(JsonElement i) => i.GetProperty("applicable").GetBoolean() && i.GetProperty("defaultSelected").GetBoolean();

    private static string ItemId(JsonElement i) => i.GetProperty("id").GetString()!;

    private static async Task<HttpResponseMessage> ApplyAsync(HttpClient admin, string token, IEnumerable<string> items) =>
        await admin.PostAsJsonAsync($"{Apps}/accounting/upgrade", new { token, items = items.ToArray() });

    private static readonly string[] SalesGroup =
    [
        "field:sinv.settledAmount", "field:sinv.receivedTotal", "field:sinv.refundedAmount", "field:receipt-line.refundPart",
        "field:receipt-line.baseAtInvoice", "field:receipt.baseBank", "field:receipt.fxPosted", "field:receipt.invoiceTotal", "field:receipt.otherTotal",
        "rules:receipt", "rules:receipt-line", "check:acc-sinv-refund-not-reopen", "check:acc-sinv-receipt-base-settled",
        "check:acc-receipt-other-account", "check:acc-receipt-refund-fee-cap", "event:acc-receipt-post",
    ];

    private static readonly string[] PurchaseGroup =
    [
        "field:pinv.settledAmount", "field:pinv.paidTotal", "field:pinv.refundedAmount", "field:payment-line.refundPart",
        "field:payment-line.baseAtInvoice", "field:payment.baseBank", "field:payment.fxPosted", "field:payment.invoiceTotal", "field:payment.otherTotal",
        "rules:payment", "rules:payment-line", "check:acc-pinv-refund-not-reopen", "check:acc-pinv-payment-base-settled",
        "check:acc-payment-other-account", "check:acc-payment-refund-fee-cap", "event:acc-payment-post",
    ];

    [Fact]
    public async Task T_AR36_DefaultSelection_Upgrades_OldPaymentsCountTowardTheCeiling()
    {
        var s = await SeedOldAsync();
        var admin = NewAdmin();
        var (token, items) = await PreviewAsync(admin);
        var ids = items.Where(Selected).Select(ItemId).ToList();
        ids.Should().Contain(SalesGroup).And.Contain(PurchaseGroup)
            .And.Contain(["field:account.otherLineLimit", "field:bank.refundFeeCap"], "沒改過的客戶全部預設勾選");
        var applied = await ApplyAsync(admin, token, ids);
        applied.StatusCode.Should().Be(HttpStatusCode.OK, await applied.Content.ReadAsStringAsync());
        Db(_new!, db => db.Set<App>().Single(a => a.Key == "accounting").PackageVersion).Should().Be("1.6.0");

        var now = await AccountingRig.AttachAsync(admin);
        var (sinvF, pinvF) = (await now.F("sinv"), await now.F("pinv"));
        Num(await now.GetAsync(s.Sinv), sinvF["累計收款（不含退款）"]).Should().Be(6000, "升級前已過帳的收款重算進累計");
        Num(await now.GetAsync(s.Pinv), pinvF["累計付款（不含退款）"]).Should().Be(6000);

        var cashier = _new!.AsUser(Cashier);
        await MoveAsync(now, cashier, "receipt", await ReceiptAsync(now, cashier, s.Customer, s.Bank, s.Sinv, 4500), "已過帳", []);
        var second = await DocAsync(now, cashier, "receipt", "receipt-line", new() { ["客戶"] = s.Customer, ["收款帳戶"] = s.Bank },
            new() { ["類別"] = await now.Opt("receipt-line", "類別", "其他"), ["科目"] = await now.AccountAsync("4611"), ["金額"] = 1 });
        await MoveAsync(now, cashier, "receipt", second, "已過帳", []);   // 既有科目的「其他列上限」在升級時算出來，才過得了帳
        Num(await now.GetAsync(s.Sinv), sinvF["累計收款（不含退款）"]).Should().Be(10500);
        // 升級前建的「其他」列草稿：過帳前的檢查擋下（T-AR35）
        var old = await TryMoveAsync(now, cashier, "receipt", s.DraftOther, "已過帳", []);
        old.StatusCode.Should().Be(HttpStatusCode.BadRequest, await old.Content.ReadAsStringAsync());
        (await old.Content.ReadAsStringAsync()).Should().Contain("其他列不能選需填往來對象的科目");

        await MoveAsync(now, cashier, "payment", await PaymentAsync(now, cashier, s.Supplier, s.Bank, s.Pinv, 4500), "已付款", []);
    }

    /// <summary>
    /// 舊版已經溢收、溢付的客戶也升得上來（ac2r 第三輪審查 M1）：發票 10,500 收付 6,000 後再折讓 5,250，未收 −750。
    /// 新的累計欄位照升級前的收付算出 6,000，超出折讓後的 5,250 是原本就有的，不是這次變差；升級後照新規則退得掉。
    /// </summary>
    [Fact]
    public async Task T_AR36_InvoicesAlreadyOverpaidInTheOldVersion_Upgrade_AndCanBeRefunded()
    {
        var s = await SeedOldAsync();
        var oldAdmin = _old.AsUser();
        var old = await AccountingRig.AttachAsync(oldAdmin);
        foreach (var (code, invoiceCode, invoiceLabel, qty, invoice) in new[]
                 { ("sallow", "sinv", "銷項發票", "退貨數量", s.Sinv), ("pallow", "pinv", "進項發票", "退出數量", s.Pinv) })
        {
            var line = (await old.GetAsync(invoice)).GetProperty("details").GetProperty(old.Key($"{invoiceCode}-line")).EnumerateArray().Single();
            var allowance = await DocAsync(old, oldAdmin, code, $"{code}-line", new() { [invoiceLabel] = invoice },
                new() { ["發票明細"] = Id(line), ["折讓類別"] = await old.Opt($"{code}-line", "折讓類別", "價格折讓"), [qty] = 0, ["價格折讓金額"] = 5000 });
            await MoveAsync(old, _old.AsUser(Clerk), code, allowance, "已開立", []);
        }
        Num(await old.GetAsync(s.Sinv), (await old.F("sinv"))["未收金額"]).Should().Be(-750, "夾具要真的溢收");
        Num(await old.GetAsync(s.Pinv), (await old.F("pinv"))["未付金額"]).Should().Be(-750, "夾具要真的溢付");

        var admin = NewAdmin();
        var (token, items) = await PreviewAsync(admin);
        var applied = await ApplyAsync(admin, token, items.Where(Selected).Select(ItemId));
        applied.StatusCode.Should().Be(HttpStatusCode.OK, await applied.Content.ReadAsStringAsync());

        var now = await AccountingRig.AttachAsync(admin);
        var (sinvF, pinvF) = (await now.F("sinv"), await now.F("pinv"));
        var (sinv, pinv) = (await now.GetAsync(s.Sinv), await now.GetAsync(s.Pinv));
        (Num(sinv, sinvF["累計收款（不含退款）"]), Num(sinv, sinvF["未收金額"]), Num(sinv, sinvF["溢收金額"])).Should().Be((6000m, -750m, 750m));
        (Num(pinv, pinvF["累計付款（不含退款）"]), Num(pinv, pinvF["未付金額"]), Num(pinv, pinvF["溢付金額"])).Should().Be((6000m, -750m, 750m));

        var cashier = _new!.AsUser(Cashier);
        await MoveAsync(now, cashier, "receipt", await ReceiptAsync(now, cashier, s.Customer, s.Bank, s.Sinv, -750), "已過帳", []);
        await MoveAsync(now, cashier, "payment", await PaymentAsync(now, cashier, s.Supplier, s.Bank, s.Pinv, -750), "已付款", []);
        Num(await now.GetAsync(s.Sinv), sinvF["未收金額"]).Should().Be(0);
        Num(await now.GetAsync(s.Pinv), pinvF["未付金額"]).Should().Be(0);
    }

    [Fact]
    public async Task T_AR36_SecondPaymentAfterUpgrade_IsBlockedByTheNewCeiling()
    {
        var s = await SeedOldAsync();
        // 升級前就建好第二張 4,500 的草稿（升級後挑不到已結清且未收 0 的發票）
        var old = await AccountingRig.AttachAsync(_old.AsUser());
        var spareReceipt = await ReceiptAsync(old, _old.AsUser(Cashier), s.Customer, s.Bank, s.Sinv, 4500);
        var sparePayment = await PaymentAsync(old, _old.AsUser(Cashier), s.Supplier, s.Bank, s.Pinv, 4500);
        var admin = NewAdmin();
        var (token, items) = await PreviewAsync(admin);
        var applied = await ApplyAsync(admin, token, items.Where(Selected).Select(ItemId));
        applied.StatusCode.Should().Be(HttpStatusCode.OK, await applied.Content.ReadAsStringAsync());
        var now = await AccountingRig.AttachAsync(admin);
        var cashier = _new!.AsUser(Cashier);

        await MoveAsync(now, cashier, "receipt", await ReceiptAsync(now, cashier, s.Customer, s.Bank, s.Sinv, 4500), "已過帳", []);
        var receipt = await TryMoveAsync(now, cashier, "receipt", spareReceipt, "已過帳", []);
        receipt.StatusCode.Should().Be(HttpStatusCode.Conflict, await receipt.Content.ReadAsStringAsync());
        await MoveAsync(now, cashier, "payment", await PaymentAsync(now, cashier, s.Supplier, s.Bank, s.Pinv, 4500), "已付款", []);
        var payment = await TryMoveAsync(now, cashier, "payment", sparePayment, "已付款", []);
        payment.StatusCode.Should().Be(HttpStatusCode.Conflict, await payment.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task T_AR36_PartialGroup_IsRejected_UncheckingAllKeepsTheOldRules()
    {
        var s = await SeedOldAsync();
        var admin = NewAdmin();
        var (token, items) = await PreviewAsync(admin);
        var ids = items.Where(Selected).Select(ItemId).ToList();

        foreach (var missing in new[]
        {
            "field:sinv.receivedTotal", "field:receipt-line.refundPart", "check:acc-sinv-refund-not-reopen", "check:acc-receipt-other-account",
            "field:pinv.paidTotal", "field:payment-line.refundPart", "check:acc-pinv-refund-not-reopen", "check:acc-payment-other-account",
            "field:account.otherLineLimit", "check:acc-receipt-refund-fee-cap", "field:bank.refundFeeCap",
        })
        {
            var partial = await ApplyAsync(admin, token, ids.Where(i => i != missing));
            partial.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"少勾 {missing}：{await partial.Content.ReadAsStringAsync()}");
        }

        var grouped = SalesGroup.Concat(PurchaseGroup).ToHashSet();
        bool Depends(JsonElement i) => i.GetProperty("dependsOn").EnumerateArray().Any(d => grouped.Contains(d.GetString()!));
        var none = items.Where(Selected).Where(i => !grouped.Contains(ItemId(i)) && !Depends(i)).Select(ItemId).ToList();
        var applied = await ApplyAsync(admin, token, none);
        applied.StatusCode.Should().Be(HttpStatusCode.OK, await applied.Content.ReadAsStringAsync());

        var now = await AccountingRig.AttachAsync(admin);
        var (h, l) = (await now.F("receipt"), await now.F("receipt-line"));
        var negative = await _new!.AsUser(Cashier).PostAsJsonAsync($"{Base}/modules/{now.Key("receipt")}/records", new
        {
            values = new Dictionary<string, object> { [h["客戶"]] = s.Customer, [h["收款帳戶"]] = s.Bank },
            details = new Dictionary<string, object[]>
            {
                [now.Key("receipt-line")] = [new { values = new Dictionary<string, object> { [l["類別"]] = await now.Opt("receipt-line", "類別", "沖發票"), [l["銷項發票"]] = s.Sinv, [l["金額"]] = -100 } }]
            }
        });
        negative.StatusCode.Should().Be(HttpStatusCode.BadRequest, "舊上限與舊規則都在：" + await negative.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task T_AR36_CustomizedCeiling_TurnsTheWholeSalesGroupOff()
    {
        await SeedOldAsync();
        Db(_old, db =>
        {
            var old = db.Set<Module>().SelectMany(m => m.Blocks).SelectMany(b => b.Fields).ToList();
            var app = db.Set<App>().Single(a => a.Key == "accounting").Id;
            var sinv = db.Set<Module>().Single(m => m.Id == db.Set<AppModule>().Single(x => x.AppId == app && x.Code == "sinv").ModuleId).Id;
            var fields = db.Set<Field>().Where(f => db.Set<Block>().Any(b => b.Id == f.BlockId && b.ModuleId == sinv)).ToList();
            var settled = fields.Single(f => f.LabelI18n.Resolve("zh-TW") == "已收金額");
            var total = fields.Single(f => f.LabelI18n.Resolve("zh-TW") == "本位幣含稅");
            settled.Config = settled.Config with { TraceTotal = settled.Config.TraceTotal! with { MaxFieldId = total.Id } };
            return old.Count;
        });
        var admin = NewAdmin();
        var (_, items) = await PreviewAsync(admin);
        foreach (var id in SalesGroup)
            items.Where(i => ItemId(i) == id).Should().OnlyContain(i => !i.GetProperty("defaultSelected").GetBoolean(), id);
        items.Where(i => PurchaseGroup.Contains(ItemId(i))).Should().OnlyContain(i => i.GetProperty("defaultSelected").GetBoolean(), "進項組不受影響");
    }
}
