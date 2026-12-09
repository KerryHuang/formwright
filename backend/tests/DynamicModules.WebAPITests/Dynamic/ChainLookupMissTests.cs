using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// tx1a §8.5：預設鏈的查表項查不到時，必填欄位的錯誤說明原因（LookupNotFound、LookupDateMissing），不是一般的「必填」。
/// 虛構情境：報價單的匯率欄位依幣別與報價日查匯率表。
/// </summary>
[Trait("Category", "Postgres")]
public class ChainLookupMissTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public ChainLookupMissTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private static string Package(bool required, bool defaultToday = false, bool readOnlyDay = false) => $$"""
        {
          "format": "formwright-app", "formatVersion": 23,
          "manifest": { "id": "chain-miss", "version": "1.0.0", "name": { "zh-TW": "查不到測試" } },
          "modules": [
            { "code": "rate", "key": "cm-rate", "name": { "zh-TW": "匯率表" }, "kind": "standalone", "titleField": "ccy",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "collapsed": false, "columns": 2, "fields": [
                { "code": "ccy", "type": "text", "label": { "zh-TW": "ccy" }, "config": { "required": true } },
                { "code": "day", "type": "date", "label": { "zh-TW": "day" }, "config": { "required": true } },
                { "code": "value", "type": "decimal", "label": { "zh-TW": "value" }, "config": { "scale": 4 } } ] } ] },
            { "code": "quote", "key": "cm-quote", "name": { "zh-TW": "報價" }, "kind": "standalone", "titleField": "ccy",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "collapsed": false, "columns": 2, "fields": [
                { "code": "ccy", "type": "text", "label": { "zh-TW": "ccy" }, "config": { "required": true } },
                { "code": "qday", "type": "date", "label": { "zh-TW": "報價日" }, "config": { "defaultToday": {{(defaultToday ? "true" : "false")}}, "readOnly": {{(readOnlyDay ? "true" : "false")}} } },
                { "code": "fx", "type": "decimal", "label": { "zh-TW": "匯率" },
                  "config": { "scale": 4, "required": {{(required ? "true" : "false")}},
                    "defaultChain": [ { "lookup": { "module": "rate",
                      "match": [ { "field": "rate.ccy", "eq": "ccy" } ],
                      "date": { "field": "rate.day", "onOrBefore": "qday" }, "value": "rate.value" } } ] } } ] } ] }
          ]
        }
        """;

    private async Task Open(bool required = true, bool defaultToday = false, bool readOnlyDay = false)
    {
        var imported = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(Package(required, defaultToday, readOnlyDay), Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await imported.Content.ReadAsStringAsync());
        (await _admin.PostAsJsonAsync($"{Apps}/packages/chain-miss/open", new { })).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    private async Task<Dictionary<string, string>> Keys(string module)
    {
        var fields = (await JsonOf(await _admin.GetAsync($"{Base}/modules/{module}"))).GetProperty("blocks").EnumerateArray()
            .SelectMany(b => b.GetProperty("fields").EnumerateArray());
        return fields.ToDictionary(f => f.GetProperty("label").GetProperty("zh-TW").GetString()!, f => f.GetProperty("key").GetString()!);
    }

    private async Task AddRate(string ccy, string day, decimal value)
    {
        var k = await Keys("cm-rate");
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/cm-rate/records",
            new { values = new Dictionary<string, object?> { [k["ccy"]] = ccy, [k["day"]] = day, [k["value"]] = value } });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
    }

    private async Task<HttpResponseMessage> Quote(string ccy, string? day, decimal? fx = null, bool sendNullDay = false)
    {
        var k = await Keys("cm-quote");
        var values = new Dictionary<string, object?> { [k["ccy"]] = ccy };
        if (day is not null || sendNullDay) values[k["報價日"]] = day;
        if (fx is not null) values[k["匯率"]] = fx;
        return await _admin.PostAsJsonAsync($"{Base}/modules/cm-quote/records", new { values });
    }

    [Fact]
    public async Task Required_NotFound_SaysWhatWasLookedUp()
    {
        await Open();
        await AddRate("EUR", "2026-12-01", 34m);
        var res = await Quote("USD", "2026-12-05");
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await res.Content.ReadAsStringAsync();
        body.Should().Contain("找不到USD在 2026-12-05 以前的匯率，請先在匯率表輸入，或在單上手動填寫");
    }

    [Fact]
    public async Task Required_DateBlank_SaysToFillTheDateFirst()
    {
        await Open();
        var res = await Quote("USD", day: null);
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain("要先填報價日，才查得到匯率；或在單上手動填寫匯率");
    }

    [Fact]
    public async Task Required_ManualValue_Saves()
    {
        await Open();
        (await Quote("USD", "2026-12-05", fx: 31.5m)).StatusCode.Should().Be(HttpStatusCode.Created);
        (await Quote("USD", day: null, fx: 31.5m)).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task Required_Found_FillsAndSaves()
    {
        await Open();
        await AddRate("USD", "2026-12-01", 31.8m);
        (await Quote("USD", "2026-12-05")).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    /// <summary>
    /// 預設今天的查表日期（txh 審查建議 5）：沒帶日期時先當成今天去查，存下的也是今天；明確送空白就是空白，
    /// 查表不能偷用今天（否則匯率和存下的日期對不上），條件同 RecordValueProcessor 的「沒提供才補預設值」。
    /// </summary>
    [Fact]
    public async Task DefaultToday_DateOmitted_LooksUpWithToday_DateSentAsNull_StaysBlankWithoutLookup()
    {
        await Open(required: false, defaultToday: true);
        await AddRate("USD", "2000-01-01", 31.8m);
        var k = await Keys("cm-quote");

        var omitted = await Quote("USD", day: null);
        omitted.StatusCode.Should().Be(HttpStatusCode.Created, await omitted.Content.ReadAsStringAsync());
        var values = (await JsonOf(omitted)).GetProperty("values");
        values.GetProperty(k["報價日"]).GetString().Should().NotBeNullOrEmpty("沒帶日期，補今天");
        values.GetProperty(k["匯率"]).GetDecimal().Should().Be(31.8m, "用今天查到匯率");

        var blank = await Quote("USD", day: null, sendNullDay: true);
        blank.StatusCode.Should().Be(HttpStatusCode.Created, await blank.Content.ReadAsStringAsync());
        values = (await JsonOf(blank)).GetProperty("values");
        (values.TryGetProperty(k["報價日"], out var day) && day.ValueKind != JsonValueKind.Null).Should().BeFalse("明確送空白，日期存空白");
        (values.TryGetProperty(k["匯率"], out var fx) && fx.ValueKind != JsonValueKind.Null).Should().BeFalse("日期空白，查表不帶值");
    }

    /// <summary>
    /// 預設今天的查表日期也要尊重受信任的系統輸入（txh codex 複審）：內部新增以系統身分送入使用者寫不了的日期（SystemKeys），
    /// 存下的是系統送的值，查表也要用它；系統明確送空白時同樣不補今天。否則查到的匯率和存下的日期對不上。
    /// </summary>
    [Fact]
    public async Task DefaultToday_SystemKeyDate_LooksUpWithTheSystemValue_SystemNull_StaysBlank()
    {
        await Open(required: false, defaultToday: true, readOnlyDay: true);
        await AddRate("USD", "2000-01-01", 31.8m);
        await AddRate("USD", "2021-06-01", 99m);
        var k = await Keys("cm-quote");

        async Task<Dictionary<string, JsonElement?>> SystemCreate(string? day)
        {
            using var scope = _app.Services.CreateScope();
            var mediator = scope.ServiceProvider.GetRequiredService<MediatR.IMediator>();
            using var acting = DynamicModules.Application.Common.Acting.ActingScope.Begin("admin");
            var result = await mediator.Send(new DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord.CreateRecordRequest(
                "cm-quote", new Dictionary<string, JsonElement?>
                {
                    [k["ccy"]] = JsonSerializer.SerializeToElement("USD"), [k["報價日"]] = JsonSerializer.SerializeToElement(day)
                }, SystemKeys: new HashSet<string> { k["報價日"] }));
            result.IsSuccess.Should().BeTrue(string.Join("；", result.Errors.SelectMany(e => e.Value)));
            return ((DynamicModules.Application.Dynamic.RecordService.Data.DynamicRecordResponse)result.Data!).Values;
        }

        var dated = await SystemCreate("2020-06-01");
        dated[k["報價日"]]!.Value.GetString().Should().Be("2020-06-01", "系統送的日期照存");
        dated[k["匯率"]]!.Value.GetDecimal().Should().Be(31.8m, "查表用系統送的日期，不是今天");

        var blank = await SystemCreate(null);
        (blank.GetValueOrDefault(k["報價日"]) is { ValueKind: not JsonValueKind.Null }).Should().BeFalse("系統明確送空白，日期存空白");
        (blank.GetValueOrDefault(k["匯率"]) is { ValueKind: not JsonValueKind.Null }).Should().BeFalse("日期空白，查表不帶值");
    }

    [Fact]
    public async Task NotRequired_NotFound_StaysEmptyWithoutError()
    {
        await Open(required: false);
        (await Quote("USD", "2026-12-05")).StatusCode.Should().Be(HttpStatusCode.Created);
        (await Quote("USD", day: null)).StatusCode.Should().Be(HttpStatusCode.Created);
    }
}
