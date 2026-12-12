using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;

namespace DynamicModules.WebAPITests.Dynamic;

internal static class ApiTestKit
{
    public const string Base = "/api/v3/dynamic";

    /// <summary>GET /apps/{key}/export/warnings：匯出的完整警告（下載回應的標頭只有筆數，#128）。</summary>
    public static async Task<List<string>> ExportWarningsAsync(HttpClient client, string appKey, string? locale = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, $"{Base}/apps/{appKey}/export/warnings");
        if (locale is not null) req.Headers.Add("X-Locale", locale);
        var res = await client.SendAsync(req);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("warnings").EnumerateArray().Select(w => w.GetString()!).ToList();
    }

    public static string NewKey() => "m-" + Guid.NewGuid().ToString("N")[..10];

    public static async Task<JsonElement> JsonOf(HttpResponseMessage res) =>
        (await res.Content.ReadFromJsonAsync<JsonElement>());

    /// <summary>
    /// 偶發失敗用的診斷（票 #123、#187）：後端 Error 以上的 log（含例外與堆疊）。500 的 body 只有通用訊息，原因要看這裡。
    /// </summary>
    public static string ServerErrors(TestApp app) => "後端錯誤 log：\n" + string.Join("\n---\n",
        app.Logs.Records.Where(l => l.Level >= LogLevel.Error).Select(l => $"{l.Category}: {l.Message}\n{l.Exception}"));

    /// <summary>
    /// 先確認是 200 才解析：失敗訊息帶網址、狀態碼、body、已過秒數與後端錯誤。直接 <see cref="JsonOf"/> 取屬性時，
    /// 錯誤回應只會變成看不出原因的 KeyNotFoundException（票 #187）。
    /// </summary>
    public static async Task<JsonElement> GetOkAsync(TestApp app, HttpClient client, string url)
    {
        var clock = Stopwatch.StartNew();
        var res = await client.GetAsync(url);
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.OK, "{0}",
            $"GET {url} 花了 {clock.Elapsed.TotalSeconds:F1} 秒，body：{body}\n{(res.IsSuccessStatusCode ? "" : ServerErrors(app))}");
        return JsonSerializer.Deserialize<JsonElement>(body);
    }

    public static async Task<string> CreateModule(HttpClient c, string? key = null)
    {
        key ??= NewKey();
        var res = await c.PostAsJsonAsync($"{Base}/modules",
            new { key, name = new Dictionary<string, string> { ["zh-TW"] = "測試模組" } });
        res.EnsureSuccessStatusCode();
        return key;
    }

    /// <summary>回傳新欄位的 id 與 key；區塊用模組建立時的預設區塊。</summary>
    public static async Task<(long Id, string Key, long BlockId)> AddField(
        HttpClient c, string moduleKey, string type, object? config = null)
    {
        var module = await JsonOf(await c.GetAsync($"{Base}/modules/{moduleKey}"));
        var blockId = module.GetProperty("blocks")[0].GetProperty("id").GetInt64();
        var res = await c.PostAsJsonAsync($"{Base}/modules/{moduleKey}/fields", new
        {
            blockId,
            type,
            label = new Dictionary<string, string> { ["zh-TW"] = "欄位" },
            config = config ?? new { }
        });
        if (!res.IsSuccessStatusCode)   // 帶回應內容，偶發的 5xx 才查得到原因
            throw new HttpRequestException($"AddField {type} 失敗 {(int)res.StatusCode}：{await res.Content.ReadAsStringAsync()}");
        var f = await JsonOf(res);
        return (f.GetProperty("id").GetInt64(), f.GetProperty("key").GetString()!, blockId);
    }

    /// <summary>新模組預設的必填標題欄位 key。</summary>
    public static async Task<string> TitleKey(HttpClient c, string moduleKey)
    {
        var res = await c.GetAsync($"{Base}/modules/{moduleKey}");
        if (!res.IsSuccessStatusCode)   // 同 AddField：帶回應內容，偶發失敗才查得到原因（ConversionApiTests flaky）
            throw new HttpRequestException($"TitleKey {moduleKey} 失敗 {(int)res.StatusCode}：{await res.Content.ReadAsStringAsync()}");
        var m = await JsonOf(res);
        if (!m.TryGetProperty("titleFieldId", out var id) || id.ValueKind != JsonValueKind.Number)
            throw new InvalidOperationException($"TitleKey {moduleKey}：回應沒有 titleFieldId：{m.GetRawText()[..Math.Min(500, m.GetRawText().Length)]}");
        return "f_" + id.GetInt64();
    }

    public static async Task Activate(HttpClient c, string moduleKey) =>
        (await c.PostAsync($"{Base}/modules/{moduleKey}/activate", null)).EnsureSuccessStatusCode();

    /// <summary>
    /// 在內建共用主檔往來對象（模組鍵 master-partner）建一筆記錄，回傳 id。角色用畫面上的名稱（客戶、供應商、客戶與供應商）；
    /// 內建 MES、進銷存、CRM 的單據都用它當客戶或供應商。
    /// </summary>
    public static async Task<long> PartnerAsync(HttpClient c, string name, string role = "客戶", string? owner = null)
    {
        var module = await JsonOf(await c.GetAsync($"{Base}/modules/{BuiltInMasterTests.Partner}"));
        var fields = module.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray()).ToList();
        JsonElement Field(string label) => fields.Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == label);
        var roleValue = Field("角色").GetProperty("options").EnumerateArray()
            .Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == role).GetProperty("value").GetString()!;
        var values = new Dictionary<string, object> { [Field("名稱").GetProperty("key").GetString()!] = name, [Field("角色").GetProperty("key").GetString()!] = roleValue };
        // hr1b（HRM 設計 §8）：銷售單據的資料範圍看客戶的負責人，要業務、主管看得到單就得給客戶負責人
        // 沒指定時預設 sales01（客戶才有負責業務；模組沒有負責人欄位就略過；沒種子人員的測試傳空字串表示不指定）
        owner ??= role.Contains("客戶") ? "sales01" : null;
        if (!string.IsNullOrEmpty(owner) && fields.Any(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == "負責人"))
            values[Field("負責人").GetProperty("key").GetString()!] = owner;
        var res = await c.PostAsJsonAsync($"{Base}/modules/{BuiltInMasterTests.Partner}/records", new { values });
        if (!res.IsSuccessStatusCode)
            throw new HttpRequestException($"建立往來對象失敗 {(int)res.StatusCode}：{await res.Content.ReadAsStringAsync()}");
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    /// <summary>內建共用主檔品項的模組鍵（品項與款式，pb0）。</summary>
    public const string ItemModule = "master-item", StyleModule = "master-item-style";

    /// <summary>模組欄位的 zh-TW 標籤 → 欄位鍵（f_&lt;Id&gt;）。</summary>
    public static async Task<Dictionary<string, string>> FieldsByLabel(HttpClient c, string moduleKey)
    {
        var module = await JsonOf(await c.GetAsync($"{Base}/modules/{moduleKey}"));
        return module.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .ToDictionary(f => f.GetProperty("label").GetProperty("zh-TW").GetString()!, f => f.GetProperty("key").GetString()!);
    }

    /// <summary>單位主檔裡代碼是 code 的那一筆（品項主檔開啟時出廠帶入）。</summary>
    public static async Task<long> UnitIdAsync(HttpClient c, string code = "EA")
    {
        var key = (await FieldsByLabel(c, "master-unit"))["代碼"];
        var page = await JsonOf(await c.GetAsync($"{Base}/modules/master-unit/records/paged?currentPage=1&pagesSize=100"));
        return page.GetProperty("items").EnumerateArray()
            .Single(r => r.GetProperty("values").GetProperty(key).GetString() == code).GetProperty("id").GetInt64();
    }

    /// <summary>
    /// 在內建共用主檔品項建一筆記錄，回傳 id。品號沒給就產一個；品項類型用畫面上的名稱（實物、服務）。
    /// 內建 CRM、進銷存、MES 的單據都選這裡的品項。
    /// </summary>
    public static async Task<long> ItemAsync(HttpClient c, string name, string? no = null, decimal? price = null, decimal? cost = null,
        string? unit = null, string type = "實物", long? style = null, string? supply = null)
    {
        var module = await JsonOf(await c.GetAsync($"{Base}/modules/{ItemModule}"));
        var fields = module.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray()).ToList();
        JsonElement Field(string label) => fields.Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == label);
        string Key(string label) => Field(label).GetProperty("key").GetString()!;
        var values = new Dictionary<string, object>
        {
            [Key("品號")] = no ?? "T-" + Guid.NewGuid().ToString("N")[..8], [Key("名稱")] = name,
            [Key("品項類型")] = Field("品項類型").GetProperty("options").EnumerateArray()
                .Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == type).GetProperty("value").GetString()!
        };
        if (price is { } p) values[Key("參考售價（每預設銷售單位）")] = p;
        if (cost is { } k) values[Key("進價（每預設採購單位）")] = k;
        // 庫存單位必填（品項 2.0.0）：單位文字對得到出廠單位就用它，其餘用「個」
        values[Key("庫存單位")] = await UnitIdAsync(c, unit switch { "kg" => "KG", "L" => "L", "pack" => "PK", "式" => "LOT", "pcs" => "PC", _ => "EA" });
        if (style is { } s) values[Key("所屬款式")] = s;
        // 供應方式（自製／外購）：生產開著時，實物品項沒填會讓含它的訂單確認被擋（s2e §4.10）
        if (supply is not null)
            values[Key("供應方式")] = Field("供應方式").GetProperty("options").EnumerateArray()
                .Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == supply).GetProperty("value").GetString()!;
        var res = await c.PostAsJsonAsync($"{Base}/modules/{ItemModule}/records", new { values });
        if (!res.IsSuccessStatusCode)
            throw new HttpRequestException($"建立品項失敗 {(int)res.StatusCode}：{await res.Content.ReadAsStringAsync()}");
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    /// <summary>在生產的工序主檔（prod-process）建一筆工序，回傳 id；代碼自動產生。</summary>
    public static async Task<long> ProcessAsync(HttpClient c, string name = "備料")
    {
        var f = await FieldsByLabel(c, "prod-process");
        var res = await c.PostAsJsonAsync($"{Base}/modules/prod-process/records", new
        {
            values = new Dictionary<string, object> { [f["代碼"]] = "P-" + Guid.NewGuid().ToString("N")[..8], [f["名稱"]] = name }
        });
        if (!res.IsSuccessStatusCode)
            throw new HttpRequestException($"建立工序失敗 {(int)res.StatusCode}：{await res.Content.ReadAsStringAsync()}");
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }
}
