using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// txh：內建採購套件的稅別、幣別與簽核（tax-currency 設計 §4、§5、T-TX1、T-CY2、T-CO5、T-CO7）。
/// 虛構情境：向日本供應商以日圓下採購單，匯率表手動維護（即期賣出，採購方向的預設匯率種類）；本位幣新台幣。
/// </summary>
[Trait("Category", "Postgres")]
public class PurchaseTaxCurrencyTests : TaxCurrencyKit
{
    private const string Po = "pur-po", PoLine = "pur-po-line";

    private Task OpenPurchaseAsync() => OpenAsync("purchase", ("buyer", "sales"), ("manager", "sales-manager"));

    private async Task<long> Supplier(string name, long? purchaseTax = null, long? purchaseCurrency = null)
    {
        var id = await PartnerAsync(Admin, name, "供應商");
        if (purchaseTax is null && purchaseCurrency is null) return id;
        var values = new Dictionary<string, object?>();
        var f = await FieldsByLabel(Admin, "master-partner");
        if (purchaseTax is { } t) values[f["預設進項稅別"]] = t;
        if (purchaseCurrency is { } c) values[f["預設採購幣別"]] = c;
        var rv = (await Read(id)).GetProperty("rowVersion").GetString();
        (await Admin.PutAsJsonAsync($"{Base}/records/{id}", new { values, rowVersion = rv })).StatusCode.Should().Be(HttpStatusCode.OK);
        return id;
    }

    private async Task<long> NewPo(long supplier, string? date = null, decimal price = 100, decimal qty = 1, Dictionary<string, object?>? extra = null)
    {
        var values = new Dictionary<string, object?> { ["供應商"] = supplier };
        if (date is not null) values["採購日期"] = date;
        foreach (var (k, v) in extra ?? []) values[k] = v;
        var item = await ItemAsync(Admin, "零件 " + Guid.NewGuid().ToString("N")[..6], cost: 1m);
        return await Create(Po, values, new() { [PoLine] = [new() { ["品項"] = item, ["數量"] = qty, ["單價"] = price }] });
    }

    [Fact]
    public async Task PurchaseDefaults_UseTheInputTaxAndTheSpotSellRate()   // T-TX1、T-CY2（採購方向）
    {
        await OpenPurchaseAsync();
        var jpy = await CurrencyId("JPY");
        var supplier = await Supplier("日本供應商", purchaseCurrency: jpy);
        await AddRate("JPY", "spot-sell", Day(-8), 0.2000m);
        await AddRate("JPY", "spot-sell", Day(-3), 0.2100m);
        await AddRate("JPY", "spot-buy", Day(-2), 0.1900m);

        var po = await NewPo(supplier, Day(-1), price: 1_000_000m);
        (await Ref(po, Po, "幣別")).Should().Be(jpy);
        (await Ref(po, Po, "匯率種類")).Should().Be(await RateTypeId("spot-sell"));
        (await Num(po, Po, "匯率")).Should().Be(0.2100m);
        (await Ref(po, Po, "稅別")).Should().Be(await TaxId("應稅 5%（外加）"), "採購預設進項稅別旗標");
        (await Num(po, Po, "未稅小計")).Should().Be(1_000_000m);
        (await Num(po, Po, "本位幣未稅")).Should().Be(210_000m);
    }

    [Fact]
    public async Task ApprovalThreshold_UsesTheBaseCurrencyAmount()   // T-CO5
    {
        await OpenPurchaseAsync();
        var jpy = await CurrencyId("JPY");
        var supplier = await Supplier("日本供應商", purchaseCurrency: jpy);
        await AddRate("JPY", "spot-sell", Day(-3), 0.2100m);

        // 日圓 300,000（本位幣 63,000）：原幣已過大額門檻 100,000，但本位幣只到一般層級（一層簽核）
        var po = await NewPo(supplier, Day(-1), price: 300_000m);
        (await Num(po, Po, "本位幣未稅")).Should().Be(63_000m);
        var rv = (await Read(po)).GetProperty("rowVersion").GetString();
        var submit = await Admin.PostAsJsonAsync($"{Base}/records/{po}/approval/submit",
            new { to = long.Parse((await Opt(Po, "狀態", "已確認"))[4..]), recordRowVersion = rv });
        submit.StatusCode.Should().Be(HttpStatusCode.Created, await submit.Content.ReadAsStringAsync());
        var current = (await JsonOf(await Admin.GetAsync($"{Base}/records/{po}/approval"))).GetProperty("current");
        current.GetProperty("stages").GetArrayLength().Should().Be(1, "63,000 落在一萬以上的一層流程，不是原幣 300,000 的兩層");
    }

    [Fact]
    public async Task InactiveSupplier_CannotBePicked()   // T-CO7（採購）
    {
        await OpenPurchaseAsync();
        var supplier = await Supplier("停用供應商");
        var f = await FieldsByLabel(Admin, "master-partner");
        var rv = (await Read(supplier)).GetProperty("rowVersion").GetString();
        (await Admin.PutAsJsonAsync($"{Base}/records/{supplier}", new { values = new Dictionary<string, object?> { [f["啟用"]] = false }, rowVersion = rv }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var res = await TryCreate(Po, new() { ["供應商"] = supplier });
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}
