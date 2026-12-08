using System.Globalization;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.ConversionService.Commands.ConvertRecord;
using DynamicModules.Application.Dynamic.ConversionService.Data;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetPagedRecords;

namespace DynamicModules.Application.Dynamic.DemoService.Scenarios;

/// <summary>
/// 稅別與幣別的虛構資料（tax-currency 設計 §15 第 1～5 點）。稅別、幣別主檔的出廠記錄由開啟時建立，這裡只補示範：
/// 近 60 天的美元、日圓匯率（即期買入、即期賣出、中價，每 3 天一組，數字虛構；自動更新維持關閉，Demo 不連外部網站）；
/// 海外客戶（預設銷售幣別美元、預設稅別零稅率）的美元報價轉成美元訂單，訂單依自己的日期帶匯率；
/// 零售經銷客戶的「應稅 5%（內含）」報價；日本供應商的日圓採購單，依本位幣金額走一關簽核（原幣 300,000 以上，本位幣不到十萬）；
/// 一筆停用的稅別「（舊）應稅 5%」，有一張草稿報價仍用它。公司、人名全是虛構。
/// 新增的公司用自己的模組代號，不混進共用主檔情境的公司清單（其他情境挑公司時不會選到它們）。
/// </summary>
public sealed class TaxCurrencyScenario(IReadOnlyCollection<string> openApps) : IDemoScenario
{
    public string Key => "tax-currency";
    public int Seed => 20261208;

    private const string TaxSymbol = "tax/tax", CurrencySymbol = "currency/currency", RateTypeSymbol = "currency/rate-type", RateSymbol = "currency/rate";
    private const string PartnerSymbol = MasterScenario.PartnerSymbol;

    /// <summary>示範公司在 <see cref="DemoPlan.Records"/> 的鍵。</summary>
    public const string PartnerModule = "tc-partner";

    /// <summary>日圓採購單的單頭備註；採購單簽核的既有測試以門檻比未稅小計（原幣），日圓單改比本位幣，測試靠這個字串排除它。</summary>
    public const string JpyRemark = "日圓採購示範（簽核依本位幣金額）";

    private const string Admin = "admin";
    private const string Manager = "manager01";
    private const string Sales = "sales01";
    private const string Buyer = "buyer01";
    private const string PurchaseApprover = "ops01";

    public void Plan(DemoPlan plan)
    {
        var sales = openApps.Contains(DemoCatalog.SalesAppId);
        var purchase = openApps.Contains(DemoCatalog.PurchaseAppId);
        if (!sales && !purchase && !openApps.Contains(DemoCatalog.InventoryAppId)) return;
        var today = plan.Today;

        // ---- 接手開啟時建立的出廠記錄（稅別、幣別、匯率種類）----
        var adoptAt = plan.At(today.AddDays(-62));
        DemoRecord Adopt(string symbol, string field, string value) =>
            plan.Adopt(symbol, adoptAt, Admin, $"{symbol} {value} 接手", (ctx, ct) => FindAsync(ctx.Masters!, symbol, field, value, ct));
        var usd = Adopt(CurrencySymbol, "code", "USD");
        var jpy = Adopt(CurrencySymbol, "code", "JPY");
        var spotBuy = Adopt(RateTypeSymbol, "code", "spot-buy");
        var spotSell = Adopt(RateTypeSymbol, "code", "spot-sell");
        var mid = Adopt(RateTypeSymbol, "code", "mid");

        // ---- 匯率表：每 3 天一組（-60 到 -3 天），買入、賣出、中價 ----
        for (var k = 0; k < 20; k++)
        {
            var date = today.AddDays(-60 + k * 3);
            foreach (var (currency, buy, spread) in new[] { (usd, 31.50m + 0.35m * (decimal)Math.Sin(k * 0.7), 0.15m), (jpy, 0.2040m + 0.0012m * (decimal)Math.Sin(k * 0.5), 0.0016m) })
            {
                var sell = buy + spread;
                foreach (var (type, rate) in new[] { (spotBuy, buy), (spotSell, sell), (mid, (buy + sell) / 2) })
                {
                    var (c, t, r, d) = (currency, type, Math.Round(rate, 4), date);
                    plan.Create("tc-rate", plan.At(d), Admin, $"匯率 {d:MM-dd}", ctx => new CreateRecordRequest(ctx.Masters!.Ids.ModuleKeys[RateSymbol],
                        ctx.Masters.Values(RateSymbol, ("currency", c.Id), ("rateType", t.Id), ("date", Iso(d)), ("rate", r))));
                }
            }
        }

        if (sales)
        {
            var zeroRated = Adopt(TaxSymbol, "name", "零稅率");
            var inclusive = Adopt(TaxSymbol, "name", "應稅 5%（內含）");
            var item = MasterScenario.ItemByNo(plan, "FG-001");
            PlanOverseas(plan, usd, zeroRated, item);
            PlanRetail(plan, inclusive, item);
            PlanStaleTax(plan, item);
        }
        if (purchase) PlanJapan(plan, jpy);
    }

    private static DemoRecord NewPartner(DemoPlan plan, int daysAgo, string creator, string name, string role, string phone, Func<DemoContext, (string Code, object? Value)[]> defaults)
    {
        var record = plan.Create(PartnerModule, plan.At(plan.Today.AddDays(-daysAgo)), creator, $"往來對象 {name} 建立", ctx =>
        {
            var m = ctx.Masters!;
            var values = m.Values(PartnerSymbol, ("name", name), ("role", m.Opt(PartnerSymbol, role)), ("phone", phone),
                ("email", "service@example.com"), ("owner", creator), ("active", true));
            var contributed = role == "supplier" ? ctx.Purchase : ctx.Sales;
            foreach (var (code, value) in defaults(ctx)) values[contributed!.Key($"{PartnerSymbol}.{code}")] = System.Text.Json.JsonSerializer.SerializeToElement(value);
            return new CreateRecordRequest(m.Ids.ModuleKeys[PartnerSymbol], values);
        });
        record.Facts["name"] = name;
        return record;
    }

    /// <summary>海外客戶：預設銷售幣別美元、預設稅別零稅率；美元報價核准後轉成美元訂單（訂單依自己的日期帶匯率）。</summary>
    private static void PlanOverseas(DemoPlan plan, DemoRecord usd, DemoRecord zeroRated, DemoRecord item)
    {
        var customer = NewPartner(plan, 50, Sales, "Harbor Light Trading Co.", "customer", "+1-555-0142",
            _ => [("salesCurrency", usd.Id), ("salesTax", zeroRated.Id)]);
        var at = plan.At(plan.Today.AddDays(-9));
        var quote = plan.Create("tc-quote", at, Sales, "海外客戶美元報價單 建立", ctx => new CreateRecordRequest(ctx.Sales!.Ids.ModuleKeys["quote"],
            ctx.Sales.Values("quote", ("customer", customer.Id), ("quoteDate", Iso(plan.Today.AddDays(-9)))), Details: Lines(ctx, "quote-line", item, 4)));
        quote.Facts["customer"] = customer;
        at = After(plan, at, 0);
        plan.Refresh(quote, at, Sales, "海外客戶報價單 重讀");
        plan.Update(quote, at = After(plan, at, 0), Sales, "海外客戶報價單 送核准", Status("quote", "pending"));
        plan.Update(quote, at = After(plan, at, 1), Manager, "海外客戶報價單 核准", Status("quote", "approved"));
        plan.Refresh(quote, at = After(plan, at, 1), Sales, "海外客戶報價單 轉單前重讀");
        var order = plan.Convert("tc-order", at = After(plan, at, 0), Sales, "海外客戶報價單轉美元訂單", ctx =>
        {
            var rows = quote.DetailRows[ctx.Sales!.Ids.ModuleKeys["quote-line"]];
            return new ConvertRecordRequest(quote.Id, "sales-quote-to-order", null, null, rows.Select(r => new ConvertLineInput(r.Id, 4m)).ToList());
        });
        plan.Refresh(order, at = After(plan, at, 1), Sales, "海外客戶訂單 重讀");
        plan.Update(order, After(plan, at, 0), Sales, "海外客戶訂單 確認", Status("order", "confirmed"));
    }

    /// <summary>零售經銷客戶：一張「應稅 5%（內含）」的報價，示範含稅價倒推未稅與稅額。</summary>
    private static void PlanRetail(DemoPlan plan, DemoRecord inclusive, DemoRecord item)
    {
        var customer = NewPartner(plan, 48, Sales, "晨光零售經銷", "customer", "02-5550-3188", _ => []);
        plan.Create("tc-quote", plan.At(plan.Today.AddDays(-6)), Sales, "零售經銷內含稅報價單 建立", ctx => new CreateRecordRequest(ctx.Sales!.Ids.ModuleKeys["quote"],
            ctx.Sales.Values("quote", ("customer", customer.Id), ("quoteDate", Iso(plan.Today.AddDays(-6))), ("taxCode", inclusive.Id)),
            Details: Lines(ctx, "quote-line", item, 3)));
    }

    /// <summary>停用的稅別：先建立「（舊）應稅 5%」、有一張草稿報價用它，再停用（已存的單據仍讀得到、改得了其他欄位，新單據選不到）。</summary>
    private static void PlanStaleTax(DemoPlan plan, DemoRecord item)
    {
        var customer = NewPartner(plan, 47, Sales, "老街五金行", "customer", "02-5550-3190", _ => []);
        var tax = plan.Create("tc-tax", plan.At(plan.Today.AddDays(-46)), Admin, "稅別（舊）應稅 5% 建立", ctx =>
        {
            var m = ctx.Masters!;
            return new CreateRecordRequest(m.Ids.ModuleKeys[TaxSymbol], m.Values(TaxSymbol, ("name", "（舊）應稅 5%"), ("kind", m.Opt(TaxSymbol, "taxable")),
                ("rate", 5m), ("inclusive", false), ("direction", m.Opt(TaxSymbol, "both")), ("defaultSales", false), ("defaultPurchase", false), ("active", true)));
        });
        var at = plan.At(plan.Today.AddDays(-30));
        plan.Create("tc-quote", at, Sales, "停用稅別的草稿報價單 建立", ctx => new CreateRecordRequest(ctx.Sales!.Ids.ModuleKeys["quote"],
            ctx.Sales.Values("quote", ("customer", customer.Id), ("quoteDate", Iso(plan.Today.AddDays(-30))), ("taxCode", tax.Id)),
            Details: Lines(ctx, "quote-line", item, 2)));
        plan.Refresh(tax, After(plan, at, 1), Admin, "稅別（舊）應稅 5% 重讀");
        plan.Update(tax, After(plan, at, 2), Admin, "稅別（舊）應稅 5% 停用", (ctx, r) =>
            new UpdateRecordRequest(r.Id, ctx.Masters!.Values(TaxSymbol, ("active", false)), r.RowVersion));
    }

    /// <summary>日本供應商：預設採購幣別日圓；日圓採購單依本位幣未稅金額（41,600 左右，落在一萬到十萬之間）走一關簽核。</summary>
    private static void PlanJapan(DemoPlan plan, DemoRecord jpy)
    {
        var supplier = NewPartner(plan, 50, Buyer, "東京精工株式會社", "supplier", "+81-3-5550-0188", _ => [("purchaseCurrency", jpy.Id)]);
        var date = plan.Today.AddDays(-5);
        var at = plan.At(date);
        var po = plan.Create("tc-po", at, Buyer, "日圓採購單 建立", ctx => new CreateRecordRequest(ctx.Purchase!.Ids.ModuleKeys["po"],
            ctx.Purchase.Values("po", ("supplier", supplier.Id), ("orderDate", Iso(date)), ("status", ctx.Purchase.Opt("po", "draft")), ("remark", JpyRemark)),
            Details: new()
            {
                [ctx.Purchase.Ids.ModuleKeys["po-line"]] = [new DetailRowInput(null, ctx.Purchase.Values("po-line",
                    ("item", MasterScenario.ItemByNo(plan, "FG-001").Id), ("qty", 8m)), null)]
            }));
        at = After(plan, at, 0);
        plan.Run(at, Buyer, "日圓採購單 送簽", (ctx, ct) => DemoApprovalSteps.Submit(ctx, po, ctx.Purchase!.Ids.OptionIds["po.confirmed"], "請核准日圓採購", ct));
        plan.Run(After(plan, at, 0), PurchaseApprover, "日圓採購單 採購主管同意", (ctx, ct) => DemoApprovalSteps.Approve(ctx, po, "同意", ct));
    }

    private static Dictionary<string, List<DetailRowInput>> Lines(DemoContext ctx, string line, DemoRecord item, int qty) => new()
    {
        [ctx.Sales!.Ids.ModuleKeys[line]] = [new DetailRowInput(null, item is null
            ? ctx.Sales.Values(line, ("itemName", "示範品項"), ("qty", (decimal)qty), ("price", 100m))
            : ctx.Sales.Values(line, ("item", item.Id), ("qty", (decimal)qty)), null)]
    };

    private static Func<DemoContext, DemoRecord, UpdateRecordRequest> Status(string module, string code) =>
        (ctx, r) => new UpdateRecordRequest(r.Id, ctx.Sales!.Values(module, ("status", ctx.Sales.Opt(module, code))), r.RowVersion);

    /// <summary>晚於 <paramref name="after"/> 一點的時刻（同一天已無空檔時挪到隔天）。</summary>
    private static DateTime After(DemoPlan plan, DateTime after, int days) => plan.At(DateOnly.FromDateTime(after).AddDays(days), after);

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static async Task<ServiceResult> FindAsync(DemoContext masters, string symbol, string field, string value, CancellationToken ct)
    {
        var page = await masters.Sender.Send(new GetPagedRecordsRequest(masters.Ids.ModuleKeys[symbol], 1, PagedRequest.MaxPagesSize, null, [], [], null), ct);
        if (!page.IsSuccess) return page;
        var key = masters.Key($"{symbol}.{field}");
        var found = ((PagedResponse<DynamicRecordResponse>)page.Data!).Items
            .FirstOrDefault(r => r.Values.TryGetValue(key, out var v) && v?.GetString() == value);
        return found is null ? ServiceResult.NotFound(MessageRef.Literal($"找不到 {symbol} {value}")) : ServiceResult.Success(found);
    }
}
