using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>T-IM02c：匯入時警告整份一起問（檢查與佔用守衛），帶 X-Acknowledge 重送才寫入（im1 設計 §5.8）。</summary>
public sealed partial class AllocationCoreTests
{
    private async Task<(HttpStatusCode Status, JsonElement Body)> ImportAsync(string module, string? acknowledge, params string[] lines)
    {
        return await SendImportAsync(module, acknowledge, null, lines);
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> SendImportAsync(string module, string? acknowledge, string? key, string[] lines)
    {
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(string.Join("\r\n", lines) + "\r\n"));
        file.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
        var req = new HttpRequestMessage(HttpMethod.Post, $"{Base}/modules/{module}/import?commit=true")
        {
            Content = new MultipartFormDataContent { { file, "file", "import.csv" } }
        };
        if (acknowledge is not null) req.Headers.Add("X-Acknowledge", acknowledge);
        if (key is not null) req.Headers.Add("Idempotency-Key", key);
        var res = await _admin.SendAsync(req);
        return (res.StatusCode, await JsonOf(res));
    }

    private async Task<int> CountAsync(string module) =>
        (await JsonOf(await _admin.GetAsync($"{Base}/modules/{module}/records/light"))).GetProperty("total").GetInt32();

    private static int[] WarnedLines(JsonElement body) =>
        [.. body.GetProperty("params").GetProperty("warningRows").EnumerateArray().Select(r => r.GetProperty("line").GetInt32())];

    private static string Warnings(JsonElement body) => body.GetProperty("params").GetProperty("warnings").GetString()!;

    [Fact]
    public async Task TIM02c_Import_CheckWarnings_ListedOnce_ThenAcknowledged()
    {
        await SetupAsync();
        string[] file = ["物件,數量", "測試物件,1", "測試物件,60", "測試物件,2", "測試物件,70"];

        var (status, body) = await ImportAsync(Doc, null, file);
        status.Should().Be(HttpStatusCode.Conflict, body.ToString());
        Warnings(body).Should().Be("tal-large");
        WarnedLines(body).Should().Equal(3, 5);
        (await CountAsync(Doc)).Should().Be(0);

        (await ImportAsync(Doc, "other-check", file)).Status.Should().Be(HttpStatusCode.Conflict, "只確認了別的警告");
        var (ok, saved) = await ImportAsync(Doc, "tal-large", file);
        ok.Should().Be(HttpStatusCode.OK, saved.ToString());
        (await CountAsync(Doc)).Should().Be(4);
    }

    /// <summary>T-IM02：同一份檔案、同一把鍵同時送好幾次，只匯入一次，每個回應都是那一次的結果。</summary>
    [Fact]
    public async Task TIM02_Import_ConcurrentResends_SameKey_ImportOnce()
    {
        await SetupAsync();
        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => SendImportAsync(Doc, null, "im1-same-key-0001", ["物件,數量", "測試物件,1", "測試物件,2"])));

        responses.Should().OnlyContain(r => r.Status == HttpStatusCode.OK && r.Body.GetProperty("created").GetInt32() == 2);
        (await CountAsync(Doc)).Should().Be(2);
    }

    [Fact]
    public async Task TIM02c_Import_SameWarningOnCreateAndTransition_ListedOncePerRow()
    {
        var thing = await SetupAsync();
        await CreateAsync(Stock, ("物件", thing), ("數量", 100), ("說明", "進貨"));

        var (status, body) = await ImportAsync(Doc, null, "物件,數量,狀態", "測試物件,60,已送出");
        status.Should().Be(HttpStatusCode.Conflict, body.ToString());
        WarnedLines(body).Should().Equal(2);

        var (ok, saved) = await ImportAsync(Doc, "tal-large", "物件,數量,狀態", "測試物件,60,已送出");
        ok.Should().Be(HttpStatusCode.OK, saved.ToString());
        (await AvailableAsync(thing)).Should().Be(50m, "轉移事件照常保留 60");
    }

    [Fact]
    public async Task TIM02c_Import_AllocationAndCheckWarningsTogether_OneConfirmation()
    {
        var thing = await SetupAsync(Package.Replace("\"checks\": [", """
            "checks": [ { "code": "tal-big-out", "name": { "zh-TW": "大量領用" }, "active": true, "module": "a-stock", "severity": "warn",
              "groupBy": ["a-stock.thing"], "function": "count", "field": null,
              "where": { "all": [ { "field": "a-stock.qty", "op": "lt", "value": -11 } ] },
              "assert": { "op": "lte", "limit": { "const": 0 } }, "message": { "zh-TW": "一次領用超過 11，請確認" } },
            """));
        (await SendDocAsync(await CreateAsync(Doc, ("物件", thing), ("數量", 4)))).StatusCode.Should().Be(HttpStatusCode.OK);

        // 佔用守衛：第 3、5 行各用掉別人保留的量
        string[] guarded = ["物件,數量,說明", "測試物件,1,a", "測試物件,-8,b", "測試物件,10,c", "測試物件,-10,d"];
        var (status, body) = await ImportAsync(Stock, null, guarded);
        status.Should().Be(HttpStatusCode.Conflict, body.ToString());
        Warnings(body).Should().Be($"allocation:{Hold}");
        WarnedLines(body).Should().Equal(3, 5);
        (await CountAsync(Stock)).Should().Be(1);

        // 同一份檔案同時命中檢查與佔用：兩個鍵一次列出
        string[] both = ["物件,數量,說明", "測試物件,-8,a", "測試物件,10,b", "測試物件,-12,c"];
        (status, body) = await ImportAsync(Stock, null, both);
        status.Should().Be(HttpStatusCode.Conflict, body.ToString());
        Warnings(body).Split(',').Should().BeEquivalentTo($"allocation:{Hold}", "tal-big-out");
        (await ImportAsync(Stock, $"allocation:{Hold}", both)).Status.Should().Be(HttpStatusCode.Conflict, "還有一個沒確認");
        var (ok, saved) = await ImportAsync(Stock, Warnings(body), both);
        ok.Should().Be(HttpStatusCode.OK, saved.ToString());
        (await CountAsync(Stock)).Should().Be(4);
    }
}
