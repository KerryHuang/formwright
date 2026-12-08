using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// txh 測試的共用操作：用內建的銷售、採購、庫存套件（含稅別 tax、幣別 currency 兩個主檔）驗稅別與幣別（tax-currency 設計 T-TX、T-CY、T-CO）。
/// 欄位一律用 zh-TW 標籤找鍵；主檔記錄用名稱、代碼找 Id。
/// </summary>
public abstract class TaxCurrencyKit : IDisposable
{
    protected const string Apps = Base + "/apps";
    protected const string Tax = "master-tax", Currency = "master-currency", RateType = "master-rate-type", Rate = "master-rate";
    protected const string Quote = "sales-quote", QuoteLine = "sales-quote-line", Order = "sales-order", OrderLine = "sales-order-line";

    protected readonly TestApp App = new();
    protected readonly HttpClient Admin;

    protected TaxCurrencyKit() => Admin = App.AsUser();

    public void Dispose() => App.Dispose();

    protected long GroupId(string key)
    {
        using var scope = App.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<DynamicDbContext>().Set<PermissionGroup>().Single(g => g.Key == key).Id;
    }

    protected async Task OpenAsync(string id, params (string Code, string Group)[] map)
    {
        var groupMap = map.ToDictionary(m => m.Code, m => (object)new { mode = "map", groupId = GroupId(m.Group) });
        var res = await Admin.PostAsJsonAsync($"{Apps}/packages/{id}/open", new { groupMap });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
    }

    protected Task OpenSalesAsync() => OpenAsync("sales", ("sales", "sales"), ("manager", "sales-manager"));

    private readonly Dictionary<string, Dictionary<string, string>> _fields = new();

    protected async Task<Dictionary<string, string>> F(string module)
    {
        if (!_fields.TryGetValue(module, out var f)) _fields[module] = f = await FieldsByLabel(Admin, module);
        return f;
    }

    protected async Task<string> K(string module, string label) => (await F(module))[label];

    protected async Task<List<JsonElement>> All(string module, HttpClient? as_ = null)
    {
        var page = await JsonOf(await (as_ ?? Admin).GetAsync($"{Base}/modules/{module}/records/paged?currentPage=1&pagesSize=200"));
        return page.GetProperty("items").EnumerateArray().ToList();
    }

    /// <summary>主檔裡標題欄位（欄位標籤 label）等於 value 的那一筆 Id。</summary>
    protected async Task<long> IdOf(string module, string label, string value)
    {
        var key = await K(module, label);
        return (await All(module)).Single(r => r.GetProperty("values").TryGetProperty(key, out var v) && v.GetString() == value).GetProperty("id").GetInt64();
    }

    protected Task<long> TaxId(string name) => IdOf(Tax, "名稱", name);
    protected Task<long> CurrencyId(string code) => IdOf(Currency, "代碼", code);
    protected Task<long> RateTypeId(string code) => IdOf(RateType, "代碼", code);

    protected async Task<HttpResponseMessage> TryCreate(string module, Dictionary<string, object?> byLabel, Dictionary<string, List<Dictionary<string, object?>>>? details = null, HttpClient? as_ = null)
    {
        var f = await F(module);
        var body = new Dictionary<string, object?> { ["values"] = byLabel.ToDictionary(kv => f[kv.Key], kv => kv.Value) };
        if (details is not null)
        {
            var d = new Dictionary<string, object[]>();
            foreach (var (child, rows) in details)
            {
                var cf = await F(child);
                d[child] = rows.Select(r => (object)new { values = r.ToDictionary(kv => cf[kv.Key], kv => kv.Value) }).ToArray();
            }
            body["details"] = d;
        }
        return await (as_ ?? Admin).PostAsJsonAsync($"{Base}/modules/{module}/records", body);
    }

    protected async Task<long> Create(string module, Dictionary<string, object?> byLabel, Dictionary<string, List<Dictionary<string, object?>>>? details = null, HttpClient? as_ = null)
    {
        var res = await TryCreate(module, byLabel, details, as_);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    protected async Task<JsonElement> Read(long id) => await JsonOf(await Admin.GetAsync($"{Base}/records/{id}"));

    protected async Task<HttpResponseMessage> TryUpdate(long id, string module, Dictionary<string, object?> byLabel, HttpClient? as_ = null)
    {
        var f = await F(module);
        var rv = (await Read(id)).GetProperty("rowVersion").GetString();
        return await (as_ ?? Admin).PutAsJsonAsync($"{Base}/records/{id}", new { values = byLabel.ToDictionary(kv => f[kv.Key], kv => kv.Value), rowVersion = rv });
    }

    protected async Task<JsonElement> Update(long id, string module, Dictionary<string, object?> byLabel)
    {
        var res = await TryUpdate(id, module, byLabel);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    /// <summary>記錄 id 的欄位值（以 zh-TW 標籤取）；沒有值回 null。</summary>
    protected async Task<JsonElement?> Value(long id, string module, string label, JsonElement? record = null)
    {
        var r = record ?? await Read(id);
        return r.GetProperty("values").TryGetProperty(await K(module, label), out var v) && v.ValueKind != JsonValueKind.Null ? v : null;
    }

    protected async Task<decimal?> Num(long id, string module, string label, JsonElement? record = null) => (await Value(id, module, label, record))?.GetDecimal();

    protected async Task<long?> Ref(long id, string module, string label, JsonElement? record = null) => (await Value(id, module, label, record))?.GetInt64();

    /// <summary>新增往來對象（客戶），可帶銷售貢獻欄位（預設銷項稅別、預設銷售幣別，以 Id）。</summary>
    protected async Task<long> Customer(string name, long? salesTax = null, long? salesCurrency = null)
    {
        var id = await PartnerAsync(Admin, name);
        if (salesTax is null && salesCurrency is null) return id;
        var values = new Dictionary<string, object?>();
        var f = await FieldsByLabel(Admin, "master-partner");
        if (salesTax is { } t) values[f["預設銷項稅別"]] = t;
        if (salesCurrency is { } c) values[f["預設銷售幣別"]] = c;
        var rv = (await Read(id)).GetProperty("rowVersion").GetString();
        (await Admin.PutAsJsonAsync($"{Base}/records/{id}", new { values, rowVersion = rv })).StatusCode.Should().Be(HttpStatusCode.OK);
        return id;
    }

    /// <summary>新增一筆匯率（幣別代碼、匯率種類代碼、日期、匯率）。</summary>
    protected async Task<long> AddRate(string currency, string rateType, string date, decimal rate) =>
        await Create(Rate, new() { ["幣別"] = await CurrencyId(currency), ["匯率種類"] = await RateTypeId(rateType), ["日期"] = date, ["匯率"] = rate });

    /// <summary>下拉欄位（標籤 field）中標籤是 label 的選項值（opt_＜Id＞）。</summary>
    protected async Task<string> Opt(string module, string field, string label)
    {
        var m = await JsonOf(await Admin.GetAsync($"{Base}/modules/{module}"));
        var f = m.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(x => x.GetProperty("label").GetProperty("zh-TW").GetString() == field);
        return f.GetProperty("options").EnumerateArray().Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == label).GetProperty("value").GetString()!;
    }

    protected async Task<HttpResponseMessage> TryStatus(long id, string module, string label) =>
        await TryUpdate(id, module, new() { ["狀態"] = await Opt(module, "狀態", label) });

    protected async Task Status(long id, string module, string label)
    {
        var res = await TryStatus(id, module, label);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    /// <summary>報價單核准後整張轉訂單，回訂單 Id。</summary>
    protected async Task<long> ConvertQuoteToOrder(long quote)
    {
        await Status(quote, Quote, "待核准");
        await Status(quote, Quote, "已核准");
        var lines = (await Read(quote)).GetProperty("details").GetProperty(QuoteLine).EnumerateArray().ToList();
        var res = await Admin.PostAsJsonAsync($"{Base}/records/{quote}/conversions/sales-quote-to-order/convert",
            new { lines = lines.Select(l => new { sourceLineId = l.GetProperty("id").GetInt64(), quantity = 1 }).ToArray() });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    protected static string Day(int offset) => DateTime.Today.AddDays(offset).ToString("yyyy-MM-dd");
}
