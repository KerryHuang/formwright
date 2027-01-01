using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 內建積木包「會計」（apps/accounting.app.json，s3c2）的測試工具：開啟、欄位代號對照、科目與銀行帳戶、手動傳票、傳票與銀行收支、報表。
/// 欄位一律以 zh-TW 標籤找鍵，選項以 zh-TW 標籤找值；不依賴資料庫 Id。
/// </summary>
internal sealed class AccountingRig
{
    public const string Apps = Base + "/apps";

    /// <summary>示範人員分別放進會計人員、出納、會計主管、會計查詢四個群組。</summary>
    public const string Clerk = "buyer01", Cashier = "keeper01", Manager = "ops01", Viewer = "planner01";

    private readonly Dictionary<string, Dictionary<string, string>> _fields = new();
    private readonly Dictionary<string, JsonElement> _schemas = new();

    public HttpClient Admin { get; }

    public JsonElement App { get; }

    private AccountingRig(HttpClient admin, JsonElement app)
    {
        Admin = admin;
        App = app;
    }

    public static object GroupMap => new
    {
        groupMap = new Dictionary<string, object>
        {
            ["clerk"] = new { mode = "create" }, ["cashier"] = new { mode = "create" },
            ["manager"] = new { mode = "create" }, ["viewer"] = new { mode = "create" }
        }
    };

    public static async Task<AccountingRig> OpenAsync(HttpClient admin, bool assignMembers = true)
    {
        // 開啟加放人員當一步做快照（#603）：開會計是這些類別最貴的一步
        var json = await AppSnapshots.StepAsync(admin, "AccountingRig " + JsonSerializer.Serialize(new { assignMembers }), async client =>
        {
            var opened = await client.PostAsJsonAsync($"{Apps}/packages/accounting/open", GroupMap);
            var text = await opened.Content.ReadAsStringAsync();
            opened.StatusCode.Should().Be(HttpStatusCode.Created, text);
            if (assignMembers)
            {
                await AssignAsync(client, "會計人員", Clerk);
                await AssignAsync(client, "出納", Cashier);
                await AssignAsync(client, "會計主管", Manager);
                await AssignAsync(client, "會計查詢", Viewer);
            }
            return [text];
        });
        return new AccountingRig(admin, json[0]);
    }

    /// <summary>已開啟（例：剛升級完）的會計：重新讀應用程式，模組清單以現況為準。</summary>
    public static async Task<AccountingRig> AttachAsync(HttpClient admin) =>
        new(admin, await JsonOf(await admin.GetAsync($"{Apps}/accounting")));

    private static async Task AssignAsync(HttpClient admin, string groupName, string userId)
    {
        var groups = await JsonOf(await admin.GetAsync($"{Base}/admin/groups"));
        var group = groups.EnumerateArray().Single(g => g.GetProperty("nameI18n").GetProperty("zh-TW").GetString() == groupName);
        var put = await admin.PutAsJsonAsync($"{Base}/admin/groups/{group.GetProperty("id").GetInt64()}/members", new { userIds = new[] { userId } });
        put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
    }

    public string Key(string code) => App.GetProperty("modules").EnumerateArray()
        .Single(m => m.GetProperty("code").GetString() == code).GetProperty("key").GetString()!;

    private async Task<JsonElement> SchemaAsync(string code)
    {
        if (_schemas.TryGetValue(code, out var s)) return s;
        return _schemas[code] = await JsonOf(await Admin.GetAsync($"{Base}/modules/{Key(code)}"));
    }

    private static IEnumerable<JsonElement> FieldsOf(JsonElement module) =>
        module.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray());

    /// <summary>zh-TW 標籤 → 欄位鍵（f_&lt;Id&gt;）。</summary>
    public async Task<Dictionary<string, string>> F(string code)
    {
        if (_fields.TryGetValue(code, out var f)) return f;
        return _fields[code] = FieldsOf(await SchemaAsync(code))
            .ToDictionary(x => x.GetProperty("label").GetProperty("zh-TW").GetString()!, x => x.GetProperty("key").GetString()!);
    }

    /// <summary>下拉欄位某選項（zh-TW 標籤）的值。</summary>
    public async Task<string> Opt(string code, string fieldLabel, string optionLabel) =>
        FieldsOf(await SchemaAsync(code)).Single(x => x.GetProperty("label").GetProperty("zh-TW").GetString() == fieldLabel)
            .GetProperty("options").EnumerateArray()
            .Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == optionLabel).GetProperty("value").GetString()!;

    public static long Id(JsonElement record) => record.GetProperty("id").GetInt64();

    public static decimal? Num(JsonElement record, string key) =>
        record.GetProperty("values").TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : null;

    public static string? Str(JsonElement record, string key) =>
        record.GetProperty("values").TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public async Task<JsonElement> GetAsync(long id, HttpClient? as_ = null)
    {
        var res = await (as_ ?? Admin).GetAsync($"{Base}/records/{id}");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    /// <summary>某模組的全部記錄（最多 500 筆）。</summary>
    public async Task<List<JsonElement>> ListAsync(string code, HttpClient? as_ = null)
    {
        var res = await (as_ ?? Admin).GetAsync($"{Base}/modules/{Key(code)}/records/paged?currentPage=1&pagesSize=500");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("items").EnumerateArray().OrderBy(Id).ToList();
    }

    // ---- 主檔 ----

    /// <summary>出廠科目（或自建科目）依代號找 Id。</summary>
    public async Task<long> AccountAsync(string code)
    {
        var key = (await F("account"))["科目代號"];
        return Id((await ListAsync("account")).Single(r => Str(r, key) == code));
    }

    public async Task<long> NewAccountAsync(string code, string name, string category, bool isBank = false, bool postable = true, bool active = true)
    {
        var f = await F("account");
        var res = await Admin.PostAsJsonAsync($"{Base}/modules/{Key("account")}/records", new
        {
            values = new Dictionary<string, object>
            {
                [f["科目代號"]] = code, [f["科目名稱"]] = name, [f["科目分類"]] = await Opt("account", "科目分類", category),
                [f["銀行或現金科目"]] = isBank, [f["可入帳"]] = postable, [f["啟用"]] = active
            }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return Id(await JsonOf(res));
    }

    public async Task<long> CurrencyAsync(string code = "TWD")
    {
        var f = await FieldsByLabel(Admin, "master-currency");
        var page = await JsonOf(await Admin.GetAsync($"{Base}/modules/master-currency/records/paged?currentPage=1&pagesSize=100"));
        return page.GetProperty("items").EnumerateArray().Single(r => r.GetProperty("values").GetProperty(f["代碼"]).GetString() == code).GetProperty("id").GetInt64();
    }

    public async Task<HttpResponseMessage> PostBankAsync(string name, long account, string kind = "銀行", string currency = "TWD")
    {
        var f = await F("bank");
        return await Admin.PostAsJsonAsync($"{Base}/modules/{Key("bank")}/records", new
        {
            values = new Dictionary<string, object>
            {
                [f["帳戶名稱"]] = name, [f["種類"]] = await Opt("bank", "種類", kind), [f["幣別"]] = await CurrencyAsync(currency), [f["科目"]] = account
            }
        });
    }

    public async Task<long> BankAsync(string name, long account, string kind = "銀行")
    {
        var res = await PostBankAsync(name, account, kind);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return Id(await JsonOf(res));
    }

    // ---- 手動傳票 ----

    public sealed record Line(long Account, decimal Debit, decimal Credit, long? Partner = null, long? Bank = null, string? Text = null);

    public async Task<HttpResponseMessage> PostJournalAsync(HttpClient c, string date, string kind, params Line[] lines)
    {
        var h = await F("journal");
        var l = await F("journal-line");
        var rows = new List<object>();
        foreach (var x in lines)
        {
            var v = new Dictionary<string, object> { [l["科目"]] = x.Account, [l["借方"]] = x.Debit, [l["貸方"]] = x.Credit };
            if (x.Partner is { } p) v[l["往來對象"]] = p;
            if (x.Bank is { } b) v[l["銀行帳戶"]] = b;
            if (x.Text is { } t) v[l["摘要"]] = t;
            rows.Add(new { values = v });
        }
        return await c.PostAsJsonAsync($"{Base}/modules/{Key("journal")}/records", new
        {
            values = new Dictionary<string, object>
            {
                [h["入帳日期"]] = date, [h["傳票類別"]] = await Opt("journal", "傳票類別", kind), [h["摘要"]] = $"{kind} {date}"
            },
            details = new Dictionary<string, object[]> { [Key("journal-line")] = [.. rows] }
        });
    }

    public async Task<JsonElement> JournalAsync(HttpClient c, string date, string kind, params Line[] lines)
    {
        var res = await PostJournalAsync(c, date, kind, lines);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return await GetAsync(Id(await JsonOf(res)));
    }

    /// <summary>改狀態（只送狀態欄位）；回傳原始回應。</summary>
    public async Task<HttpResponseMessage> TransitionAsync(HttpClient c, JsonElement record, string code, string optionLabel)
    {
        var f = await F(code);
        var current = await GetAsync(Id(record));
        return await c.PutAsJsonAsync($"{Base}/records/{Id(record)}", new
        {
            values = new Dictionary<string, object> { [f["狀態"]] = await Opt(code, "狀態", optionLabel) },
            rowVersion = current.GetProperty("rowVersion").GetString()
        });
    }

    /// <summary>建一張手動傳票並過帳，回傳產生的傳票（含分錄）。</summary>
    public async Task<JsonElement> PostedVoucherAsync(HttpClient c, string date, string kind, params Line[] lines)
    {
        var before = (await ListAsync("voucher")).Select(Id).ToHashSet();
        var journal = await JournalAsync(c, date, kind, lines);
        var posted = await TransitionAsync(c, journal, "journal", "已過帳");
        posted.StatusCode.Should().Be(HttpStatusCode.OK, await posted.Content.ReadAsStringAsync());
        return await GetAsync(Id((await ListAsync("voucher")).Single(v => !before.Contains(Id(v)))));
    }

    public List<JsonElement> VoucherLines(JsonElement voucher) =>
        voucher.GetProperty("details").GetProperty(Key("voucher-line")).EnumerateArray().OrderBy(Id).ToList();

    // ---- 報表 ----

    public async Task<long> ReportIdAsync(string name, HttpClient? as_ = null) =>
        (await JsonOf(await (as_ ?? Admin).GetAsync($"{Base}/reports"))).EnumerateArray()
        .Single(r => r.GetProperty("name").GetProperty("zh-TW").GetString() == name).GetProperty("id").GetInt64();

    public async Task<JsonElement> RunAsync(string name, string range = "thisMonth", HttpClient? as_ = null)
    {
        var res = await (as_ ?? Admin).PostAsJsonAsync($"{Base}/reports/{await ReportIdAsync(name, as_)}/run", new { range = new { kind = range, n = (int?)null } });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }
}
