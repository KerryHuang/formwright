using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 二次複審 F1：resync 完整釋放時，釋放列從表頭帶入的快照（單據單位、換算率）要用變更前的表頭，不是新表頭。
/// 自建單據：表頭有單位與換算率，變更流程有「變更中」；佔用效果無 each（全在表頭），或有 each 但單位、換算率的快照來自表頭
/// （有 each 時次數量的換算率在明細，不變）。
/// </summary>
public sealed partial class AllocationCoreTests
{
    private const string RUnit = "tal-r-unit", RDoc = "tal-r-doc", RLine = "tal-r-line", RHold = "tal-r-hold";

    private static string ResyncPackage(bool each)
    {
        var effect = each
            ? """
              "each": "r-line", "key": "r-hold.line",
              "amount": { "side": "line", "expr": "{r-line.qty}" }, "altRatio": { "side": "line", "field": "r-line.ratio" },
              "set": [ { "to": "r-hold.thing", "from": { "side": "line", "field": "r-line.thing" } },
              """
            : """
              "key": "r-hold.doc",
              "amount": { "side": "header", "expr": "{r-doc.qty} * {r-doc.ratio}" }, "altRatio": { "side": "header", "field": "r-doc.ratio" },
              "set": [ { "to": "r-hold.thing", "from": { "side": "header", "field": "r-doc.thing" } },
              """;
        return $$"""
        {
          "format": "formwright-app", "formatVersion": 21,
          "manifest": { "id": "test-resync", "version": "1.0.0", "name": { "zh-TW": "重新佔用（測試）" } },
          "groups": [],
          "modules": [
            { "code": "a-thing", "key": "{{Thing}}", "name": { "zh-TW": "物件" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "name", "type": "text", "label": { "zh-TW": "名稱" }, "config": { "required": true } } ] } ] },
            { "code": "r-unit", "key": "{{RUnit}}", "name": { "zh-TW": "單位" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "name", "type": "text", "label": { "zh-TW": "名稱" }, "config": { "required": true } } ] } ] },
            { "code": "a-stock", "key": "{{Stock}}", "name": { "zh-TW": "存量" }, "kind": "standalone", "titleField": "note",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "thing", "type": "reference", "label": { "zh-TW": "物件" },
                  "config": { "refTarget": { "kind": "module", "key": "a-thing" }, "required": true, "isFilterable": true } },
                { "code": "qty", "type": "decimal", "label": { "zh-TW": "數量" }, "config": { "scale": 3, "required": true, "isFilterable": true } },
                { "code": "note", "type": "text", "label": { "zh-TW": "說明" }, "config": {} },
                { "code": "reverses", "type": "reference", "label": { "zh-TW": "沖銷" },
                  "config": { "readOnly": true, "refTarget": { "kind": "module", "key": "a-stock" } } } ] } ] },
            { "code": "r-doc", "key": "{{RDoc}}", "name": { "zh-TW": "需求單" }, "kind": "standalone", "titleField": "no",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "no", "type": "text", "label": { "zh-TW": "單號" }, "config": { "required": true } },
                { "code": "thing", "type": "reference", "label": { "zh-TW": "物件" }, "config": { "refTarget": { "kind": "module", "key": "a-thing" } } },
                { "code": "qty", "type": "decimal", "label": { "zh-TW": "數量" }, "config": { "scale": 3 } },
                { "code": "unit", "type": "reference", "label": { "zh-TW": "單位" }, "config": { "refTarget": { "kind": "module", "key": "r-unit" } } },
                { "code": "ratio", "type": "decimal", "label": { "zh-TW": "換算率" }, "config": { "scale": 3 } },
                { "code": "status", "type": "enum", "label": { "zh-TW": "狀態" },
                  "options": [ { "code": "draft", "label": { "zh-TW": "草稿" }, "color": null },
                               { "code": "confirmed", "label": { "zh-TW": "已確認" }, "color": null },
                               { "code": "changing", "label": { "zh-TW": "變更中" }, "color": null } ],
                  "config": { "defaultValue": "opt_draft", "required": true } } ] } ] },
            { "code": "r-line", "key": "{{RLine}}", "name": { "zh-TW": "需求明細" }, "kind": "standalone", "titleField": "note",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "doc", "type": "reference", "label": { "zh-TW": "需求單" },
                  "config": { "refTarget": { "kind": "module", "key": "r-doc" }, "relation": "detail" } },
                { "code": "thing", "type": "reference", "label": { "zh-TW": "物件" }, "config": { "refTarget": { "kind": "module", "key": "a-thing" } } },
                { "code": "qty", "type": "decimal", "label": { "zh-TW": "數量" }, "config": { "scale": 3 } },
                { "code": "ratio", "type": "decimal", "label": { "zh-TW": "換算率" }, "config": { "scale": 3 } },
                { "code": "note", "type": "text", "label": { "zh-TW": "說明" }, "config": {} } ] } ] },
            { "code": "r-hold", "key": "{{RHold}}", "name": { "zh-TW": "保留帳" }, "kind": "standalone", "titleField": "tag",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "thing", "type": "reference", "label": { "zh-TW": "物件" },
                  "config": { "refTarget": { "kind": "module", "key": "a-thing" }, "isFilterable": true } },
                { "code": "qty", "type": "decimal", "label": { "zh-TW": "數量" }, "config": { "scale": 3, "required": true, "isFilterable": true } },
                { "code": "docQty", "type": "decimal", "label": { "zh-TW": "單據數量" }, "config": { "scale": 3, "isFilterable": true } },
                { "code": "docUnit", "type": "reference", "label": { "zh-TW": "單據單位" }, "config": { "refTarget": { "kind": "module", "key": "r-unit" } } },
                { "code": "ratio", "type": "decimal", "label": { "zh-TW": "換算率" }, "config": { "scale": 3 } },
                { "code": "doc", "type": "reference", "label": { "zh-TW": "需求單" },
                  "config": { "readOnly": true, "refTarget": { "kind": "module", "key": "r-doc" }, "isFilterable": true } },
                { "code": "line", "type": "reference", "label": { "zh-TW": "需求明細" },
                  "config": { "readOnly": true, "relation": "lineTrace", "refTarget": { "kind": "module", "key": "r-line" }, "isFilterable": true } },
                { "code": "tag", "type": "text", "label": { "zh-TW": "標記" }, "config": {} },
                { "code": "reverses", "type": "reference", "label": { "zh-TW": "沖銷" },
                  "config": { "readOnly": true, "refTarget": { "kind": "module", "key": "r-hold" } } } ] } ] }
          ],
          "workflows": [ { "module": "r-doc", "statusField": "status", "initial": "draft",
            "states": [ { "option": "draft" }, { "option": "confirmed" }, { "option": "changing", "editable": true, "amending": true } ],
            "transitions": [ { "from": "draft", "to": "confirmed", "groups": [] }, { "from": "confirmed", "to": "changing", "groups": [] },
                             { "from": "changing", "to": "confirmed", "groups": [] } ] } ],
          "events": [ { "code": "tal-r-claim", "name": { "zh-TW": "確認保留" }, "active": true, "source": "r-doc",
            "trigger": { "on": "transition", "from": ["draft", "changing"], "to": "confirmed" }, "when": null,
            "amend": { "mode": "resync", "releaseSet": [ { "to": "r-hold.tag", "const": "釋放" } ] },
            "effects": [ { "code": "claim", "kind": "claim", "target": "r-hold", {{effect}}
                { "to": "r-hold.docUnit", "from": { "side": "header", "field": "r-doc.unit" } },
                { "to": "r-hold.ratio", "from": { "side": "header", "field": "r-doc.ratio" } } ], "onShort": "partial" } ] } ],
          "ledgers": [
            { "module": "a-stock", "reversalField": "a-stock.reverses", "negate": ["a-stock.qty"], "swap": [],
              "balance": { "qty": "a-stock.qty", "dims": ["a-stock.thing"] } },
            { "module": "r-hold", "reversalField": "r-hold.reverses", "negate": ["r-hold.qty", "r-hold.docQty"], "swap": [],
              "allocation": { "of": "a-stock", "qty": "r-hold.qty", "dims": ["r-hold.thing"], "alt": "r-hold.docQty", "guard": { "severity": "warn" } } } ]
        }
        """;
    }

    private async Task<string> StatusOptionAsync(string label)
    {
        var keys = await FieldsByLabel(_admin, RDoc);
        return (await JsonOf(await _admin.GetAsync($"{Base}/modules/{RDoc}"))).GetProperty("blocks").EnumerateArray()
            .SelectMany(b => b.GetProperty("fields").EnumerateArray()).Single(f => f.GetProperty("key").GetString() == keys["狀態"])
            .GetProperty("options").EnumerateArray().Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == label).GetProperty("value").GetString()!;
    }

    /// <summary>改表頭（以標籤指定）；可帶變更原因。</summary>
    private async Task PutDocAsync(long doc, Dictionary<string, object?> header, string? reason = null)
    {
        var keys = await FieldsByLabel(_admin, RDoc);
        var current = await JsonOf(await _admin.GetAsync($"{Base}/records/{doc}"));
        var res = await _admin.PutAsJsonAsync($"{Base}/records/{doc}", new
        {
            values = header.ToDictionary(kv => keys[kv.Key], kv => kv.Value), rowVersion = current.GetProperty("rowVersion").GetString(), amendReason = reason
        });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await Body(res));
    }

    private static long? RefId(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Number => v.GetInt64(),
        JsonValueKind.String when long.TryParse(v.GetString(), out var id) => id,
        JsonValueKind.Object when v.TryGetProperty("id", out var id) => id.GetInt64(),
        _ => null,
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task F1_ResyncFullRelease_HeaderSnapshotFromBeforeHeader(bool each)
    {
        var imported = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(ResyncPackage(each), Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await Body(imported));
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/test-resync/open", new { groupMap = new Dictionary<string, object>() });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await Body(opened));
        var thing = await CreateAsync(Thing, ("名稱", "物件甲"));
        await CreateAsync(Stock, ("物件", thing), ("數量", 1000), ("說明", "期初"));
        var box = await CreateAsync(RUnit, ("名稱", "箱"));
        var bottle = await CreateAsync(RUnit, ("名稱", "瓶"));

        // 10 箱、換算率 24 → 佔 240（有 each 時明細直接是 240 的庫存量）
        var d = await FieldsByLabel(_admin, RDoc);
        var l = await FieldsByLabel(_admin, RLine);
        var created = await _admin.PostAsJsonAsync($"{Base}/modules/{RDoc}/records", new
        {
            values = new Dictionary<string, object> { [d["單號"]] = "RD-1", [d["物件"]] = thing, [d["數量"]] = 10, [d["單位"]] = box, [d["換算率"]] = 24 },
            details = each ? new Dictionary<string, object[]> { [RLine] = [new { values = new Dictionary<string, object> { [l["物件"]] = thing, [l["數量"]] = 240, [l["換算率"]] = 24 } }] } : null
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await Body(created));
        var doc = (await JsonOf(created)).GetProperty("id").GetInt64();
        await PutDocAsync(doc, new() { ["狀態"] = await StatusOptionAsync("已確認") });

        var h = await FieldsByLabel(_admin, RHold);
        async Task<List<JsonElement>> HoldRowsAsync() =>
            (await JsonOf(await _admin.GetAsync($"{Base}/modules/{RHold}/records/paged?currentPage=1&pagesSize=200"))).GetProperty("items").EnumerateArray()
                .Select(x => x.GetProperty("values")).ToList();
        decimal N(JsonElement v, string label) => v.TryGetProperty(h[label], out var x) && x.ValueKind == JsonValueKind.Number ? x.GetDecimal() : 0m;
        (await HoldRowsAsync()).Sum(v => N(v, "數量")).Should().Be(240m);

        // 變更：改成瓶、換算率 1（無 each 時數量 240，庫存目標量仍是 240）
        await PutDocAsync(doc, new() { ["狀態"] = await StatusOptionAsync("變更中") }, "改單位");
        var header = new Dictionary<string, object?> { [ "單位"] = bottle, ["換算率"] = 1 };
        if (!each) header["數量"] = 240;
        await PutDocAsync(doc, header);
        await PutDocAsync(doc, new() { ["狀態"] = await StatusOptionAsync("已確認") });

        var rows = await HoldRowsAsync();
        rows.Sum(v => N(v, "數量")).Should().Be(240m, "庫存目標量不變");
        var release = rows.Where(v => N(v, "數量") < 0).Should().ContainSingle("舊快照完整釋放一次").Subject;
        N(release, "數量").Should().Be(-240m);
        RefId(release.GetProperty(h["單據單位"])).Should().Be(box, "釋放列的單位要用變更前表頭（箱）");
        N(release, "換算率").Should().Be(24m, "釋放列的換算率要用變更前表頭");
        N(release, "單據數量").Should().Be(-10m);
        release.GetProperty(h["標記"]).GetString().Should().Be("釋放");
        var reclaim = rows.Where(v => N(v, "數量") > 0).OrderBy(v => RefId(v.GetProperty(h["單據單位"])) == bottle ? 1 : 0).Last();
        RefId(reclaim.GetProperty(h["單據單位"])).Should().Be(bottle, "重佔用新表頭（瓶）");
    }
}
