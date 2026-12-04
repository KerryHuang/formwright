using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using L = DynamicModules.WebAPITests.Dynamic.AppTestPackagesLookup;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>記錄來源 origin 與列表依來源篩選（s2g1 C-13）。</summary>
[Trait("Category", "Postgres")]
public class RecordOriginTests : PartnerEventTestKit
{
    private long _x;

    /// <summary>夾具再加上分錄宣告與取消沖銷事件（只有這裡需要，不影響其他測試對 log 的修改刪除）。</summary>
    private static string DocWithReversal()
    {
        var doc = L.Node(L.DocApp());
        var log = doc["modules"]!.AsArray().Single(m => (string)m!["code"]! == "log")!;
        log["blocks"]![0]!["fields"]!.AsArray().Add(JsonNode.Parse(
            """{ "code": "reverses", "type": "reference", "label": { "zh-TW": "reverses" }, "config": { "readOnly": true, "refTarget": { "kind": "module", "key": "log" } } }"""));
        doc["ledgers"] = JsonNode.Parse("""[ { "module": "log", "reversalField": "log.reverses", "negate": ["log.qty"], "swap": [] } ]""");
        doc["events"]!.AsArray().Add(JsonNode.Parse($$"""
            { "code": "lk-doc-undo", "name": { "zh-TW": "取消沖銷" }, "active": true, "source": "doc",
              "trigger": { "on": "transition", "from": ["posted"], "to": "cancelled" },
              "effects": [ { "code": "undo", "kind": "reverse", "target": "log", "ofEvent": "{{L.PostEvent}}", "ofEffect": "post" } ] }
            """));
        return doc.ToJsonString();
    }

    private async Task SetupAsync()
    {
        await L.ImportBothAsync(Admin, doc: DocWithReversal());
        var name = await KeyAsync(L.Measure, "name");
        var a = Rows(L.Measure).Single(r => r.Values.GetProperty(name).GetString() == "甲").Id;
        _x = await CreateAsync(L.Thing, new() { ["name"] = "X", ["baseMeasure"] = a });
    }

    private async Task<(long Doc, List<long> Lines)> PostDocAsync(string no)
    {
        var doc = await CreateAsync(L.Doc, new() { ["no"] = no },
            new() { [L.Line] = [new() { ["thing"] = _x, ["qty"] = 1 }, new() { ["thing"] = _x, ["qty"] = 2 }] });
        (await SetStatusAsync(L.Doc, doc, "posted")).StatusCode.Should().Be(HttpStatusCode.OK);
        var lines = (await RecordAsync(doc)).GetProperty("details").GetProperty(L.Line).EnumerateArray()
            .Select(r => r.GetProperty("id").GetInt64()).Order().ToList();
        return (doc, lines);
    }

    private List<long> LogIds() => Rows(L.Log).Select(r => r.Id).Order().ToList();

    private async Task<JsonElement> OriginAsync(long id) => (await RecordAsync(id)).GetProperty("origin");

    private static void ShouldBe(JsonElement origin, long doc, string title, long line, int seq)
    {
        origin.GetProperty("readable").GetBoolean().Should().BeTrue();
        origin.GetProperty("moduleKey").GetString().Should().Be(L.Doc);
        origin.GetProperty("moduleName").GetString().Should().Be("doc");
        origin.GetProperty("recordId").GetInt64().Should().Be(doc);
        origin.GetProperty("title").GetString().Should().Be(title);
        origin.GetProperty("lineModuleKey").GetString().Should().Be(L.Line);
        origin.GetProperty("lineId").GetInt64().Should().Be(line);
        origin.GetProperty("lineSeq").GetInt32().Should().Be(seq);
    }

    [Fact]
    public async Task EventCreatedLog_HasOrigin_DocAndLine()
    {
        await SetupAsync();
        var (doc, lines) = await PostDocAsync("D1");
        var logs = LogIds();
        logs.Should().HaveCount(2);
        for (var i = 0; i < 2; i++) ShouldBe(await OriginAsync(logs[i]), doc, "D1", lines[i], i + 1);
    }

    [Fact]
    public async Task ReaderCannotReadDoc_ReadableFalseOnly()
    {
        await SetupAsync();
        await PostDocAsync("D1");
        Grant(L.Log);
        var res = await App.AsUser("sales01").GetAsync($"{Base}/records/{LogIds()[0]}");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var origin = (await JsonOf(res)).GetProperty("origin");
        origin.GetProperty("readable").GetBoolean().Should().BeFalse();
        origin.EnumerateObject().Where(p => p.Value.ValueKind != JsonValueKind.Null).Select(p => p.Name).Should().Equal("readable");
    }

    [Fact]
    public async Task ManualLog_NoOrigin()
    {
        await SetupAsync();
        var id = await CreateAsync(L.Log, new() { ["docNo"] = "手動" });
        var record = await RecordAsync(id);
        (record.TryGetProperty("origin", out var origin) && origin.ValueKind != JsonValueKind.Null).Should().BeFalse();
    }

    [Fact]
    public async Task List_FilterByOrigin()
    {
        await SetupAsync();
        var (first, _) = await PostDocAsync("D1");
        var firstLogs = LogIds();
        await PostDocAsync("D2");
        var body = await JsonOf(await Admin.GetAsync($"{Base}/modules/{L.Log}/records/paged?origin={first}&pagesSize=50"));
        body.GetProperty("items").EnumerateArray().Select(r => r.GetProperty("id").GetInt64()).Order().Should().Equal(firstLogs);
        var bad = await Admin.GetAsync($"{Base}/modules/{L.Log}/records/paged?origin=abc");
        bad.StatusCode.Should().Be(HttpStatusCode.BadRequest, await bad.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ReversalCreated_OriginIsSameDocAndLine()
    {
        await SetupAsync();
        var (doc, lines) = await PostDocAsync("D1");
        var originals = LogIds();
        (await SetStatusAsync(L.Doc, doc, "cancelled")).StatusCode.Should().Be(HttpStatusCode.OK);
        var reversals = LogIds().Except(originals).ToList();
        reversals.Should().HaveCount(2);
        for (var i = 0; i < 2; i++) ShouldBe(await OriginAsync(reversals[i]), doc, "D1", lines[i], i + 1);
    }

    [Fact]
    public async Task List_FilterByUnreadableOrigin_SameAsMissing_Empty()
    {
        await SetupAsync();
        var (first, _) = await PostDocAsync("D1");
        Grant(L.Log);   // 看得到 log，看不到 doc
        var reader = App.AsUser("sales01");

        async Task<string> ListAsync(long origin)
        {
            var res = await reader.GetAsync($"{Base}/modules/{L.Log}/records/paged?origin={origin}&pagesSize=50");
            res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
            var body = await JsonOf(res);
            return $"{body.GetProperty("items").GetArrayLength()}/{body.GetProperty("totalCount").GetInt32()}";
        }

        (await ListAsync(first)).Should().Be("0/0");
        (await ListAsync(999999)).Should().Be("0/0");
    }
}
