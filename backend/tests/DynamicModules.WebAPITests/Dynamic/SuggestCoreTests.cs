using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s2g5 C-06 依序建議（T-G43 核心部分、T-G60）：不開內建積木包。存量依〔物件, 地點, 批〕加總，批依到期日、再依首次日期排序，
/// 到期日早於今天的批不計入（排除條件 before today）。核心不認得「效期」：排序鍵與排除條件都是套件宣告的欄位。全部虛構。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class SuggestCoreTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private const string Thing = "tsg-thing", Place = "tsg-place", Batch = "tsg-batch", Stock = "tsg-stock", Hold = "tsg-hold";
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public SuggestCoreTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private const string Package = $$"""
        {
          "format": "formwright-app", "formatVersion": 22,
          "manifest": { "id": "test-suggest", "version": "1.0.0", "name": { "zh-TW": "依序建議（測試）" } },
          "groups": [],
          "modules": [
            { "code": "g-thing", "key": "{{Thing}}", "name": { "zh-TW": "物件" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "name", "type": "text", "label": { "zh-TW": "名稱" }, "config": { "required": true } } ] } ] },
            { "code": "g-place", "key": "{{Place}}", "name": { "zh-TW": "地點" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "name", "type": "text", "label": { "zh-TW": "名稱" }, "config": { "required": true } } ] } ] },
            { "code": "g-batch", "key": "{{Batch}}", "name": { "zh-TW": "批" }, "kind": "standalone", "titleField": "code",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "code", "type": "text", "label": { "zh-TW": "代號" }, "config": { "required": true } },
                { "code": "until", "type": "date", "label": { "zh-TW": "到期日" }, "config": {} },
                { "code": "first", "type": "date", "label": { "zh-TW": "首次日期" }, "config": {} } ] } ] },
            { "code": "g-stock", "key": "{{Stock}}", "name": { "zh-TW": "存量" }, "kind": "standalone", "titleField": "note",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "thing", "type": "reference", "label": { "zh-TW": "物件" },
                  "config": { "refTarget": { "kind": "module", "key": "g-thing" }, "required": true, "isFilterable": true } },
                { "code": "place", "type": "reference", "label": { "zh-TW": "地點" },
                  "config": { "refTarget": { "kind": "module", "key": "g-place" }, "required": true, "isFilterable": true } },
                { "code": "batch", "type": "reference", "label": { "zh-TW": "批" },
                  "config": { "refTarget": { "kind": "module", "key": "g-batch" }, "isFilterable": true } },
                { "code": "qty", "type": "decimal", "label": { "zh-TW": "數量" }, "config": { "scale": 3, "required": true, "isFilterable": true } },
                { "code": "note", "type": "text", "label": { "zh-TW": "說明" }, "config": {} },
                { "code": "reverses", "type": "reference", "label": { "zh-TW": "沖銷" },
                  "config": { "readOnly": true, "refTarget": { "kind": "module", "key": "g-stock" } } } ] } ] },
            { "code": "g-hold", "key": "{{Hold}}", "name": { "zh-TW": "保留" }, "kind": "standalone", "titleField": "note",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "thing", "type": "reference", "label": { "zh-TW": "物件" },
                  "config": { "refTarget": { "kind": "module", "key": "g-thing" }, "isFilterable": true } },
                { "code": "place", "type": "reference", "label": { "zh-TW": "地點" },
                  "config": { "refTarget": { "kind": "module", "key": "g-place" }, "isFilterable": true } },
                { "code": "qty", "type": "decimal", "label": { "zh-TW": "數量" }, "config": { "scale": 3, "required": true, "isFilterable": true } },
                { "code": "note", "type": "text", "label": { "zh-TW": "說明" }, "config": {} },
                { "code": "reverses", "type": "reference", "label": { "zh-TW": "沖銷" },
                  "config": { "readOnly": true, "refTarget": { "kind": "module", "key": "g-hold" } } } ] } ] }
          ],
          "ledgers": [
            { "module": "g-stock", "reversalField": "g-stock.reverses", "negate": ["g-stock.qty"], "swap": [],
              "balance": { "qty": "g-stock.qty", "dims": ["g-stock.thing", "g-stock.place", "g-stock.batch"],
                "suggest": { "order": [ { "via": "g-stock.batch", "field": "g-batch.until" }, { "via": "g-stock.batch", "field": "g-batch.first" } ] },
                "exclude": [ { "code": "past", "name": { "zh-TW": "已到期" }, "active": true, "via": "g-stock.batch", "field": "g-batch.until", "before": "today" } ] } },
            { "module": "g-hold", "reversalField": "g-hold.reverses", "negate": ["g-hold.qty"], "swap": [],
              "allocation": { "of": "g-stock", "qty": "g-hold.qty", "dims": ["g-hold.thing", "g-hold.place"], "guard": { "severity": "warn" } } } ]
        }
        """;

    private static async Task<string> Body(HttpResponseMessage res) => SalesRig.Text(await res.Content.ReadAsStringAsync());

    private async Task<long> CreateAsync(string module, params (string Label, object? Value)[] values)
    {
        var keys = await FieldsByLabel(_admin, module);
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{module}/records",
            new { values = values.Where(v => v.Value is not null).ToDictionary(v => keys[v.Label], v => v.Value) });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await Body(res));
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    private static string Day(int offset) => DateTime.Today.AddDays(offset).ToString("yyyy-MM-dd");

    private async Task<(long Thing, long Place)> SetupAsync()
    {
        var imported = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(Package, Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await Body(imported));
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/test-suggest/open", new { groupMap = new Dictionary<string, object>() });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await Body(opened));
        return (await CreateAsync(Thing, ("名稱", "物件甲")), await CreateAsync(Place, ("名稱", "地點甲")));
    }

    private async Task<long> BatchAsync(string code, int? until, int first) =>
        await CreateAsync(Batch, ("代號", code), ("到期日", until is { } u ? Day(u) : null), ("首次日期", Day(first)));

    private async Task StockAsync(long thing, long place, long? batch, decimal qty) =>
        await CreateAsync(Stock, ("物件", thing), ("地點", place), ("批", batch), ("數量", qty), ("說明", "入"));

    private async Task<List<(string? Title, decimal Qty)>> SuggestAsync(long thing, long place, decimal qty)
    {
        var res = await _admin.GetAsync($"{Base}/balances/{Stock}/suggest?dims={thing},{place}&qty={qty}");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await Body(res));
        return (await JsonOf(res)).GetProperty("rows").EnumerateArray()
            .Select(r => (r.TryGetProperty("dim", out var d) && d.ValueKind == JsonValueKind.Object ? d.GetProperty("title").GetString() : null, r.GetProperty("qty").GetDecimal()))
            .ToList();
    }

    [Fact]
    public async Task Suggest_EarlierUntilFirst_FillsUpToNeed()   // T-G43 步驟 1
    {
        var (thing, place) = await SetupAsync();
        var l1 = await BatchAsync("L1", 30, -10);
        var l2 = await BatchAsync("L2", 90, -20);
        await StockAsync(thing, place, l2, 80);
        await StockAsync(thing, place, l1, 60);
        (await SuggestAsync(thing, place, 100)).Should().Equal(("L1", 60m), ("L2", 40m));
    }

    [Fact]
    public async Task Suggest_SameUntil_OrderedBySecondKey_BlankUntilAndBlankBatchLast()   // T-G43 步驟 2
    {
        var (thing, place) = await SetupAsync();
        var late = await BatchAsync("B-late", 30, -1);
        var early = await BatchAsync("B-early", 30, -9);
        var open = await BatchAsync("B-open", null, -30);
        await StockAsync(thing, place, late, 10);
        await StockAsync(thing, place, open, 10);
        await StockAsync(thing, place, null, 10);
        await StockAsync(thing, place, early, 10);
        (await SuggestAsync(thing, place, 100)).Select(r => r.Title).Should().Equal("B-early", "B-late", "B-open", null);
    }

    [Fact]
    public async Task Suggest_PastUntil_Excluded_ZeroStockSkipped()
    {
        var (thing, place) = await SetupAsync();
        var past = await BatchAsync("B-past", -1, -40);
        var used = await BatchAsync("B-used", 10, -30);
        var ok = await BatchAsync("B-ok", 20, -20);
        await StockAsync(thing, place, past, 30);
        await StockAsync(thing, place, used, 5);
        await StockAsync(thing, place, used, -5);
        await StockAsync(thing, place, ok, 7);
        (await SuggestAsync(thing, place, 50)).Should().Equal(("B-ok", 7m));
    }

    [Fact]
    public async Task Suggest_NotDeclared_404_WrongDims_400()
    {
        var (thing, place) = await SetupAsync();
        (await _admin.GetAsync($"{Base}/balances/{Thing}/suggest?dims={thing},{place}&qty=1")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _admin.GetAsync($"{Base}/balances/{Stock}/suggest?dims={thing}&qty=1")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Export_KeepsSuggestAndBefore_WithoutEq_Format21Rejected()
    {
        await SetupAsync();
        var res = await _admin.GetAsync($"{Apps}/test-suggest/export");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await Body(res));
        var balance = (await JsonOf(res)).GetProperty("ledgers")[0].GetProperty("balance");
        balance.GetProperty("suggest").GetProperty("order").GetArrayLength().Should().Be(2);
        var exclude = balance.GetProperty("exclude")[0];
        exclude.GetProperty("before").GetString().Should().Be("today");
        exclude.TryGetProperty("eq", out _).Should().BeFalse();

        var old = Package.Replace("\"formatVersion\": 22", "\"formatVersion\": 21").Replace("test-suggest", "test-suggest-old");
        var rejected = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(old, Encoding.UTF8, "application/json"));
        rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var text = await Body(rejected);
        text.Should().Contain("suggest").And.Contain("before");
    }

    [Fact]
    public async Task Allocation_FewerDimsThanBalance_AvailabilitySumsBatches_PastExcluded()   // 佔用不綁最後一個維度（s2g5 D-98）
    {
        var (thing, place) = await SetupAsync();
        var past = await BatchAsync("B-past", -1, -40);
        var ok = await BatchAsync("B-ok", 20, -20);
        await StockAsync(thing, place, past, 30);
        await StockAsync(thing, place, ok, 12);
        await StockAsync(thing, place, null, 3);
        await CreateAsync(Hold, ("物件", thing), ("地點", place), ("數量", 5m), ("說明", "保留"));
        var available = await JsonOf(await _admin.GetAsync($"{Base}/allocations/{Hold}/available?dims={thing},{place}"));
        available.GetProperty("available").GetDecimal().Should().Be(10m);   // 12＋3－5，已到期的 30 不計
        available.GetProperty("dims").EnumerateArray().Select(d => d.GetProperty("title").GetString()).Should().Equal("物件甲", "地點甲");   // #251
        var blank = await JsonOf(await _admin.GetAsync($"{Base}/allocations/{Hold}/available?dims={thing},"));
        blank.GetProperty("dims")[1].ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null, "沒指定的維度保留位置");
        var report = await JsonOf(await _admin.GetAsync($"{Base}/allocations/{Hold}/availability"));
        report.GetProperty("dimLabels").GetArrayLength().Should().Be(2);
        var row = report.GetProperty("rows").EnumerateArray().Single();
        row.GetProperty("onHand").GetDecimal().Should().Be(15m);
        row.GetProperty("excluded").GetDecimal().Should().Be(30m);
        row.GetProperty("allocated").GetDecimal().Should().Be(5m);
    }

    private async Task<long> FieldIdAsync(string module, string label) =>
        (await JsonOf(await _admin.GetAsync($"{Base}/modules/{module}"))).GetProperty("blocks").EnumerateArray()
            .SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == label).GetProperty("id").GetInt64();

    private async Task GrantSalesAsync(string module, params (long FieldId, string Access)[] fields)
    {
        var res = await _admin.PutAsJsonAsync($"{Base}/modules/{module}/permissions", new
        {
            groups = new[] { new { groupId = DashboardTestKit.GroupId(_app, "sales"),
                privileges = new { read = true, add = true, edit = true, delete = true, printExport = true, pricing = true, approve = false }, scope = "all" } },
            users = Array.Empty<object>(),
            fields = fields.Select(f => new { fieldId = f.FieldId, groupId = DashboardTestKit.GroupId(_app, "sales"), access = f.Access }).ToArray(),
            options = Array.Empty<object>()
        });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await Body(res));
    }

    /// <summary>
    /// 審查 R2：非管理員 sales01 讀得到存量，但候選批的排序欄位（到期日）被隱藏、或讀不到批模組時，建議回 403 AvailabilityRestricted，
    /// 不能用看不到的欄位排好順序再只遮標題。全部看得到時照常建議。
    /// </summary>
    [Fact]
    public async Task R2_NonAdmin_OrderFieldHiddenOrCandidatesUnreadable_Restricted()
    {
        var (thing, place) = await SetupAsync();
        await StockAsync(thing, place, await BatchAsync("L1", 30, -10), 5);
        await StockAsync(thing, place, await BatchAsync("L2", 60, -20), 5);
        await GrantSalesAsync(Stock);
        await GrantSalesAsync(Thing);
        await GrantSalesAsync(Place);
        var sales = _app.AsUser("sales01");
        var url = $"{Base}/balances/{Stock}/suggest?dims={thing},{place}&qty=6";

        var noBatchRead = await sales.GetAsync(url);
        noBatchRead.StatusCode.Should().Be(HttpStatusCode.Forbidden, await Body(noBatchRead));
        (await Body(noBatchRead)).Should().Contain("AvailabilityRestricted");

        await GrantSalesAsync(Batch);
        var ok = await sales.GetAsync(url);
        ok.StatusCode.Should().Be(HttpStatusCode.OK, await Body(ok));

        await GrantSalesAsync(Batch, (await FieldIdAsync(Batch, "到期日"), "hidden"));
        var hidden = await sales.GetAsync(url);
        hidden.StatusCode.Should().Be(HttpStatusCode.Forbidden, await Body(hidden));
        (await Body(hidden)).Should().Contain("AvailabilityRestricted");
    }

    /// <summary>#251：第一個維度看得到、第二個看不到時整個 403（D-58），不回 dims，也不透露那筆的名稱或 Id。</summary>
    [Fact]
    public async Task T251_SecondDimUnreadable_403_NoDimsNameOrId()
    {
        var (thing, place) = await SetupAsync();
        await StockAsync(thing, place, null, 5);
        await GrantSalesAsync(Stock);
        await GrantSalesAsync(Hold);
        await GrantSalesAsync(Thing);
        var sales = _app.AsUser("sales01");

        var first = await sales.GetAsync($"{Base}/allocations/{Hold}/available?dims={thing},");
        first.StatusCode.Should().Be(HttpStatusCode.OK, await Body(first));

        var both = await sales.GetAsync($"{Base}/allocations/{Hold}/available?dims={thing},{place}");
        var body = await Body(both);
        both.StatusCode.Should().Be(HttpStatusCode.Forbidden, body);
        body.Should().NotContain("dims").And.NotContain("地點甲");
        body.Should().NotMatchRegex($@"""id""\s*:\s*{place}\b");
    }

    /// <summary>審查 R8：排除條件的成立前提 ref 不是參照欄位（批的代號是文字），安裝時 400，訊息指出成立前提；不靜默略過。</summary>
    [Fact]
    public async Task R8_OnlyIf_RefNotReference_Rejected()
    {
        var json = Package.Replace("\"before\": \"today\" }",
            "\"before\": \"today\", \"onlyIf\": { \"ref\": \"g-batch.code\", \"field\": \"g-thing.name\", \"eq\": true } }");
        json.Should().Contain("onlyIf");
        var imported = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(json, Encoding.UTF8, "application/json"));
        var body = await Body(imported);
        if (imported.StatusCode == HttpStatusCode.Created)
        {
            var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/test-suggest/open", new { groupMap = new Dictionary<string, object>() });
            body = await Body(opened);
            opened.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        }
        else imported.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("成立前提");
    }

    /// <summary>審查 R12：只被 suggest.order 引用的欄位（首次日期）不能停用。</summary>
    [Fact]
    public async Task R12_SuggestOrderField_CannotBeDeactivated()
    {
        await SetupAsync();
        var res = await _admin.PutAsJsonAsync($"{Base}/fields/{await FieldIdAsync(Batch, "首次日期")}/status", new { status = "Inactive" });
        var body = await Body(res);
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        body.Should().Contain("LedgerFieldInUse");
    }

    /// <summary>審查 R16：單維度餘額（只有批）的 suggest 不帶 dims 也能呼叫；dims 帶了格式錯的值照樣拒絕。</summary>
    [Fact]
    public async Task R16_SingleDimSuggest_NoDims_Works_BadDimsRejected()
    {
        var json = Package.Replace("\"dims\": [\"g-stock.thing\", \"g-stock.place\", \"g-stock.batch\"]", "\"dims\": [\"g-stock.batch\"]");
        json = json[..json.LastIndexOf(',', json.IndexOf("{ \"module\": \"g-hold\"", StringComparison.Ordinal))] + " ]\n}\n";
        json.Should().Contain("\"dims\": [\"g-stock.batch\"]").And.NotContain("\"allocation\"");
        var imported = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(json, Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await Body(imported));
        (await _admin.PostAsJsonAsync($"{Apps}/packages/test-suggest/open", new { groupMap = new Dictionary<string, object>() }))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        var thing = await CreateAsync(Thing, ("名稱", "物件甲"));
        var place = await CreateAsync(Place, ("名稱", "地點甲"));
        await StockAsync(thing, place, await BatchAsync("L1", 30, -10), 5);

        var res = await _admin.GetAsync($"{Base}/balances/{Stock}/suggest?qty=3");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await Body(res));
        (await JsonOf(res)).GetProperty("suggested").GetDecimal().Should().Be(3m);
        (await _admin.GetAsync($"{Base}/balances/{Stock}/suggest?dims=&qty=3")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _admin.GetAsync($"{Base}/balances/{Stock}/suggest?dims=x&qty=3")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    /// <summary>
    /// 審查 R6：同一本存量有兩本保留帳，先列出的只到〔物件〕、後面的到〔物件, 地點〕且設 block。地點甲現有 10 且被深層保留 10、
    /// 地點乙現有 100；從地點甲扣 1 時，深層可用量變成 −1，要被擋下（不能只驗物件總量）。
    /// </summary>
    [Fact]
    public async Task R6_MixedDepthAllocations_DeepShortage_Blocked()
    {
        // 原始碼在 Windows 以 CRLF checkout 時常數也是 CRLF，下方依 LF 比對的替換會落空（#267）。
        var json = Package.ReplaceLineEndings("\n")
            .Replace("\"guard\": { \"severity\": \"warn\" }", "\"guard\": { \"severity\": \"block\" }")
            .Replace("{ \"module\": \"g-hold\", ", """
                { "module": "g-hold0", "reversalField": "g-hold0.reverses", "negate": ["g-hold0.qty"], "swap": [],
                  "allocation": { "of": "g-stock", "qty": "g-hold0.qty", "dims": ["g-hold0.thing"], "guard": { "severity": "warn" } } },
                { "module": "g-hold", 
                """.TrimEnd('\n', ' ') + " ")
            .Replace("\n  ],\n  \"ledgers\"", """
                ,
                    { "code": "g-hold0", "key": "tsg-hold0", "name": { "zh-TW": "總保留" }, "kind": "standalone", "titleField": "note",
                      "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                        { "code": "thing", "type": "reference", "label": { "zh-TW": "物件" },
                          "config": { "refTarget": { "kind": "module", "key": "g-thing" }, "isFilterable": true } },
                        { "code": "qty", "type": "decimal", "label": { "zh-TW": "數量" }, "config": { "scale": 3, "required": true, "isFilterable": true } },
                        { "code": "note", "type": "text", "label": { "zh-TW": "說明" }, "config": {} },
                        { "code": "reverses", "type": "reference", "label": { "zh-TW": "沖銷" },
                          "config": { "readOnly": true, "refTarget": { "kind": "module", "key": "g-hold0" } } } ] } ] }
                  ],
                  "ledgers"
                """.TrimEnd('\n', ' ').Insert(0, "\n"));
        json.Should().Contain("\"g-hold0\"").And.Contain("tsg-hold0").And.Contain("\"severity\": \"block\"");
        var imported = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(json, Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await Body(imported));
        (await _admin.PostAsJsonAsync($"{Apps}/packages/test-suggest/open", new { groupMap = new Dictionary<string, object>() }))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        var thing = await CreateAsync(Thing, ("名稱", "物件甲"));
        var w1 = await CreateAsync(Place, ("名稱", "地點甲"));
        var w2 = await CreateAsync(Place, ("名稱", "地點乙"));
        await StockAsync(thing, w1, null, 10);
        await StockAsync(thing, w2, null, 100);
        await CreateAsync(Hold, ("物件", thing), ("地點", w1), ("數量", 10m), ("說明", "保留"));

        var keys = await FieldsByLabel(_admin, Stock);
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{Stock}/records", new
        {
            values = new Dictionary<string, object> { [keys["物件"]] = thing, [keys["地點"]] = w1, [keys["數量"]] = -1m, [keys["說明"]] = "出" }
        });
        var body = await Body(res);
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        body.Should().Contain("AllocationGuardBlocked");
    }

    /// <summary>審查 R15：設計器保存流水帳——沒帶 suggest 保留、帶相同的照存、帶不同的（desc 改 true）400 LedgerSuggestLocked，設定不變。</summary>
    [Fact]
    public async Task R15_DesignerSave_SuggestOmittedKept_SameOk_ChangedRejected()
    {
        await SetupAsync();
        var url = $"{Base}/modules/{Stock}/ledger";
        var ledger = await JsonOf(await _admin.GetAsync(url));
        var balance = System.Text.Json.Nodes.JsonNode.Parse(ledger.GetProperty("balance").GetRawText())!;
        object Body(System.Text.Json.Nodes.JsonNode? b) => new
        {
            reversalFieldId = ledger.GetProperty("reversalFieldId").GetInt64(),
            negate = ledger.GetProperty("negate").EnumerateArray().Select(x => x.GetInt64()).ToArray(),
            swap = Array.Empty<long[]>(), confirmFreeze = false, balance = b
        };

        var omitted = await _admin.PutAsJsonAsync(url, Body(null));
        omitted.StatusCode.Should().Be(HttpStatusCode.OK, await omitted.Content.ReadAsStringAsync());
        var same = await _admin.PutAsJsonAsync(url, Body(balance));
        same.StatusCode.Should().Be(HttpStatusCode.OK, await same.Content.ReadAsStringAsync());

        var changed = balance.DeepClone();
        changed["suggest"]!["order"]![0]!["desc"] = true;
        var rejected = await _admin.PutAsJsonAsync(url, Body(changed));
        var text = await rejected.Content.ReadAsStringAsync();
        rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
        text.Should().Contain("建議排序由積木包定義");
        (await JsonOf(await _admin.GetAsync(url))).GetProperty("balance").GetProperty("suggest").GetRawText()
            .Should().Be(ledger.GetProperty("balance").GetProperty("suggest").GetRawText(), "設定不變");
    }
}
