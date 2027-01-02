using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 查表帶值依相依排序（#502）：費率（依級距）排在級距（依品項）之前，同一次改品項，費率要讀到這次求出的新級距，不是保存的舊級距。
/// 沒有相依的欄位照原順序；設計器存出查表循環要被擋下。
/// </summary>
public sealed class LookupOrderTests : IDisposable
{
    private const string Apps = Base + "/apps", AppId = "t502-order";
    private const string Legacy = "t502-legacy", Legacy1 = "t502-lt1", Legacy2 = "t502-lt2";
    private const string Tier = "t502-tier", Rate = "t502-ratet", Grade = "t502-grade", Chained = "t502-chained", Loop = "t502-loop", Free = "t502-free";
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public LookupOrderTests()
    {
        // 換成會記錄呼叫順序的 LookupReader（只觀測，查表照舊）
        _app.ExtraServices = s => s.AddScoped<LookupReader>(sp => ActivatorUtilities.CreateInstance<RecordingLookupReader>(sp, ReaderCalls));
        _admin = _app.AsUser();
    }

    private List<string> ReaderCalls { get; } = [];

    private sealed class RecordingLookupReader(IModuleRepository modules, IRecordRepository records, IDynamicAccessGuard guard, DynamicModules.Application.Common.Visibility.IRecordGate gate,
        DynamicModules.Application.Common.Time.IBusinessTime time, GrantEpoch epoch, List<string> calls)
        : LookupReader(modules, records, guard, gate, time, epoch)
    {
        public override Task<JsonElement?> ValueAsync(Module module, Field field, LookupConfig lookup, IReadOnlyDictionary<string, JsonElement?> row,
            IReadOnlyDictionary<string, JsonElement?>? header, long? selfId, CancellationToken ct)
        {
            lock (calls) calls.Add(field.Key);
            return base.ValueAsync(module, field, lookup, row, header, selfId, ct);
        }
    }

    public void Dispose() => _app.Dispose();

    private const string Package = """
        {
          "format": "formwright-app", "formatVersion": 28,
          "manifest": { "id": "t502-order", "kind": "template", "version": "1.0.0", "name": { "zh-TW": "查表排序" },
            "requires": { "apps": [], "entities": [], "masters": [] } },
          "groups": [],
          "modules": [
            { "code": "tier", "key": "t502-tier", "name": { "zh-TW": "級距" }, "kind": "standalone", "titleField": "title",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [
                { "code": "title", "type": "text", "label": { "zh-TW": "標題" }, "config": { "required": true } },
                { "code": "item", "type": "text", "label": { "zh-TW": "品項" }, "config": {} },
                { "code": "tier", "type": "text", "label": { "zh-TW": "級距" }, "config": {} }
              ] } ], "permissions": [] },
            { "code": "ratet", "key": "t502-ratet", "name": { "zh-TW": "級距費率" }, "kind": "standalone", "titleField": "title",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [
                { "code": "title", "type": "text", "label": { "zh-TW": "標題" }, "config": { "required": true } },
                { "code": "tier", "type": "text", "label": { "zh-TW": "級距" }, "config": {} },
                { "code": "amount", "type": "decimal", "label": { "zh-TW": "數值" }, "config": {} }
              ] } ], "permissions": [] },
            { "code": "grade", "key": "t502-grade", "name": { "zh-TW": "級距等第" }, "kind": "standalone", "titleField": "title",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [
                { "code": "title", "type": "text", "label": { "zh-TW": "標題" }, "config": { "required": true } },
                { "code": "tier", "type": "text", "label": { "zh-TW": "級距" }, "config": {} },
                { "code": "grade", "type": "text", "label": { "zh-TW": "等第" }, "config": {} }
              ] } ], "permissions": [] },
            { "code": "chained", "key": "t502-chained", "name": { "zh-TW": "費率排在級距前" }, "kind": "standalone", "titleField": "title",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [
                { "code": "title", "type": "text", "label": { "zh-TW": "標題" }, "config": { "required": true } },
                { "code": "item", "type": "text", "label": { "zh-TW": "品項" }, "config": {} },
                { "code": "rate", "type": "decimal", "label": { "zh-TW": "費率" },
                  "config": { "lookup": { "module": "ratet", "match": [ { "field": "ratet.tier", "eq": "tier" } ], "value": "ratet.amount" } } },
                { "code": "tier", "type": "text", "label": { "zh-TW": "級距" },
                  "config": { "lookup": { "module": "tier", "match": [ { "field": "tier.item", "eq": "item" } ], "value": "tier.tier" } } }
              ] } ], "permissions": [] },
            { "code": "free", "key": "t502-free", "name": { "zh-TW": "彼此無相依" }, "kind": "standalone", "titleField": "title",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [
                { "code": "title", "type": "text", "label": { "zh-TW": "標題" }, "config": { "required": true } },
                { "code": "item", "type": "text", "label": { "zh-TW": "品項" }, "config": {} },
                { "code": "rate", "type": "decimal", "label": { "zh-TW": "費率" },
                  "config": { "lookup": { "module": "ratet", "match": [ { "field": "ratet.tier", "eq": "item" } ], "value": "ratet.amount" } } },
                { "code": "tier", "type": "text", "label": { "zh-TW": "級距" },
                  "config": { "lookup": { "module": "tier", "match": [ { "field": "tier.item", "eq": "item" } ], "value": "tier.tier" } } }
              ] } ], "permissions": [] },
            { "code": "lt1", "key": "t502-lt1", "name": { "zh-TW": "舊循環表一" }, "kind": "standalone", "titleField": "title",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [
                { "code": "title", "type": "text", "label": { "zh-TW": "標題" }, "config": { "required": true } },
                { "code": "k1", "type": "text", "label": { "zh-TW": "甲" }, "config": {} },
                { "code": "k2", "type": "text", "label": { "zh-TW": "乙" }, "config": {} },
                { "code": "v", "type": "text", "label": { "zh-TW": "值" }, "config": {} }
              ] } ], "permissions": [] },
            { "code": "lt2", "key": "t502-lt2", "name": { "zh-TW": "舊循環表二" }, "kind": "standalone", "titleField": "title",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [
                { "code": "title", "type": "text", "label": { "zh-TW": "標題" }, "config": { "required": true } },
                { "code": "k1", "type": "text", "label": { "zh-TW": "甲" }, "config": {} },
                { "code": "k2", "type": "text", "label": { "zh-TW": "乙" }, "config": {} },
                { "code": "v", "type": "text", "label": { "zh-TW": "值" }, "config": {} }
              ] } ], "permissions": [] },
            { "code": "legacy", "key": "t502-legacy", "name": { "zh-TW": "舊循環" }, "kind": "standalone", "titleField": "title",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [
                { "code": "title", "type": "text", "label": { "zh-TW": "標題" }, "config": { "required": true } },
                { "code": "x", "type": "text", "label": { "zh-TW": "甲" },
                  "config": { "lookup": { "module": "lt1", "match": [ { "field": "lt1.k1", "eq": "y" }, { "field": "lt1.k2", "eq": "z" } ], "value": "lt1.v" } } },
                { "code": "y", "type": "text", "label": { "zh-TW": "乙" },
                  "config": { "lookup": { "module": "lt2", "match": [ { "field": "lt2.k1", "eq": "z" }, { "field": "lt2.k2", "eq": "z" } ], "value": "lt2.v" } } },
                { "code": "z", "type": "text", "label": { "zh-TW": "丙" }, "config": {} }
              ] } ], "permissions": [] },
            { "code": "loop", "key": "t502-loop", "name": { "zh-TW": "可被改成循環" }, "kind": "standalone", "titleField": "title",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [
                { "code": "title", "type": "text", "label": { "zh-TW": "標題" }, "config": { "required": true } },
                { "code": "item", "type": "text", "label": { "zh-TW": "品項" }, "config": {} },
                { "code": "grade", "type": "text", "label": { "zh-TW": "等第" },
                  "config": { "lookup": { "module": "grade", "match": [ { "field": "grade.tier", "eq": "tier" } ], "value": "grade.grade" } } },
                { "code": "tier", "type": "text", "label": { "zh-TW": "級距" },
                  "config": { "lookup": { "module": "tier", "match": [ { "field": "tier.item", "eq": "item" } ], "value": "tier.tier" } } }
              ] } ], "permissions": [] }
          ]
        }
        """;

    private static async Task Expect(HttpResponseMessage res, HttpStatusCode status) =>
        res.StatusCode.Should().Be(status, await res.Content.ReadAsStringAsync());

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

    private static string Show(JsonElement values, string key) =>
        !values.TryGetProperty(key, out var v) || v.ValueKind == JsonValueKind.Null ? "(空)"
        : v.ValueKind == JsonValueKind.Number ? v.GetDecimal().ToString(CultureInfo.InvariantCulture) : v.ToString();

    /// <summary>品項 舊→級距 1、X→級距 2；級距費率 1→100、2→200；部分等第 1→低、2→高。</summary>
    private async Task SetupAsync()
    {
        await Expect(await _admin.PostAsync($"{Apps}/packages/import", new StringContent(Package, Encoding.UTF8, "application/json")), HttpStatusCode.Created);
        await Expect(await _admin.PostAsJsonAsync($"{Apps}/packages/{AppId}/open", new { groupMap = new Dictionary<string, object>() }), HttpStatusCode.Created);
        var tier = await FieldsByLabel(_admin, Tier);
        foreach (var (item, level) in new[] { ("舊", "1"), ("X", "2") })
            await CreateAsync(Tier, new() { [tier["標題"]] = item, [tier["品項"]] = item, [tier["級距"]] = level });
        var rate = await FieldsByLabel(_admin, Rate);
        foreach (var (level, amount) in new[] { ("1", 100m), ("2", 200m), ("舊", 7m) })
            await CreateAsync(Rate, new() { [rate["標題"]] = level, [rate["級距"]] = level, [rate["數值"]] = amount });
    }

    [Fact]
    public async Task RateBeforeTier_ChangeItem_RateFollowsNewTier()
    {
        await SetupAsync();
        var k = await FieldsByLabel(_admin, Chained);
        var created = await CreateAsync(Chained, new() { [k["標題"]] = "單", [k["品項"]] = "舊" });
        var values = created.GetProperty("values");
        Show(values, k["級距"]).Should().Be("1");
        Show(values, k["費率"]).Should().Be("100", "新增時費率也要讀到這次求出的級距");

        var updated = await UpdateAsync(created, new() { [k["品項"]] = "X" });
        Show(updated, k["級距"]).Should().Be("2");
        Show(updated, k["費率"]).Should().Be("200", "同次改品項，費率依新級距而不是保存的舊級距");
    }

    [Fact]
    public async Task NoDependency_KeepsEnumerationOrder()
    {
        await SetupAsync();
        var k = await FieldsByLabel(_admin, Free);
        var created = await CreateAsync(Free, new() { [k["標題"]] = "單", [k["品項"]] = "舊" });
        Show(created.GetProperty("values"), k["費率"]).Should().Be("7");
        Show(created.GetProperty("values"), k["級距"]).Should().Be("1");
    }

    [Fact]
    public async Task Package_LookupCycle_Rejected_NonCycleAccepted()
    {
        var node = JsonNode.Parse(Package)!;
        var loop = node["modules"]!.AsArray().Single(m => m!["code"]!.GetValue<string>() == "loop")!;
        var tier = loop["blocks"]![0]!["fields"]!.AsArray().Single(f => f!["code"]!.GetValue<string>() == "tier")!;

        // 級距的條件從品項改成等第：等第依級距、級距依等第 → 循環
        tier["config"]!["lookup"]!["match"]![0]!["eq"] = "grade";
        var rejected = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json"));
        rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        System.Text.RegularExpressions.Regex.Unescape(await rejected.Content.ReadAsStringAsync()).Should().Contain("形成循環");

        // 原樣（有相依、沒有循環）照常通過
        await Expect(await _admin.PostAsync($"{Apps}/packages/import", new StringContent(Package, Encoding.UTF8, "application/json")), HttpStatusCode.Created);
    }

    /// <summary>
    /// 舊資料裡已有的循環（現在存不出來）：執行時退回欄位原順序、每欄只求值一次，不卡住、不 500，這次操作恰記一則 Warning。
    /// 兩欄都會實際求值（改的是兩欄共同依據的 z），而且順序或重跑一趟結果就不同：
    /// 原順序（x 先、y 後）：x 讀保存的 y0 → x1，y 讀剛求出的 x1 → y1；反過來或再跑一趟 x 會讀到別的列。
    /// </summary>
    [Fact]
    public async Task LegacyCycle_BothEvaluateOnceInOriginalOrder_OneWarning()
    {
        await SetupAsync();
        var t1 = await FieldsByLabel(_admin, Legacy1);
        var t2 = await FieldsByLabel(_admin, Legacy2);
        foreach (var (k1, k2, v) in new[] { ("y0", "z1", "x1"), ("y1", "z1", "x2"), ("yBad", "z1", "xBad") })
            await CreateAsync(Legacy1, new() { [t1["標題"]] = $"{k1}{k2}", [t1["甲"]] = k1, [t1["乙"]] = k2, [t1["值"]] = v });
        foreach (var (k1, k2, v) in new[] { ("x1", "z1", "y1"), ("x0", "z1", "yBad") })
            await CreateAsync(Legacy2, new() { [t2["標題"]] = $"{k1}{k2}", [t2["甲"]] = k1, [t2["乙"]] = k2, [t2["值"]] = v });

        // y 的查表條件從 z 改成 x（資料庫直接寫，模擬舊定義）：x 依 y、y 依 x
        var k = await FieldsByLabel(_admin, Legacy);
        long Id(string label) => long.Parse(k[label][2..]);
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            var (xId, yId) = (Id("甲"), Id("乙"));
            var y = db.Set<Field>().Single(f => f.Id == yId);
            var lookup = y.Config.Lookup!;
            y.Config = y.Config with { Lookup = lookup with { Match = [lookup.Match[0] with { EqFieldId = xId }, lookup.Match[1]] } };
            db.SaveChanges();
        }

        var created = await CreateAsync(Legacy, new() { [k["標題"]] = "單", [k["甲"]] = "x0", [k["乙"]] = "y0", [k["丙"]] = "z0" });
        var warned = CycleWarnings();
        ReaderCalls.Clear();
        var values = await UpdateAsync(created, new() { [k["丙"]] = "z1" });
        Show(values, k["甲"]).Should().Be("x1", "x 先求值，讀保存的 y0");
        Show(values, k["乙"]).Should().Be("y1", "y 後求值，讀 x 這次求出的 x1；各只求值一次");
        ReaderCalls.Should().Equal([k["甲"], k["乙"]], "查表 reader 依原順序 x、y 各讀一次，沒有重跑");
        CycleWarnings().Should().Be(warned + 1, "這次更新恰記一則循環 Warning");
    }

    private int CycleWarnings() => _app.Logs.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains("形成循環"));
}
