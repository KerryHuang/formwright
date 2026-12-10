using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic.Hr1a;

/// <summary>
/// 複審 r2 新必修 1：查表依「部門＋品項」取值，部門由 fromUser 帶出。第一次查表用舊部門（或部門空白時的基準值）帶出的值，
/// fromUser 改部門後補跑查表要重算，不能當成使用者手填而保留；真正手填的值照樣保護。新增、更新、試算三條路徑都一樣。
/// </summary>
public sealed class FromUserLookupRefillTests : IDisposable
{
    private const string Apps = Base + "/apps", AppId = "t07c-refill";
    private const string Rate = "t07c-rate", Rated = "t07c-rated";
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public FromUserLookupRefillTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private const string Package = """
        {
          "format": "formwright-app", "formatVersion": 28,
          "manifest": {
            "id": "t07c-refill", "kind": "template", "version": "1.0.0", "name": { "zh-TW": "帶入部門補跑查表" },
            "requires": { "apps": [], "entities": ["department"], "masters": [] }
          },
          "groups": [],
          "modules": [
            { "code": "rate", "key": "t07c-rate", "name": { "zh-TW": "費率" }, "kind": "standalone", "titleField": "title",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [
                { "code": "title", "type": "text", "label": { "zh-TW": "標題" }, "config": { "required": true } },
                { "code": "dept", "type": "reference", "label": { "zh-TW": "部門" }, "config": { "refTarget": { "kind": "entity", "key": "department" } } },
                { "code": "item", "type": "text", "label": { "zh-TW": "品項" }, "config": {} },
                { "code": "amount", "type": "decimal", "label": { "zh-TW": "數值" }, "config": {} }
              ] } ], "permissions": [] },
            { "code": "rated", "key": "t07c-rated", "name": { "zh-TW": "依部門取值" }, "kind": "standalone", "titleField": "title",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [
                { "code": "title", "type": "text", "label": { "zh-TW": "標題" }, "config": { "required": true } },
                { "code": "who", "type": "user", "label": { "zh-TW": "人員" }, "config": {} },
                { "code": "dept", "type": "reference", "label": { "zh-TW": "部門" },
                  "config": { "refTarget": { "kind": "entity", "key": "department" }, "fromUser": { "field": "who", "mode": "follow" } } },
                { "code": "item", "type": "text", "label": { "zh-TW": "品項" }, "config": {} },
                { "code": "baseItem", "type": "text", "label": { "zh-TW": "基準品項" }, "config": {} },
                { "code": "amount", "type": "decimal", "label": { "zh-TW": "數值" },
                  "config": { "lookup": { "module": "rate",
                    "match": [ { "field": "rate.dept", "eq": "dept" }, { "field": "rate.item", "eq": "item" } ],
                    "value": "rate.amount", "baseline": { "field": "baseItem", "value": 1, "on": "item" } } } }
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

    private static decimal? AmountOf(JsonElement values, string key) =>
        values.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : null;

    /// <summary>部門 A：sales01；部門 B：sales02。費率：A＋舊 100、A＋X 200、B＋X 300。</summary>
    private async Task<(Dictionary<string, string> Keys, long A, long B)> SetupAsync()
    {
        var a = await DeptAsync("t07c-a");
        var b = await DeptAsync("t07c-b");
        await MoveAsync("sales01", a);
        await MoveAsync("sales02", b);
        var imported = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(Package, Encoding.UTF8, "application/json"));
        await Expect(imported, HttpStatusCode.Created);
        await Expect(await _admin.PostAsJsonAsync($"{Apps}/packages/{AppId}/open", new { groupMap = new Dictionary<string, object>() }), HttpStatusCode.Created);
        var rate = await FieldsByLabel(_admin, Rate);
        foreach (var (dept, item, amount) in new[] { (a, "舊", 100m), (a, "X", 200m), (b, "X", 300m) })
            await CreateAsync(Rate, new() { [rate["標題"]] = $"{dept}-{item}", [rate["部門"]] = dept.ToString(), [rate["品項"]] = item, [rate["數值"]] = amount });
        return (await FieldsByLabel(_admin, Rated), a, b);
    }

    [Fact]
    public async Task Update_PersonAndItemChanged_LookupRecomputedWithNewDepartment()
    {
        var (k, _, b) = await SetupAsync();
        var record = await CreateAsync(Rated, new() { [k["標題"]] = "單", [k["人員"]] = "sales01", [k["品項"]] = "舊" });
        AmountOf(record.GetProperty("values"), k["數值"]).Should().Be(100);

        // 同時改人員與品項，省略部門與數值：應以 B＋X 取 300，不是舊部門 A＋X 的 200
        var res = await _admin.PutAsJsonAsync($"{Base}/records/{record.GetProperty("id").GetInt64()}", new
        {
            values = new Dictionary<string, object> { [k["人員"]] = "sales02", [k["品項"]] = "X" }, rowVersion = record.GetProperty("rowVersion").GetString(),
        });
        await Expect(res, HttpStatusCode.OK);
        var after = (await JsonOf(res)).GetProperty("values");
        after.GetProperty(k["部門"]).ToString().Should().Be(b.ToString());
        AmountOf(after, k["數值"]).Should().Be(300);
    }

    [Fact]
    public async Task Create_FirstLookupHitsBaselineBecauseDepartmentEmpty_RecomputedAfterFromUser()
    {
        var (k, _, _) = await SetupAsync();
        var record = await CreateAsync(Rated, new() { [k["標題"]] = "新單", [k["人員"]] = "sales02", [k["品項"]] = "X" });
        AmountOf(record.GetProperty("values"), k["數值"]).Should().Be(300, "部門空白時第一次查表取基準值 1，帶出部門後要重算");

        // 真正手填的值照樣保留
        var typed = await CreateAsync(Rated, new() { [k["標題"]] = "手填", [k["人員"]] = "sales02", [k["品項"]] = "X", [k["數值"]] = 999 });
        AmountOf(typed.GetProperty("values"), k["數值"]).Should().Be(999);
    }

    [Fact]
    public async Task Preview_RecomputesLookupAfterFromUser_KeepsTypedValue()
    {
        var (k, _, _) = await SetupAsync();
        async Task<JsonElement> PreviewAsync(Dictionary<string, object> values)
        {
            var res = await _admin.PostAsJsonAsync($"{Base}/modules/{Rated}/rows/preview", new { values });
            await Expect(res, HttpStatusCode.OK);
            return (await JsonOf(res)).GetProperty("patch");
        }

        AmountOf(await PreviewAsync(new() { [k["人員"]] = "sales02", [k["品項"]] = "X" }), k["數值"]).Should().Be(300);
        var typed = await PreviewAsync(new() { [k["人員"]] = "sales02", [k["品項"]] = "X", [k["數值"]] = 999 });
        (typed.TryGetProperty(k["數值"], out var v) ? v.GetDecimal() : 999m).Should().Be(999, "手填的值不被試算覆寫");
    }
}
