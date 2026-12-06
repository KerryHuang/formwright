using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s2g5 C-05 子表 schema 與分配描述（前端批號分配抽屜用）：表頭 schema 的明細帶 details（子表欄位與規則）與 allocation
/// （彙總欄位、應分配量、依序建議的呼叫方式，全部由既有定義推得）。權限照 D-113 以根表頭解析、欄位例外看子表模組；
/// 非管理員反例：欄位隱藏時欄位與依賴它的描述都不出現、沒有表頭讀取權時整份不給。
/// 套件 test-sl-schema：單據 → 明細 → 分配，加物件、地點、批與存量分錄（依序建議）。不開內建積木包，全部虛構。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class SubLineSchemaTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private const string Doc = "tss-doc", Line = "tss-line", Alloc = "tss-alloc", Stock = "tss-stock";
    private readonly TestApp _app = new();
    private readonly HttpClient _admin, _sales;

    public SubLineSchemaTests()
    {
        _admin = _app.AsUser();
        _sales = _app.AsUser("sales01");
    }

    public void Dispose() => _app.Dispose();

    private static string Package(bool eventActive = true) => $$"""
        {
          "format": "formwright-app", "formatVersion": 22,
          "manifest": { "id": "test-sl-schema", "version": "1.0.0", "name": { "zh-TW": "子表 schema（測試）" } },
          "groups": [],
          "modules": [
            { "code": "s-thing", "key": "tss-thing", "name": { "zh-TW": "物件" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "name", "type": "text", "label": { "zh-TW": "名稱" }, "config": { "required": true } } ] } ] },
            { "code": "s-place", "key": "tss-place", "name": { "zh-TW": "地點" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "name", "type": "text", "label": { "zh-TW": "名稱" }, "config": { "required": true } } ] } ] },
            { "code": "s-batch", "key": "tss-batch", "name": { "zh-TW": "批" }, "kind": "standalone", "titleField": "code",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "code", "type": "text", "label": { "zh-TW": "代號" }, "config": { "required": true } },
                { "code": "until", "type": "date", "label": { "zh-TW": "到期日" }, "config": {} } ] } ] },
            { "code": "s-stock", "key": "{{Stock}}", "name": { "zh-TW": "存量" }, "kind": "standalone", "titleField": "note",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "thing", "type": "reference", "label": { "zh-TW": "物件" }, "config": { "refTarget": { "kind": "module", "key": "s-thing" }, "required": true, "isFilterable": true } },
                { "code": "place", "type": "reference", "label": { "zh-TW": "地點" }, "config": { "refTarget": { "kind": "module", "key": "s-place" }, "required": true, "isFilterable": true } },
                { "code": "batch", "type": "reference", "label": { "zh-TW": "批" }, "config": { "refTarget": { "kind": "module", "key": "s-batch" }, "isFilterable": true } },
                { "code": "qty", "type": "decimal", "label": { "zh-TW": "數量" }, "config": { "scale": 3, "required": true, "isFilterable": true } },
                { "code": "note", "type": "text", "label": { "zh-TW": "說明" }, "config": {} },
                { "code": "reverses", "type": "reference", "label": { "zh-TW": "沖銷" }, "config": { "readOnly": true, "refTarget": { "kind": "module", "key": "s-stock" } } } ] } ] },
            { "code": "s-doc", "key": "{{Doc}}", "name": { "zh-TW": "單據" }, "kind": "standalone", "titleField": "no",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "no", "type": "text", "label": { "zh-TW": "單號" }, "config": { "required": true } },
                { "code": "place", "type": "reference", "label": { "zh-TW": "出貨地點" }, "config": { "refTarget": { "kind": "module", "key": "s-place" } } },
                { "code": "status", "type": "enum", "label": { "zh-TW": "狀態" },
                  "options": [ { "code": "draft", "label": { "zh-TW": "草稿" }, "color": null },
                               { "code": "posted", "label": { "zh-TW": "已過帳" }, "color": null } ],
                  "config": { "defaultValue": "opt_draft", "required": true } } ] } ] },
            { "code": "s-line", "key": "{{Line}}", "name": { "zh-TW": "明細" }, "kind": "standalone", "titleField": "seq",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "doc", "type": "reference", "label": { "zh-TW": "單據" }, "config": { "relation": "detail", "refTarget": { "kind": "module", "key": "s-doc" } } },
                { "code": "seq", "type": "autonumber", "label": { "zh-TW": "項次" }, "config": { "format": "{0}", "scope": "parent" } },
                { "code": "thing", "type": "reference", "label": { "zh-TW": "品項" }, "config": { "refTarget": { "kind": "module", "key": "s-thing" } } },
                { "code": "qty", "type": "decimal", "label": { "zh-TW": "數量" }, "config": { "scale": 3, "required": true } },
                { "code": "allocQty", "type": "rollup", "label": { "zh-TW": "已分配" },
                  "config": { "rollup": { "sourceField": "s-alloc.line", "function": "sum", "aggregateField": "s-alloc.qty" } } } ] } ] },
            { "code": "s-alloc", "key": "{{Alloc}}", "name": { "zh-TW": "分配" }, "kind": "standalone", "titleField": "seq",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "line", "type": "reference", "label": { "zh-TW": "明細" }, "config": { "relation": "detail", "refTarget": { "kind": "module", "key": "s-line" } } },
                { "code": "seq", "type": "autonumber", "label": { "zh-TW": "分配項次" }, "config": { "format": "{0}", "scope": "parent" } },
                { "code": "batch", "type": "reference", "label": { "zh-TW": "批" }, "config": { "refTarget": { "kind": "module", "key": "s-batch" } } },
                { "code": "qty", "type": "decimal", "label": { "zh-TW": "分配數量" }, "config": { "scale": 3, "required": true } } ] } ] }
          ],
          "workflows": [ { "module": "s-doc", "statusField": "status", "initial": "draft",
            "states": [ { "option": "draft" }, { "option": "posted", "readOnly": true } ],
            "transitions": [ { "from": "draft", "to": "posted", "groups": [] } ] } ],
          "ledgers": [
            { "module": "s-stock", "reversalField": "s-stock.reverses", "negate": ["s-stock.qty"], "swap": [],
              "balance": { "qty": "s-stock.qty", "dims": ["s-stock.thing", "s-stock.place", "s-stock.batch"], "exclude": [],
                "suggest": { "order": [ { "via": "s-stock.batch", "field": "s-batch.until" } ] } } } ],
          "events": [ { "code": "tss-post", "name": { "zh-TW": "過帳" }, "active": {{(eventActive ? "true" : "false")}}, "source": "s-doc",
            "trigger": { "on": "transition", "from": ["draft"], "to": "posted" }, "when": null,
            "effects": [ { "code": "post-alloc", "kind": "create", "target": "s-stock", "each": "s-alloc",
              "set": [ { "to": "s-stock.thing", "from": { "side": "line", "via": "s-alloc.line", "field": "s-line.thing" } },
                       { "to": "s-stock.place", "from": { "side": "header", "field": "s-doc.place" } , "allowHiddenSource": true },
                       { "to": "s-stock.batch", "from": { "side": "line", "field": "s-alloc.batch" } , "allowHiddenSource": true },
                       { "to": "s-stock.qty", "formula": { "side": "line", "expr": "-{s-alloc.qty}" } , "allowHiddenSource": true },
                       { "to": "s-stock.note", "from": { "side": "header", "field": "s-doc.no" } } ] } ] } ],
          "checks": [ { "code": "tss-alloc-match", "name": { "zh-TW": "分配等於數量" }, "active": true, "module": "s-line",
            "groupBy": ["s-line.doc", "s-line.seq"], "function": "sum", "field": "s-line.allocQty",
            "assert": { "op": "eq", "limit": { "field": "s-line.qty" } }, "message": { "zh-TW": "分配與數量不符" },
            "onEnter": { "status": "s-doc.status", "states": ["posted"] } } ]
        }
        """;

    private static async Task<string> Body(HttpResponseMessage res) => SalesRig.Text(await res.Content.ReadAsStringAsync());

    private async Task SetupAsync(bool eventActive = true, bool salesRead = true)
    {
        var imported = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(Package(eventActive), Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await Body(imported));
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/test-sl-schema/open", new { groupMap = new Dictionary<string, object>() });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await Body(opened));
        if (!salesRead) return;
        var granted = await _admin.PutAsJsonAsync($"{Base}/modules/{Doc}/permissions", new
        {
            groups = SalesGrant(), users = Array.Empty<object>(), fields = Array.Empty<object>(), options = Array.Empty<object>()
        });
        granted.StatusCode.Should().Be(HttpStatusCode.OK, await Body(granted));
    }

    private object[] SalesGrant() => [new { groupId = DashboardTestKit.GroupId(_app, "sales"),
        privileges = new { read = true, add = true, edit = true, delete = true, printExport = true, pricing = true, approve = false }, scope = "all" }];

    /// <summary>權限存檔整份取代：表頭模組要連同授權列一起送，否則 sales 的讀取權也被拿掉。</summary>
    private async Task HideForSalesAsync(string module, string label)
    {
        var key = (await FieldsByLabel(_admin, module))[label];
        var id = (await JsonOf(await _admin.GetAsync($"{Base}/modules/{module}"))).GetProperty("blocks").EnumerateArray()
            .SelectMany(b => b.GetProperty("fields").EnumerateArray()).Single(f => f.GetProperty("key").GetString() == key).GetProperty("id").GetInt64();
        var hide = await _admin.PutAsJsonAsync($"{Base}/modules/{module}/permissions", new
        {
            groups = module == Doc ? SalesGrant() : [], users = Array.Empty<object>(),
            fields = new[] { new { fieldId = id, groupId = DashboardTestKit.GroupId(_app, "sales"), access = "hidden" } },
            options = Array.Empty<object>()
        });
        hide.StatusCode.Should().Be(HttpStatusCode.OK, await Body(hide));
    }

    private static async Task<JsonElement> LineDetailOf(HttpClient c)
    {
        var res = await c.GetAsync($"{Base}/modules/{Doc}/schema");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await Body(res));
        return (await JsonOf(res)).GetProperty("details").EnumerateArray().Single(d => d.GetProperty("moduleKey").GetString() == Line);
    }

    private static JsonElement SubOf(JsonElement line) =>
        line.GetProperty("details").EnumerateArray().Single(d => d.GetProperty("moduleKey").GetString() == Alloc);

    private static List<string> FieldKeys(JsonElement detail) =>
        detail.GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("key").GetString()!).ToList();

    [Fact]
    public async Task Admin_LineCarriesSubLineSchema_AndDerivedAllocation()
    {
        await SetupAsync();
        var l = await FieldsByLabel(_admin, Line);
        var a = await FieldsByLabel(_admin, Alloc);
        var d = await FieldsByLabel(_admin, Doc);
        var line = await LineDetailOf(_admin);
        var sub = SubOf(line);
        sub.GetProperty("parentFieldKey").GetString().Should().Be(a["明細"]);
        FieldKeys(sub).Should().Contain([a["批"], a["分配數量"]]).And.NotContain(a["明細"]);
        sub.TryGetProperty("details", out _).Should().BeFalse("最多兩層，子表不再帶 details");
        line.TryGetProperty("allocation", out _).Should().BeFalse("分配描述只在子表");

        var alloc = sub.GetProperty("allocation");
        alloc.GetProperty("sumFieldKey").GetString().Should().Be(l["已分配"]);
        alloc.GetProperty("qtyFieldKey").GetString().Should().Be(a["分配數量"]);
        alloc.GetProperty("needFieldKey").GetString().Should().Be(l["數量"]);
        var suggest = alloc.GetProperty("suggest");
        suggest.GetProperty("balanceModuleKey").GetString().Should().Be(Stock);
        suggest.GetProperty("targetFieldKey").GetString().Should().Be(a["批"]);
        suggest.GetProperty("dims").EnumerateArray().Select(x => (x.GetProperty("side").GetString(), x.GetProperty("fieldKey").GetString()))
            .Should().Equal(("line", l["品項"]), ("header", d["出貨地點"]));
    }

    [Fact]
    public async Task NonAdmin_AllVisible_SeesSubLineAndAllocation()
    {
        await SetupAsync();
        await GrantStockAsync("all");
        var sub = SubOf(await LineDetailOf(_sales));
        sub.GetProperty("allocation").GetProperty("suggest").GetProperty("dims").GetArrayLength().Should().Be(2);
    }

    private async Task GrantStockAsync(string scope)
    {
        var granted = await _admin.PutAsJsonAsync($"{Base}/modules/{Stock}/permissions", new
        {
            groups = new[] { new { groupId = DashboardTestKit.GroupId(_app, "sales"),
                privileges = new { read = true, add = false, edit = false, delete = false, printExport = false, pricing = false, approve = false }, scope } },
            users = Array.Empty<object>(), fields = Array.Empty<object>(), options = Array.Empty<object>()
        });
        granted.StatusCode.Should().Be(HttpStatusCode.OK, await Body(granted));
    }

    /// <summary>審查 U1：讀得到表頭與分配欄位、但不能讀餘額帳時，不帶 suggest，也不露出帳代號。</summary>
    [Fact]
    public async Task U1_NonAdmin_NoBalanceRead_SuggestOmitted_NoLedgerKey()
    {
        await SetupAsync();
        var res = await _sales.GetAsync($"{Base}/modules/{Doc}/schema");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await Body(res));
        (await res.Content.ReadAsStringAsync()).Should().NotContain(Stock);
        SubOf(await LineDetailOf(_sales)).GetProperty("allocation").TryGetProperty("suggest", out _).Should().BeFalse();
    }

    /// <summary>審查 U1：餘額帳只能讀自己的資料（範圍不是全部），建議 API 一定 403，同樣不帶 suggest。</summary>
    [Fact]
    public async Task U1_NonAdmin_BalanceReadOwnScope_SuggestOmitted()
    {
        await SetupAsync();
        await GrantStockAsync("own");
        (await (await _sales.GetAsync($"{Base}/modules/{Doc}/schema")).Content.ReadAsStringAsync()).Should().NotContain(Stock);
    }

    /// <summary>審查 U1：簽核臨時讀取（沒有表頭一般讀取權）拿到的 schema 也不能露出它讀不到的餘額帳。</summary>
    [Fact]
    public async Task U1_ApprovalGrant_NoBalanceRead_SuggestOmitted_NoLedgerKey()
    {
        await SetupAsync(salesRead: false);
        var (text, lineSchema) = await ApprovalGrantSchemaAsync();
        // 彙總來源遮罩照根表頭算（D-113、S5）：簽核人看得到已分配與分配描述，但讀不到餘額帳就不帶建議
        var l = await FieldsByLabel(_admin, Line);
        FieldKeys(lineSchema).Should().Contain(l["已分配"]);
        SubOf(lineSchema).GetProperty("allocation").TryGetProperty("suggest", out _).Should().BeFalse();
        text.Should().NotContain(Stock);
    }

    [Fact]
    public async Task ApprovalGrant_LineRollupOverSubLines_Visible()
    {
        await SetupAsync(salesRead: false);
        var (_, lineSchema) = await ApprovalGrantSchemaAsync();
        var l = await FieldsByLabel(_admin, Line);
        FieldKeys(lineSchema).Should().Contain(l["已分配"]);
        SubOf(lineSchema).GetProperty("allocation").GetProperty("sumFieldKey").GetString().Should().Be(l["已分配"]);
    }

    [Fact]
    public async Task ApprovalGrant_SubQtyHidden_LineRollupStaysHidden()
    {
        await SetupAsync(salesRead: false);
        await HideForSalesAsync(Alloc, "分配數量");
        var (_, lineSchema) = await ApprovalGrantSchemaAsync();
        var l = await FieldsByLabel(_admin, Line);
        FieldKeys(lineSchema).Should().NotContain(l["已分配"], "加總對象隱藏時彙總也隱藏");
        SubOf(lineSchema).TryGetProperty("allocation", out _).Should().BeFalse();
    }

    /// <summary>sales 沒有表頭一般讀取權，只是一張送簽記錄的簽核人：回傳以臨時讀取權取得的 schema 全文與明細段。</summary>
    private async Task<(string Text, JsonElement Line)> ApprovalGrantSchemaAsync()
    {
        var schema = await JsonOf(await _admin.GetAsync($"{Base}/modules/{Doc}/schema"));
        var statusField = schema.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == "狀態");
        long Opt(string label) => long.Parse(statusField.GetProperty("options").EnumerateArray()
            .Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == label).GetProperty("value").GetString()![4..]);
        long draft = Opt("草稿"), posted = Opt("已過帳");
        var sales = DashboardTestKit.GroupId(_app, "sales");
        var flow = await _admin.PostAsJsonAsync($"{Base}/approval-flows?module={Doc}", new
        {
            key = "tss-flow", name = new Dictionary<string, string> { ["zh-TW"] = "過帳簽核" }, toOptionId = posted, priority = 1, active = true,
            definition = new
            {
                shape = "sequence", when = (object?)null,
                stages = new[] { new { code = "lead", name = new Dictionary<string, string> { ["zh-TW"] = "業務", ["en-US"] = "Sales" },
                    approvers = new { source = "group", groupIds = new[] { sales } }, mode = "any", editableFields = Array.Empty<long>(), dueHours = (int?)24, onEmpty = "fallback" } }
            }
        });
        flow.StatusCode.Should().Be(HttpStatusCode.Created, await Body(flow));
        var wf = await _admin.PutAsJsonAsync($"{Base}/modules/{Doc}/workflow", new
        {
            statusFieldId = statusField.GetProperty("id").GetInt64(), initialOptionId = draft,
            states = new object[] { new { optionId = draft }, new { optionId = posted, readOnly = true } },
            transitions = new[] { new { from = draft, to = posted, groupIds = Array.Empty<long>(), approval = new { required = true, noMatch = "block" } } }
        });
        wf.StatusCode.Should().Be(HttpStatusCode.OK, await Body(wf));
        var d = await FieldsByLabel(_admin, Doc);
        var created = await JsonOf(await _admin.PostAsJsonAsync($"{Base}/modules/{Doc}/records",
            new { values = new Dictionary<string, object> { [d["單號"]] = "AP-1" } }));
        var id = created.GetProperty("id").GetInt64();
        var submitted = await _admin.PostAsJsonAsync($"{Base}/records/{id}/approval/submit", new { to = posted, recordRowVersion = created.GetProperty("rowVersion").GetString() });
        submitted.StatusCode.Should().Be(HttpStatusCode.Created, await Body(submitted));

        (await _sales.GetAsync($"{Base}/modules/{Doc}/schema")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var grant = await _sales.GetAsync($"{Base}/modules/{Doc}/schema?recordId={id}");
        var text = await grant.Content.ReadAsStringAsync();
        grant.StatusCode.Should().Be(HttpStatusCode.OK, text);
        var lineSchema = (await JsonOf(grant)).GetProperty("details").EnumerateArray().Single(x => x.GetProperty("moduleKey").GetString() == Line);
        return (text, lineSchema);
    }

    // 子表的列試算（D-113）：權限以根表頭解析，不拿明細模組自己的授權（明細不能單獨授權）
    private Task<HttpResponseMessage> PreviewSubAsync(HttpClient c, object values, long? recordId = null) =>
        c.PostAsJsonAsync($"{Base}/modules/{Alloc}/rows/preview", new { values, recordId, headerValues = new Dictionary<string, object>() });

    [Fact]
    public async Task Preview_SubLine_NonAdminWithRootRead_Ok()
    {
        await SetupAsync();
        var a = await FieldsByLabel(_admin, Alloc);
        var res = await PreviewSubAsync(_sales, new Dictionary<string, object> { [a["分配數量"]] = 2m });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await Body(res));
    }

    [Fact]
    public async Task Preview_SubLine_NoRootRead_Forbidden()
    {
        await SetupAsync(salesRead: false);
        var a = await FieldsByLabel(_admin, Alloc);
        var res = await PreviewSubAsync(_sales, new Dictionary<string, object> { [a["分配數量"]] = 2m });
        res.StatusCode.Should().Be(HttpStatusCode.Forbidden, await Body(res));
    }

    [Fact]
    public async Task Preview_SubLine_ExistingRow_NonAdmin_Ok()
    {
        await SetupAsync();
        var d = await FieldsByLabel(_admin, Doc);
        var l = await FieldsByLabel(_admin, Line);
        var a = await FieldsByLabel(_admin, Alloc);
        var created = await _admin.PostAsJsonAsync($"{Base}/modules/{Doc}/records", new
        {
            values = new Dictionary<string, object> { [d["單號"]] = "PV-1" },
            details = new Dictionary<string, object[]>
            {
                [Line] = [new { values = new Dictionary<string, object> { [l["數量"]] = 5m },
                    details = new Dictionary<string, object[]> { [Alloc] = [new { values = new Dictionary<string, object> { [a["分配數量"]] = 5m } }] } }]
            }
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await Body(created));
        var allocId = (await JsonOf(created)).GetProperty("details").GetProperty(Line)[0].GetProperty("details").GetProperty(Alloc)[0].GetProperty("id").GetInt64();
        var res = await PreviewSubAsync(_sales, new Dictionary<string, object> { [a["分配數量"]] = 4m }, allocId);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await Body(res));
    }

    [Fact]
    public async Task NonAdmin_HiddenSubQty_FieldAndAllocationNotDisclosed()
    {
        await SetupAsync();
        await HideForSalesAsync(Alloc, "分配數量");
        var a = await FieldsByLabel(_admin, Alloc);
        var l = await FieldsByLabel(_admin, Line);
        var line = await LineDetailOf(_sales);
        var sub = SubOf(line);
        FieldKeys(sub).Should().Contain(a["批"]).And.NotContain(a["分配數量"]);
        FieldKeys(line).Should().NotContain(l["已分配"], "彙總來源隱藏時彙總也隱藏（S5）");
        sub.TryGetProperty("allocation", out var leaked).Should().BeFalse($"用到隱藏欄位的描述不能露出：{leaked}");
        JsonSerializer.Serialize(sub).Should().NotContain(a["分配數量"]);

        // 管理員照常看得到（反證：不是推導本身壞掉）
        SubOf(await LineDetailOf(_admin)).TryGetProperty("allocation", out _).Should().BeTrue();
    }

    [Fact]
    public async Task NonAdmin_HiddenSubTarget_SuggestOmitted()
    {
        await SetupAsync();
        await GrantStockAsync("all");   // 餘額帳讀得到：省略 suggest 只因為欄位隱藏
        await HideForSalesAsync(Alloc, "批");
        var a = await FieldsByLabel(_admin, Alloc);
        var sub = SubOf(await LineDetailOf(_sales));
        FieldKeys(sub).Should().NotContain(a["批"]);
        var alloc = sub.GetProperty("allocation");
        alloc.TryGetProperty("suggest", out _).Should().BeFalse();
        JsonSerializer.Serialize(sub).Should().NotContain(a["批"]);
    }

    [Fact]
    public async Task NonAdmin_HiddenHeaderDim_SuggestOmitted()
    {
        await SetupAsync();
        await GrantStockAsync("all");   // 餘額帳讀得到：省略 suggest 只因為欄位隱藏
        await HideForSalesAsync(Doc, "出貨地點");
        var d = await FieldsByLabel(_admin, Doc);
        var res = await _sales.GetAsync($"{Base}/modules/{Doc}/schema");
        var text = await res.Content.ReadAsStringAsync();
        text.Should().NotContain(d["出貨地點"]);
        SubOf(await LineDetailOf(_sales)).GetProperty("allocation").TryGetProperty("suggest", out _).Should().BeFalse();
    }

    [Fact]
    public async Task NonAdmin_NoHeaderRead_NoSchemaAtAll()
    {
        await SetupAsync(salesRead: false);
        var res = await _sales.GetAsync($"{Base}/modules/{Doc}/schema");
        res.StatusCode.Should().Be(HttpStatusCode.Forbidden, await Body(res));
        (await res.Content.ReadAsStringAsync()).Should().NotContain(Alloc);
    }

    [Fact]
    public async Task InactiveEvent_NoSuggest_ButAllocationStays()
    {
        await SetupAsync(eventActive: false);
        var alloc = SubOf(await LineDetailOf(_admin)).GetProperty("allocation");
        alloc.TryGetProperty("suggest", out _).Should().BeFalse();
        alloc.GetProperty("sumFieldKey").GetString().Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task DetailModuleSchema_StillNotFound()
    {
        await SetupAsync();
        (await _admin.GetAsync($"{Base}/modules/{Line}/schema")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _admin.GetAsync($"{Base}/modules/{Alloc}/schema")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
    /// <summary>內建庫存積木包：出貨分配推得依序建議（品項取自明細、倉庫取自表頭、批號是分配列的欄位）；進貨分配是新批號，沒有建議。</summary>
    [Fact]
    public async Task InventoryPackage_ShipmentLotSuggests_ReceiptLotDoesNot()
    {
        await InventoryRig.OpenAsync(_admin);
        var ship = (await JsonOf(await _admin.GetAsync($"{Base}/modules/inv-shipment/schema"))).GetProperty("details").EnumerateArray()
            .Single(d => d.GetProperty("moduleKey").GetString() == "inv-shipment-line");
        var shipLot = ship.GetProperty("details").EnumerateArray().Single(d => d.GetProperty("moduleKey").GetString() == "inv-shipment-lot");
        var alloc = shipLot.GetProperty("allocation");
        var line = await FieldsByLabel(_admin, "inv-shipment-line");
        alloc.GetProperty("sumFieldKey").GetString().Should().Be(line["已分配批號"]);
        alloc.GetProperty("needFieldKey").GetString().Should().Be(line["庫存單位數量"]);
        var suggest = alloc.GetProperty("suggest");
        suggest.GetProperty("balanceModuleKey").GetString().Should().Be("inv-move");
        suggest.GetProperty("dims").EnumerateArray().Select(x => x.GetProperty("side").GetString()).Should().Equal("line", "header");
        suggest.GetProperty("targetFieldKey").GetString().Should().Be((await FieldsByLabel(_admin, "inv-shipment-lot"))["批號（空白＝期初未分批）"]);

        var receipt = (await JsonOf(await _admin.GetAsync($"{Base}/modules/inv-receipt/schema"))).GetProperty("details").EnumerateArray()
            .Single(d => d.GetProperty("moduleKey").GetString() == "inv-receipt-line");
        var receiptLot = receipt.GetProperty("details").EnumerateArray().Single(d => d.GetProperty("moduleKey").GetString() == "inv-receipt-lot");
        receiptLot.GetProperty("allocation").TryGetProperty("suggest", out _).Should().BeFalse();
    }
}
