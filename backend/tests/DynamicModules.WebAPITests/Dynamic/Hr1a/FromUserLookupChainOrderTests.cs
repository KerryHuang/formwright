using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic.Hr1a;

/// <summary>
/// fromUser 帶出部門後補跑查表的契約（HRM 設計 §7.4 第 17 條）：結果要和「使用者在原始請求裡直接填了這個部門」一模一樣。
/// 每個案例都送兩次：(a) 省略部門、由 fromUser 帶出；(b) 請求直接填同一個部門。兩者存檔（或試算）後所有查表欄位相同。
/// 查表欄位彼此相依（級距 → 費率）且下游排在上游之前時，查表只依欄位順序跑一趟、不依相依排序，下游讀到的是上游這次求值前的值——
/// 這是平台既有限制（#502），使用者自己填部門也一樣；本類別只斷言 (a) 與 (b) 相同，不斷言修好 #502 之後才會成立的值。
/// </summary>
public sealed class FromUserLookupChainOrderTests : IDisposable
{
    private const string Apps = Base + "/apps", AppId = "t07d-chain";
    private const string Tier = "t07d-tier", TierByDept = "t07d-tierd", Rate = "t07d-rate", RateByTier = "t07d-ratet";
    private const string Chained = "t07d-chained", ChainedByDept = "t07d-chainedd", ChainedRateByTier = "t07d-chainedr", TierThenRate = "t07d-chainedf";
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;
    private long _a, _b;

    public FromUserLookupChainOrderTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private const string Package = """
        {
          "format": "formwright-app", "formatVersion": 28,
          "manifest": {
            "id": "t07d-chain", "kind": "template", "version": "1.0.0", "name": { "zh-TW": "相依查表排序" },
            "requires": { "apps": [], "entities": ["department"], "masters": [] }
          },
          "groups": [],
          "modules": [
            { "code": "tier", "key": "t07d-tier", "name": { "zh-TW": "級距" }, "kind": "standalone", "titleField": "title",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [
                { "code": "title", "type": "text", "label": { "zh-TW": "標題" }, "config": { "required": true } },
                { "code": "item", "type": "text", "label": { "zh-TW": "品項" }, "config": {} },
                { "code": "tier", "type": "text", "label": { "zh-TW": "級距" }, "config": {} }
              ] } ], "permissions": [] },
            { "code": "tierd", "key": "t07d-tierd", "name": { "zh-TW": "部門級距" }, "kind": "standalone", "titleField": "title",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [
                { "code": "title", "type": "text", "label": { "zh-TW": "標題" }, "config": { "required": true } },
                { "code": "dept", "type": "reference", "label": { "zh-TW": "部門" }, "config": { "refTarget": { "kind": "entity", "key": "department" } } },
                { "code": "item", "type": "text", "label": { "zh-TW": "品項" }, "config": {} },
                { "code": "tier", "type": "text", "label": { "zh-TW": "級距" }, "config": {} }
              ] } ], "permissions": [] },
            { "code": "rate", "key": "t07d-rate", "name": { "zh-TW": "費率" }, "kind": "standalone", "titleField": "title",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [
                { "code": "title", "type": "text", "label": { "zh-TW": "標題" }, "config": { "required": true } },
                { "code": "dept", "type": "reference", "label": { "zh-TW": "部門" }, "config": { "refTarget": { "kind": "entity", "key": "department" } } },
                { "code": "tier", "type": "text", "label": { "zh-TW": "級距" }, "config": {} },
                { "code": "amount", "type": "decimal", "label": { "zh-TW": "數值" }, "config": {} }
              ] } ], "permissions": [] },
            { "code": "ratet", "key": "t07d-ratet", "name": { "zh-TW": "級距費率" }, "kind": "standalone", "titleField": "title",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [
                { "code": "title", "type": "text", "label": { "zh-TW": "標題" }, "config": { "required": true } },
                { "code": "tier", "type": "text", "label": { "zh-TW": "級距" }, "config": {} },
                { "code": "amount", "type": "decimal", "label": { "zh-TW": "數值" }, "config": {} }
              ] } ], "permissions": [] },
            { "code": "chained", "key": "t07d-chained", "name": { "zh-TW": "依級距取費率" }, "kind": "standalone", "titleField": "title",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [
                { "code": "title", "type": "text", "label": { "zh-TW": "標題" }, "config": { "required": true } },
                { "code": "who", "type": "user", "label": { "zh-TW": "人員" }, "config": {} },
                { "code": "dept", "type": "reference", "label": { "zh-TW": "部門" },
                  "config": { "refTarget": { "kind": "entity", "key": "department" }, "fromUser": { "field": "who", "mode": "follow" } } },
                { "code": "item", "type": "text", "label": { "zh-TW": "品項" }, "config": {} },
                { "code": "rate", "type": "decimal", "label": { "zh-TW": "費率" },
                  "config": { "lookup": { "module": "rate",
                    "match": [ { "field": "rate.dept", "eq": "dept" }, { "field": "rate.tier", "eq": "tier" } ], "value": "rate.amount" } } },
                { "code": "tier", "type": "text", "label": { "zh-TW": "級距" },
                  "config": { "lookup": { "module": "tier", "match": [ { "field": "tier.item", "eq": "item" } ], "value": "tier.tier" } } }
              ] } ], "permissions": [] },
            { "code": "chainedd", "key": "t07d-chainedd", "name": { "zh-TW": "依部門級距取費率" }, "kind": "standalone", "titleField": "title",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [
                { "code": "title", "type": "text", "label": { "zh-TW": "標題" }, "config": { "required": true } },
                { "code": "who", "type": "user", "label": { "zh-TW": "人員" }, "config": {} },
                { "code": "dept", "type": "reference", "label": { "zh-TW": "部門" },
                  "config": { "refTarget": { "kind": "entity", "key": "department" }, "fromUser": { "field": "who", "mode": "follow" } } },
                { "code": "item", "type": "text", "label": { "zh-TW": "品項" }, "config": {} },
                { "code": "rate", "type": "decimal", "label": { "zh-TW": "費率" },
                  "config": { "lookup": { "module": "rate",
                    "match": [ { "field": "rate.dept", "eq": "dept" }, { "field": "rate.tier", "eq": "tier" } ], "value": "rate.amount" } } },
                { "code": "tier", "type": "text", "label": { "zh-TW": "級距" },
                  "config": { "lookup": { "module": "tierd",
                    "match": [ { "field": "tierd.dept", "eq": "dept" }, { "field": "tierd.item", "eq": "item" } ], "value": "tierd.tier" } } }
              ] } ], "permissions": [] },
            { "code": "chainedr", "key": "t07d-chainedr", "name": { "zh-TW": "部門級距取級距費率" }, "kind": "standalone", "titleField": "title",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [
                { "code": "title", "type": "text", "label": { "zh-TW": "標題" }, "config": { "required": true } },
                { "code": "who", "type": "user", "label": { "zh-TW": "人員" }, "config": {} },
                { "code": "dept", "type": "reference", "label": { "zh-TW": "部門" },
                  "config": { "refTarget": { "kind": "entity", "key": "department" }, "fromUser": { "field": "who", "mode": "follow" } } },
                { "code": "item", "type": "text", "label": { "zh-TW": "品項" }, "config": {} },
                { "code": "rate", "type": "decimal", "label": { "zh-TW": "費率" },
                  "config": { "lookup": { "module": "ratet", "match": [ { "field": "ratet.tier", "eq": "tier" } ], "value": "ratet.amount" } } },
                { "code": "tier", "type": "text", "label": { "zh-TW": "級距" },
                  "config": { "lookup": { "module": "tierd",
                    "match": [ { "field": "tierd.dept", "eq": "dept" }, { "field": "tierd.item", "eq": "item" } ], "value": "tierd.tier" } } }
              ] } ], "permissions": [] },
            { "code": "chainedf", "key": "t07d-chainedf", "name": { "zh-TW": "先級距後費率" }, "kind": "standalone", "titleField": "title",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [
                { "code": "title", "type": "text", "label": { "zh-TW": "標題" }, "config": { "required": true } },
                { "code": "who", "type": "user", "label": { "zh-TW": "人員" }, "config": {} },
                { "code": "dept", "type": "reference", "label": { "zh-TW": "部門" },
                  "config": { "refTarget": { "kind": "entity", "key": "department" }, "fromUser": { "field": "who", "mode": "follow" } } },
                { "code": "item", "type": "text", "label": { "zh-TW": "品項" }, "config": {} },
                { "code": "tier", "type": "text", "label": { "zh-TW": "級距" },
                  "config": { "lookup": { "module": "tierd",
                    "match": [ { "field": "tierd.dept", "eq": "dept" }, { "field": "tierd.item", "eq": "item" } ], "value": "tierd.tier" } } },
                { "code": "rate", "type": "decimal", "label": { "zh-TW": "費率" },
                  "config": { "lookup": { "module": "ratet", "match": [ { "field": "ratet.tier", "eq": "tier" } ], "value": "ratet.amount" } } }
              ] } ], "permissions": [] }
          ]
        }
        """;

    private static async Task Expect(HttpResponseMessage res, HttpStatusCode status) =>
        res.StatusCode.Should().Be(status, await res.Content.ReadAsStringAsync());

    private async Task<long> DeptAsync(string code)
    {
        var res = await _admin.PostAsJsonAsync($"{Base}/departments", new
        {
            code, name = new Dictionary<string, string> { ["zh-TW"] = code }, parentId = (long?)null, managerUserId = (string?)null, sortOrder = 0, active = true,
        });
        await Expect(res, HttpStatusCode.Created);
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    private async Task MoveAsync(string user, long dept) =>
        await Expect(await _admin.PutAsJsonAsync($"{Base}/admin/users/{user}/department", new { departmentId = dept }), HttpStatusCode.OK);

    private async Task<JsonElement> CreateAsync(string module, Dictionary<string, object> values)
    {
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{module}/records", new { values });
        await Expect(res, HttpStatusCode.Created);
        return await JsonOf(await _admin.GetAsync($"{Base}/records/{(await JsonOf(res)).GetProperty("id").GetInt64()}"));
    }

    private async Task<JsonElement> UpdateAsync(JsonElement record, Dictionary<string, object> values)
    {
        var res = await _admin.PutAsJsonAsync($"{Base}/records/{record.GetProperty("id").GetInt64()}", new
        {
            values, rowVersion = record.GetProperty("rowVersion").GetString(),
        });
        await Expect(res, HttpStatusCode.OK);
        return (await JsonOf(res)).GetProperty("values");
    }

    private async Task<JsonElement> PreviewAsync(string module, Dictionary<string, object> values, JsonElement? previous = null)
    {
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{module}/rows/preview", new { values, previous });
        await Expect(res, HttpStatusCode.OK);
        return (await JsonOf(res)).GetProperty("patch");
    }

    private const string Missing = "（沒有這個鍵）", Null = "（null）";

    /// <summary>欄位值的比較形式：數字照數值、其餘照文字；沒有這個鍵與 null 分開（試算 patch 裡 null 是清空、沒有鍵是保留）。</summary>
    private static string ValueOf(JsonElement values, string key) =>
        !values.TryGetProperty(key, out var v) ? Missing
        : v.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? Null
        : v.ValueKind == JsonValueKind.Number ? v.GetDecimal().ToString(CultureInfo.InvariantCulture) : v.ToString();

    /// <summary>試算的 patch 套到保存值上：有鍵就取 patch 的值（null 即清空），沒有鍵保留保存值。</summary>
    private static string Applied(JsonElement previous, JsonElement patch, string key) =>
        patch.TryGetProperty(key, out _) ? ValueOf(patch, key) : ValueOf(previous, key);

    /// <summary>(a) fromUser 帶出與 (b) 直接填部門，兩邊的查表欄位（費率、級距）相同。</summary>
    private static void SameLookups(JsonElement byFromUser, JsonElement byTyped, Dictionary<string, string> k)
    {
        foreach (var label in new[] { "費率", "級距" })
            ValueOf(byFromUser, k[label]).Should().Be(ValueOf(byTyped, k[label]), $"「{label}」由 fromUser 帶出部門要和直接填部門的結果一樣");
    }

    private static Dictionary<string, object> With(Dictionary<string, object> values, string key, object value) =>
        new(values) { [key] = value };

    /// <summary>
    /// 部門 A：sales01；部門 B：sales02。級距：舊→1、X→2。部門級距：A＋X→2、B＋X→1、A＋舊→1。
    /// 費率：A1 100、A2 200、B1 150、B2 300。級距費率：1→100、2→200。
    /// </summary>
    private async Task SetupAsync()
    {
        _a = await DeptAsync("t07d-a");
        _b = await DeptAsync("t07d-b");
        await MoveAsync("sales01", _a);
        await MoveAsync("sales02", _b);
        var imported = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(Package, Encoding.UTF8, "application/json"));
        await Expect(imported, HttpStatusCode.Created);
        await Expect(await _admin.PostAsJsonAsync($"{Apps}/packages/{AppId}/open", new { groupMap = new Dictionary<string, object>() }), HttpStatusCode.Created);
        var tier = await FieldsByLabel(_admin, Tier);
        foreach (var (item, level) in new[] { ("舊", "1"), ("X", "2") })
            await CreateAsync(Tier, new() { [tier["標題"]] = item, [tier["品項"]] = item, [tier["級距"]] = level });
        var tierd = await FieldsByLabel(_admin, TierByDept);
        foreach (var (dept, item, level) in new[] { (_a, "X", "2"), (_b, "X", "1"), (_a, "舊", "1") })
            await CreateAsync(TierByDept, new() { [tierd["標題"]] = $"{dept}-{item}", [tierd["部門"]] = dept.ToString(), [tierd["品項"]] = item, [tierd["級距"]] = level });
        var rate = await FieldsByLabel(_admin, Rate);
        foreach (var (dept, level, amount) in new[] { (_a, "1", 100m), (_a, "2", 200m), (_b, "1", 150m), (_b, "2", 300m) })
            await CreateAsync(Rate, new() { [rate["標題"]] = $"{dept}-{level}", [rate["部門"]] = dept.ToString(), [rate["級距"]] = level, [rate["數值"]] = amount });
        var ratet = await FieldsByLabel(_admin, RateByTier);
        foreach (var (level, amount) in new[] { ("1", 100m), ("2", 200m) })
            await CreateAsync(RateByTier, new() { [ratet["標題"]] = level, [ratet["級距"]] = level, [ratet["數值"]] = amount });
    }

    [Fact]
    public async Task Create_RateBeforeTier_SameAsTypedDepartment()
    {
        await SetupAsync();
        var k = await FieldsByLabel(_admin, Chained);
        var request = new Dictionary<string, object> { [k["標題"]] = "新單", [k["人員"]] = "sales02", [k["品項"]] = "X" };
        var byFromUser = (await CreateAsync(Chained, request)).GetProperty("values");
        var byTyped = (await CreateAsync(Chained, With(request, k["部門"], _b.ToString()))).GetProperty("values");
        SameLookups(byFromUser, byTyped, k);
        byFromUser.GetProperty(k["級距"]).GetString().Should().Be("2");

        // 手填費率 999：(a)(b) 一樣保留手填值，新增與試算都比
        var typed = With(request, k["費率"], 999);
        var typedByFromUser = (await CreateAsync(Chained, typed)).GetProperty("values");
        var typedByTyped = (await CreateAsync(Chained, With(typed, k["部門"], _b.ToString()))).GetProperty("values");
        SameLookups(typedByFromUser, typedByTyped, k);
        ValueOf(typedByFromUser, k["費率"]).Should().Be("999", "真正手填的值照樣保留");
        SameLookups(await PreviewAsync(Chained, typed), await PreviewAsync(Chained, With(typed, k["部門"], _b.ToString())), k);
    }

    [Fact]
    public async Task Update_RateBeforeTier_SameAsTypedDepartment()
    {
        await SetupAsync();
        var k = await FieldsByLabel(_admin, Chained);
        var start = new Dictionary<string, object> { [k["標題"]] = "單", [k["人員"]] = "sales01", [k["品項"]] = "舊" };
        var first = await CreateAsync(Chained, start);
        var second = await CreateAsync(Chained, start);

        // 同時改人員與品項：(a) 省略部門，(b) 直接填部門 B
        var change = new Dictionary<string, object> { [k["人員"]] = "sales02", [k["品項"]] = "X" };
        var byFromUser = await UpdateAsync(first, change);
        var byTyped = await UpdateAsync(second, With(change, k["部門"], _b.ToString()));
        SameLookups(byFromUser, byTyped, k);
        byFromUser.GetProperty(k["部門"]).ToString().Should().Be(_b.ToString());
        byFromUser.GetProperty(k["級距"]).GetString().Should().Be("2");
    }

    [Fact]
    public async Task Preview_RateBeforeTier_SameAsTypedDepartment()
    {
        await SetupAsync();
        var k = await FieldsByLabel(_admin, Chained);
        var request = new Dictionary<string, object> { [k["人員"]] = "sales02", [k["品項"]] = "X" };
        SameLookups(await PreviewAsync(Chained, request), await PreviewAsync(Chained, With(request, k["部門"], _b.ToString())), k);
    }

    [Fact]
    public async Task TierAlsoDependsOnDepartment_SameAsTypedDepartment()
    {
        await SetupAsync();
        var k = await FieldsByLabel(_admin, ChainedByDept);
        var start = new Dictionary<string, object> { [k["標題"]] = "單", [k["人員"]] = "sales01", [k["品項"]] = "X" };
        var first = await CreateAsync(ChainedByDept, start);
        var second = await CreateAsync(ChainedByDept, With(start, k["部門"], _a.ToString()));
        SameLookups(first.GetProperty("values"), second.GetProperty("values"), k);
        first.GetProperty("values").GetProperty(k["級距"]).GetString().Should().Be("2");

        // 改人員：部門 B，部門級距 B＋X＝1；費率排在級距之前，讀到的是這次求值前的級距（#502），兩邊一樣
        var byFromUser = await UpdateAsync(first, new() { [k["人員"]] = "sales02" });
        var byTyped = await UpdateAsync(second, new() { [k["人員"]] = "sales02", [k["部門"]] = _b.ToString() });
        SameLookups(byFromUser, byTyped, k);
        byFromUser.GetProperty(k["級距"]).GetString().Should().Be("1");
    }

    /// <summary>
    /// 複審 r4 新必修 1：級距依部門＋品項、費率只依級距，費率排在級距之前。第一次查表用保存的部門 A 帶出過渡級距 2，
    /// 部門改成 B 後級距回到保存值 1。單趟重跑不留過渡值：費率和直接填部門 B 時一樣。更新與試算各一。
    /// </summary>
    [Fact]
    public async Task UpstreamBackToSavedValue_SameAsTypedDepartment()
    {
        await SetupAsync();
        var k = await FieldsByLabel(_admin, ChainedRateByTier);
        var start = new Dictionary<string, object> { [k["標題"]] = "單", [k["人員"]] = "sales01", [k["品項"]] = "舊" };
        var first = await CreateAsync(ChainedRateByTier, start);
        var second = await CreateAsync(ChainedRateByTier, With(start, k["部門"], _a.ToString()));
        SameLookups(first.GetProperty("values"), second.GetProperty("values"), k);
        first.GetProperty("values").GetProperty(k["級距"]).GetString().Should().Be("1");

        var change = new Dictionary<string, object> { [k["人員"]] = "sales02", [k["品項"]] = "X" };
        var previewByFromUser = await PreviewAsync(ChainedRateByTier, change, first.GetProperty("values"));
        var previewByTyped = await PreviewAsync(ChainedRateByTier, With(change, k["部門"], _b.ToString()), second.GetProperty("values"));
        SameLookups(previewByFromUser, previewByTyped, k);

        var byFromUser = await UpdateAsync(first, change);
        var byTyped = await UpdateAsync(second, With(change, k["部門"], _b.ToString()));
        SameLookups(byFromUser, byTyped, k);
        byFromUser.GetProperty(k["級距"]).GetString().Should().Be("1");
    }

    /// <summary>
    /// 複審 r5 新必修 1：級距（部門＋品項）排在費率（只依級距）之前。保存 A／舊品項／級距 1／費率 100，改人員 B＋品項 X。
    /// 第一次查表用保存的部門 A 帶出級距 2、費率 200；補跑後級距回到 1、費率依據等於保存值而跳過。
    /// 被丟掉的第一次查表結果不能留在系統帶值清單裡：試算不能回「費率：null」（清空），要和直接填部門一樣不含費率（保留 100）；
    /// 試算套用到保存值後，和實際存檔的結果一致。
    /// </summary>
    [Fact]
    public async Task Preview_DiscardedFirstLookupKeys_SameAsTypedDepartmentAndSave()
    {
        await SetupAsync();
        var k = await FieldsByLabel(_admin, TierThenRate);
        var start = new Dictionary<string, object> { [k["標題"]] = "單", [k["人員"]] = "sales01", [k["品項"]] = "舊" };
        var first = await CreateAsync(TierThenRate, start);
        var second = await CreateAsync(TierThenRate, With(start, k["部門"], _a.ToString()));
        var saved = first.GetProperty("values");
        ValueOf(saved, k["級距"]).Should().Be("1");
        ValueOf(saved, k["費率"]).Should().Be("100");
        SameLookups(saved, second.GetProperty("values"), k);

        var change = new Dictionary<string, object> { [k["人員"]] = "sales02", [k["品項"]] = "X" };
        var typedChange = With(change, k["部門"], _b.ToString());
        var previewByFromUser = await PreviewAsync(TierThenRate, change, saved);
        var previewByTyped = await PreviewAsync(TierThenRate, typedChange, second.GetProperty("values"));
        SameLookups(previewByFromUser, previewByTyped, k);
        ValueOf(previewByFromUser, k["費率"]).Should().Be(Missing, "費率沒有重算，試算不該回清空");

        var byFromUser = await UpdateAsync(first, change);
        var byTyped = await UpdateAsync(second, typedChange);
        SameLookups(byFromUser, byTyped, k);
        foreach (var label in new[] { "費率", "級距" })
            Stored(byFromUser, k[label]).Should().Be(Stored(Applied(saved, previewByFromUser, k[label])), $"試算套用後的「{label}」要和存檔一致");
        ValueOf(byFromUser, k["費率"]).Should().Be("100");
    }

    /// <summary>存檔值沒有這個鍵與 null 同義（都是空白）。</summary>
    private static string Stored(JsonElement values, string key) => Stored(ValueOf(values, key));

    private static string Stored(string value) => value == Missing ? Null : value;
}
