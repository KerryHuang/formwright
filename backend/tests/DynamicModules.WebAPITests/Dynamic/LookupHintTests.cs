using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DynamicModules.TestSupport;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// tx1a §5.4 第 5 點、§11.2（s2ha 併入）：查表預設的提示放在記錄回應的 hints——查到的日期（asOf）、
/// 查到的日期早於單據日期超過政策天數（stale）、目前值和查表值相差超過政策 %（deviation）。只提示、不擋存檔。
/// 虛構情境：報價單的匯率依幣別與報價日查匯率表（T-CY2 的提示部分；內建 currency 套件留給 txh）。
/// </summary>
public class LookupHintTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public LookupHintTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private const string Package = """
        {
          "format": "formwright-app", "formatVersion": 23,
          "manifest": { "id": "hint-test", "version": "1.0.0", "name": { "zh-TW": "提示測試" } },
          "modules": [
            { "code": "rate", "key": "ht-rate", "name": { "zh-TW": "匯率表" }, "kind": "standalone", "titleField": "ccy",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "collapsed": false, "columns": 2, "fields": [
                { "code": "ccy", "type": "text", "label": { "zh-TW": "ccy" }, "config": { "required": true } },
                { "code": "day", "type": "date", "label": { "zh-TW": "day" }, "config": { "required": true } },
                { "code": "value", "type": "decimal", "label": { "zh-TW": "value" }, "config": { "scale": 4 } } ] } ] },
            { "code": "quote", "key": "ht-quote", "name": { "zh-TW": "報價" }, "kind": "standalone", "titleField": "ccy",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "collapsed": false, "columns": 2, "fields": [
                { "code": "ccy", "type": "text", "label": { "zh-TW": "ccy" }, "config": { "required": true } },
                { "code": "qday", "type": "date", "label": { "zh-TW": "qday" }, "config": {} },
                { "code": "fx", "type": "decimal", "label": { "zh-TW": "fx" },
                  "config": { "scale": 4, "required": true,
                    "defaultChain": [ { "lookup": { "module": "rate",
                      "match": [ { "field": "rate.ccy", "eq": "ccy" } ],
                      "date": { "field": "rate.day", "onOrBefore": "qday" }, "value": "rate.value" } } ] } } ] } ] }
          ]
        }
        """;

    private Dictionary<string, string> _keys = new();

    private async Task Open()
    {
        var imported = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(Package, Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await imported.Content.ReadAsStringAsync());
        (await _admin.PostAsJsonAsync($"{Apps}/packages/hint-test/open", new { })).StatusCode.Should().Be(HttpStatusCode.Created);
        var rate = await Keys("ht-rate");
        foreach (var (day, value) in new[] { ("2026-12-01", 31.5m), ("2026-12-04", 31.8m) })
        {
            var res = await _admin.PostAsJsonAsync($"{Base}/modules/ht-rate/records",
                new { values = new Dictionary<string, object?> { [rate["ccy"]] = "USD", [rate["day"]] = day, [rate["value"]] = value } });
            res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        }
        _keys = await Keys("ht-quote");
    }

    private async Task<Dictionary<string, string>> Keys(string module) =>
        (await JsonOf(await _admin.GetAsync($"{Base}/modules/{module}"))).GetProperty("blocks").EnumerateArray()
            .SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .ToDictionary(f => f.GetProperty("label").GetProperty("zh-TW").GetString()!, f => f.GetProperty("key").GetString()!);

    private async Task<JsonElement> Create(string day, decimal? fx = null)
    {
        var values = new Dictionary<string, object?> { [_keys["ccy"]] = "USD", [_keys["qday"]] = day };
        if (fx is not null) values[_keys["fx"]] = fx;
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/ht-quote/records", new { values });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private async Task<JsonElement> Update(JsonElement record, Dictionary<string, object?> values)
    {
        var res = await _admin.PutAsJsonAsync($"{Base}/records/{record.GetProperty("id").GetInt64()}",
            new { rowVersion = record.GetProperty("rowVersion").GetString(), values });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private async Task Policy(string code, int value) =>
        (await _admin.PutAsJsonAsync($"{Base}/modules/ht-quote/policies/{code}", new { value })).EnsureSuccessStatusCode();

    private static List<(string Field, string Kind, JsonElement Params)> Hints(JsonElement record) =>
        record.TryGetProperty("hints", out var hints)
            ? hints.EnumerateArray().Select(h => (h.GetProperty("field").GetString()!, h.GetProperty("kind").GetString()!, h.GetProperty("params"))).ToList()
            : [];

    [Fact]
    public async Task FilledFromTable_HintsTheRateDate_NoStaleOrDeviation()
    {
        await Open();
        var created = await Create("2026-12-06");
        created.GetProperty("values").GetProperty(_keys["fx"]).GetDecimal().Should().Be(31.8m);
        var hints = Hints(created);
        hints.Should().ContainSingle();
        hints[0].Kind.Should().Be("asOf");
        hints[0].Field.Should().Be(_keys["fx"]);
        hints[0].Params.GetProperty("date").GetString().Should().Be("2026-12-04");

        // 改日期重帶：提示跟著查到的那一列
        var moved = await Update(created, new() { [_keys["qday"]] = "2026-12-02" });
        moved.GetProperty("values").GetProperty(_keys["fx"]).GetDecimal().Should().Be(31.5m);
        Hints(moved).Single().Params.GetProperty("date").GetString().Should().Be("2026-12-01");

        // 單筆讀取同樣帶提示
        var read = await JsonOf(await _admin.GetAsync($"{Base}/records/{created.GetProperty("id").GetInt64()}"));
        Hints(read).Single().Kind.Should().Be("asOf");
    }

    [Fact]
    public async Task ManualValue_FarFromTable_HintsDeviation_ZeroTurnsItOff()
    {
        await Open();
        // 32.00 vs 31.80 ≈ 0.63%，出廠 10% 不提示
        var near = await Create("2026-12-04", fx: 32m);
        near.GetProperty("values").GetProperty(_keys["fx"]).GetDecimal().Should().Be(32m);
        Hints(near).Should().NotContain(h => h.Kind == "deviation");

        var far = await Create("2026-12-04", fx: 35m);   // ≈ 10.06%
        var deviation = Hints(far).Single(h => h.Kind == "deviation");
        deviation.Params.GetProperty("expected").GetDecimal().Should().Be(31.8m);
        deviation.Params.GetProperty("percent").GetDecimal().Should().Be(10.06m);

        await Policy("lookup.deviationWarnPercent", 0);
        var read = await JsonOf(await _admin.GetAsync($"{Base}/records/{far.GetProperty("id").GetInt64()}"));
        Hints(read).Should().NotContain(h => h.Kind == "deviation");

        await Policy("lookup.deviationWarnPercent", 1);
        Hints(await Create("2026-12-04", fx: 32.2m)).Should().Contain(h => h.Kind == "deviation");   // ≈ 1.26%
    }

    [Fact]
    public async Task TableRowOlderThanPolicyDays_HintsStale()
    {
        await Open();
        var stale = Hints(await Create("2026-12-20")).Single(h => h.Kind == "stale");
        stale.Params.GetProperty("date").GetString().Should().Be("2026-12-04");
        stale.Params.GetProperty("days").GetInt32().Should().Be(16);

        Hints(await Create("2026-12-11")).Should().NotContain(h => h.Kind == "stale");   // 7 天：未超過

        await Policy("lookup.staleWarnDays", 0);
        Hints(await Create("2026-12-20")).Should().NotContain(h => h.Kind == "stale");
    }

    [Fact]
    public async Task NothingFound_NoHints()
    {
        await Open();
        var created = await Create("2026-11-01", fx: 30m);   // 表上沒有 11/01 以前的匯率
        created.TryGetProperty("hints", out _).Should().BeFalse();
    }

    /// <summary>
    /// 第二輪 M1：提示會說出來源表的日期與查到的值，讀者要看得到來源表的每個比對欄位、日期欄位與取值欄位才提示；
    /// 看不到那一列（資料範圍外、沒有讀取權）也一樣。以系統身分取值的查表同樣處理——取值本身不變，只是不說從哪來。
    /// </summary>
    [Theory]
    [InlineData(false, "none", true)]
    [InlineData(true, "none", true)]
    [InlineData(false, "ccy", false)]
    [InlineData(true, "ccy", false)]
    [InlineData(false, "day", false)]
    [InlineData(true, "day", false)]
    [InlineData(true, "value", false)]
    [InlineData(true, "scope", false)]
    [InlineData(true, "module", false)]
    public async Task U4R2_Hints_need_every_source_field_visible(bool asSystem, string hide, bool hinted)
    {
        await Open();
        _app.GrantBusinessGroups("ht-quote");
        if (hide != "module") _app.GrantBusinessGroups("ht-rate");
        if (asSystem)
            VisibilityTestKit.Db(_app, db =>
            {
                var id = long.Parse(_keys["fx"][2..]);
                var fx = db.Set<DynamicModules.Domain.Entities.Dynamic.Field>().Single(f => f.Id == id);
                fx.Config = fx.Config with { DefaultChain = [fx.Config.DefaultChain![0] with { Lookup = fx.Config.DefaultChain[0].Lookup! with { AsSystem = true } }] };
            });
        if (hide == "scope")
            foreach (var group in new[] { "sales", "inv-viewer" }) VisibilityTestKit.OwnOnly(_app, "ht-rate", group);
        var rate = await Keys("ht-rate");
        if (rate.TryGetValue(hide, out var key)) VisibilityTestKit.HideField(_app, long.Parse(key[2..]), "sales");

        var sales = _app.AsUser("sales01");
        foreach (var (day, fx, kinds) in new (string, decimal?, string[])[] { ("2026-12-06", null, ["asOf"]), ("2026-12-20", 35m, ["asOf", "stale", "deviation"]) })
        {
            var values = new Dictionary<string, object?> { [_keys["ccy"]] = "USD", [_keys["qday"]] = day };
            if (fx is not null) values[_keys["fx"]] = fx;
            var res = await sales.PostAsJsonAsync($"{Base}/modules/ht-quote/records", new { values });
            res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
            var created = await JsonOf(res);
            created.GetProperty("values").GetProperty(_keys["fx"]).GetDecimal().Should().Be(fx ?? 31.8m, "取值不變");
            var url = $"{Base}/records/{created.GetProperty("id").GetInt64()}";
            var read = await JsonOf(await sales.GetAsync(url));
            var updated = await sales.PutAsJsonAsync(url, new { rowVersion = read.GetProperty("rowVersion").GetString(), values = new Dictionary<string, object?>() });
            updated.StatusCode.Should().Be(HttpStatusCode.OK, await updated.Content.ReadAsStringAsync());
            foreach (var record in new[] { created, read, await JsonOf(updated) })
                Hints(record).Select(h => h.Kind).Should().BeEquivalentTo(hinted ? kinds : []);
            Hints(await JsonOf(await _admin.GetAsync(url))).Select(h => h.Kind).Should().BeEquivalentTo(kinds, "看得到的人照舊");
        }
    }

    [Fact]
    public async Task ReaderCannotSeeTheDateField_NoHints()
    {
        await Open();
        var created = await Create("2026-12-20");
        var sales = _app.AsUser("sales01");
        var salesId = (await JsonOf(await _admin.GetAsync($"{Base}/groups"))).EnumerateArray()
            .Single(g => g.GetProperty("key").GetString() == "sales").GetProperty("id").GetInt64();
        var qday = (await JsonOf(await _admin.GetAsync($"{Base}/modules/ht-quote"))).GetProperty("blocks").EnumerateArray()
            .SelectMany(b => b.GetProperty("fields").EnumerateArray()).Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == "qday").GetProperty("id").GetInt64();
        (await _admin.PutAsJsonAsync($"{Base}/modules/ht-quote/permissions", new
        {
            groups = new[] { new { groupId = salesId, privileges = new { read = true, add = false, edit = false, delete = false, printExport = false, pricing = false, approve = false }, scope = "all" } },
            users = Array.Empty<object>(), fields = new[] { new { fieldId = qday, groupId = salesId, access = "hidden" } }, options = Array.Empty<object>()
        })).StatusCode.Should().Be(HttpStatusCode.OK);
        var read = await JsonOf(await sales.GetAsync($"{Base}/records/{created.GetProperty("id").GetInt64()}"));
        read.TryGetProperty("hints", out _).Should().BeFalse();
    }
}
