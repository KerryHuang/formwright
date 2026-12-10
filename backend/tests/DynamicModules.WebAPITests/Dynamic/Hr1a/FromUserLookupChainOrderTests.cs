using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic.Hr1a;

/// <summary>
/// 複審 r3 新必修 1：查表欄位彼此相依（品項→查級距、部門＋級距→查費率），且下游的費率排在上游的級距之前。
/// fromUser 帶出部門後補跑查表，不能把第一次帶出的級距清掉、讓費率讀到保存的舊級距；
/// 上游本身也依部門時（級距依部門＋品項），補跑要跑到值不再變為止。新增、更新、試算三條路徑都一樣（HRM 設計 §7.4 第 17 條）。
/// </summary>
public sealed class FromUserLookupChainOrderTests : IDisposable
{
    private const string Apps = Base + "/apps", AppId = "t07d-chain";
    private const string Tier = "t07d-tier", TierByDept = "t07d-tierd", Rate = "t07d-rate", Chained = "t07d-chained", ChainedByDept = "t07d-chainedd";
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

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

    private static decimal? AmountOf(JsonElement values, string key) =>
        values.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : null;

    /// <summary>
    /// 部門 A：sales01；部門 B：sales02。級距：舊→1、X→2。部門級距：A＋X→2、B＋X→1。
    /// 費率：A1 100、A2 200、B1 150、B2 300。
    /// </summary>
    private async Task<(Dictionary<string, string> Chained, Dictionary<string, string> ChainedByDept)> SetupAsync()
    {
        var a = await DeptAsync("t07d-a");
        var b = await DeptAsync("t07d-b");
        await MoveAsync("sales01", a);
        await MoveAsync("sales02", b);
        var imported = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(Package, Encoding.UTF8, "application/json"));
        await Expect(imported, HttpStatusCode.Created);
        await Expect(await _admin.PostAsJsonAsync($"{Apps}/packages/{AppId}/open", new { groupMap = new Dictionary<string, object>() }), HttpStatusCode.Created);
        var tier = await FieldsByLabel(_admin, Tier);
        foreach (var (item, level) in new[] { ("舊", "1"), ("X", "2") })
            await CreateAsync(Tier, new() { [tier["標題"]] = item, [tier["品項"]] = item, [tier["級距"]] = level });
        var tierd = await FieldsByLabel(_admin, TierByDept);
        foreach (var (dept, level) in new[] { (a, "2"), (b, "1") })
            await CreateAsync(TierByDept, new() { [tierd["標題"]] = $"{dept}-X", [tierd["部門"]] = dept.ToString(), [tierd["品項"]] = "X", [tierd["級距"]] = level });
        var rate = await FieldsByLabel(_admin, Rate);
        foreach (var (dept, level, amount) in new[] { (a, "1", 100m), (a, "2", 200m), (b, "1", 150m), (b, "2", 300m) })
            await CreateAsync(Rate, new() { [rate["標題"]] = $"{dept}-{level}", [rate["部門"]] = dept.ToString(), [rate["級距"]] = level, [rate["數值"]] = amount });
        return (await FieldsByLabel(_admin, Chained), await FieldsByLabel(_admin, ChainedByDept));
    }

    [Fact]
    public async Task Update_RateBeforeTier_UsesTierFromThisRequest()
    {
        var (k, _) = await SetupAsync();
        var record = await CreateAsync(Chained, new() { [k["標題"]] = "單", [k["人員"]] = "sales01", [k["品項"]] = "舊" });
        AmountOf(record.GetProperty("values"), k["費率"]).Should().Be(100);

        // 同時改人員與品項：級距 2、部門 B，費率應是 B2 300，不是保存的級距 1 配 B 的 150
        var after = await UpdateAsync(record, new() { [k["人員"]] = "sales02", [k["品項"]] = "X" });
        after.GetProperty(k["級距"]).GetString().Should().Be("2");
        AmountOf(after, k["費率"]).Should().Be(300);
    }

    [Fact]
    public async Task Create_RateBeforeTier_UsesTierFromThisRequest()
    {
        var (k, _) = await SetupAsync();
        var record = await CreateAsync(Chained, new() { [k["標題"]] = "新單", [k["人員"]] = "sales02", [k["品項"]] = "X" });
        AmountOf(record.GetProperty("values"), k["費率"]).Should().Be(300);

        var typed = await CreateAsync(Chained, new() { [k["標題"]] = "手填", [k["人員"]] = "sales02", [k["品項"]] = "X", [k["費率"]] = 999 });
        AmountOf(typed.GetProperty("values"), k["費率"]).Should().Be(999, "真正手填的值照樣保留");
    }

    [Fact]
    public async Task Preview_RateBeforeTier_UsesTierFromThisRequest()
    {
        var (k, _) = await SetupAsync();
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{Chained}/rows/preview",
            new { values = new Dictionary<string, object> { [k["人員"]] = "sales02", [k["品項"]] = "X" } });
        await Expect(res, HttpStatusCode.OK);
        AmountOf((await JsonOf(res)).GetProperty("patch"), k["費率"]).Should().Be(300);
    }

    [Fact]
    public async Task TierAlsoDependsOnDepartment_RefillRunsUntilStable()
    {
        var (_, k) = await SetupAsync();
        // 新增：部門 A，部門級距 A＋X＝2，費率 A2 200（費率要等級距重算後再算一次）
        var record = await CreateAsync(ChainedByDept, new() { [k["標題"]] = "單", [k["人員"]] = "sales01", [k["品項"]] = "X" });
        var values = record.GetProperty("values");
        values.GetProperty(k["級距"]).GetString().Should().Be("2");
        AmountOf(values, k["費率"]).Should().Be(200);

        // 改人員：部門 B，部門級距 B＋X＝1，費率 B1 150，不是舊級距 2 配 B 的 300
        var after = await UpdateAsync(record, new() { [k["人員"]] = "sales02" });
        after.GetProperty(k["級距"]).GetString().Should().Be("1");
        AmountOf(after, k["費率"]).Should().Be(150);
    }
}
