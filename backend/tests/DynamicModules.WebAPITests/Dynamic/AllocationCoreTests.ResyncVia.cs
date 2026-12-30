using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>#587：同一次變更再確認裡，前一個自動動作改了參照記錄的維度欄位，後面的佔用調和（resync）要讀到新值。</summary>
public sealed partial class AllocationCoreTests
{
    private const string VSrc = "tal-v-src", VDoc = "tal-v-doc", VHold = "tal-v-hold";

    // 事件依代號順序執行：改維度的要排在認領之前
    private const string ResyncViaPackage = $$"""
        {
          "format": "formwright-app", "formatVersion": 21,
          "manifest": { "id": "test-resync-via", "version": "1.0.0", "name": { "zh-TW": "經參照重新佔用（測試）" } },
          "groups": [],
          "modules": [
            { "code": "a-thing", "key": "{{Thing}}", "name": { "zh-TW": "物件" }, "kind": "standalone", "titleField": "name",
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
            { "code": "v-src", "key": "{{VSrc}}", "name": { "zh-TW": "設定檔" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "name", "type": "text", "label": { "zh-TW": "名稱" }, "config": { "required": true } },
                { "code": "thing", "type": "reference", "label": { "zh-TW": "物件" }, "config": { "refTarget": { "kind": "module", "key": "a-thing" } } },
                { "code": "seen", "type": "text", "label": { "zh-TW": "讀過" }, "config": {} } ] } ] },
            { "code": "v-doc", "key": "{{VDoc}}", "name": { "zh-TW": "需求單" }, "kind": "standalone", "titleField": "no",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "no", "type": "text", "label": { "zh-TW": "單號" }, "config": { "required": true } },
                { "code": "src", "type": "reference", "label": { "zh-TW": "設定檔" }, "config": { "refTarget": { "kind": "module", "key": "v-src" } } },
                { "code": "next", "type": "reference", "label": { "zh-TW": "改用物件" }, "config": { "refTarget": { "kind": "module", "key": "a-thing" } } },
                { "code": "qty", "type": "decimal", "label": { "zh-TW": "數量" }, "config": { "scale": 3 } },
                { "code": "status", "type": "enum", "label": { "zh-TW": "狀態" },
                  "options": [ { "code": "draft", "label": { "zh-TW": "草稿" }, "color": null },
                               { "code": "confirmed", "label": { "zh-TW": "已確認" }, "color": null },
                               { "code": "changing", "label": { "zh-TW": "變更中" }, "color": null } ],
                  "config": { "defaultValue": "opt_draft", "required": true } } ] } ] },
            { "code": "v-hold", "key": "{{VHold}}", "name": { "zh-TW": "保留帳" }, "kind": "standalone", "titleField": "tag",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "thing", "type": "reference", "label": { "zh-TW": "物件" },
                  "config": { "refTarget": { "kind": "module", "key": "a-thing" }, "isFilterable": true } },
                { "code": "qty", "type": "decimal", "label": { "zh-TW": "數量" }, "config": { "scale": 3, "required": true, "isFilterable": true } },
                { "code": "doc", "type": "reference", "label": { "zh-TW": "需求單" },
                  "config": { "readOnly": true, "refTarget": { "kind": "module", "key": "v-doc" }, "isFilterable": true } },
                { "code": "tag", "type": "text", "label": { "zh-TW": "標記" }, "config": {} },
                { "code": "reverses", "type": "reference", "label": { "zh-TW": "沖銷" },
                  "config": { "readOnly": true, "refTarget": { "kind": "module", "key": "v-hold" } } } ] } ] }
          ],
          "workflows": [ { "module": "v-doc", "statusField": "status", "initial": "draft",
            "states": [ { "option": "draft" }, { "option": "confirmed" }, { "option": "changing", "editable": true, "amending": true } ],
            "transitions": [ { "from": "draft", "to": "confirmed", "groups": [] }, { "from": "confirmed", "to": "changing", "groups": [] },
                             { "from": "changing", "to": "confirmed", "groups": [] } ] } ],
          "events": [
            { "code": "tal-v-1move", "name": { "zh-TW": "改設定檔" }, "active": true, "source": "v-doc",
              "trigger": { "on": "transition", "from": ["changing"], "to": "confirmed" }, "when": null,
              "effects": [ { "code": "move", "kind": "update", "target": "v-src", "via": "v-doc.src",
                "set": [ { "to": "v-src.thing", "from": { "side": "header", "field": "v-doc.next" } },
                         { "to": "v-src.seen", "from": { "side": "header", "via": "v-doc.src", "field": "v-src.name" } } ] } ] },
            { "code": "tal-v-2claim", "name": { "zh-TW": "確認保留" }, "active": true, "source": "v-doc",
              "trigger": { "on": "transition", "from": ["draft", "changing"], "to": "confirmed" }, "when": null,
              "amend": { "mode": "resync", "releaseSet": [ { "to": "v-hold.tag", "const": "釋放" } ] },
              "effects": [ { "code": "claim", "kind": "claim", "target": "v-hold", "key": "v-hold.doc",
                "amount": { "side": "header", "expr": "{v-doc.qty}" },
                "set": [ { "to": "v-hold.thing", "from": { "side": "header", "via": "v-doc.src", "field": "v-src.thing" } } ],
                "onShort": "partial" } ] } ],
          "ledgers": [
            { "module": "a-stock", "reversalField": "a-stock.reverses", "negate": ["a-stock.qty"], "swap": [],
              "balance": { "qty": "a-stock.qty", "dims": ["a-stock.thing"] } },
            { "module": "v-hold", "reversalField": "v-hold.reverses", "negate": ["v-hold.qty"], "swap": [],
              "allocation": { "of": "a-stock", "qty": "v-hold.qty", "dims": ["v-hold.thing"], "guard": { "severity": "warn" } } } ]
        }
        """;

    [Fact]
    public async Task Issue587_Resync_AfterAnEarlierEventChangedTheReferencedDimension_MovesTheAllocation()
    {
        var imported = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(ResyncViaPackage, Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await Body(imported));
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/test-resync-via/open", new { groupMap = new Dictionary<string, object>() });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await Body(opened));
        var a = await CreateAsync(Thing, ("名稱", "物件甲"));
        var b = await CreateAsync(Thing, ("名稱", "物件乙"));
        foreach (var thing in new[] { a, b }) await CreateAsync(Stock, ("物件", thing), ("數量", 100), ("說明", "期初"));
        var src = await CreateAsync(VSrc, ("名稱", "設定一"), ("物件", a));
        var d = await FieldsByLabel(_admin, VDoc);
        var created = await _admin.PostAsJsonAsync($"{Base}/modules/{VDoc}/records", new
        {
            values = new Dictionary<string, object> { [d["單號"]] = "RV-1", [d["設定檔"]] = src, [d["改用物件"]] = b, [d["數量"]] = 10 }
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await Body(created));
        var doc = (await JsonOf(created)).GetProperty("id").GetInt64();

        var options = (await JsonOf(await _admin.GetAsync($"{Base}/modules/{VDoc}"))).GetProperty("blocks").EnumerateArray()
            .SelectMany(x => x.GetProperty("fields").EnumerateArray()).Single(f => f.GetProperty("key").GetString() == d["狀態"])
            .GetProperty("options").EnumerateArray()
            .ToDictionary(o => o.GetProperty("label").GetProperty("zh-TW").GetString()!, o => o.GetProperty("value").GetString()!);
        async Task SetStatusAsync(string label, string? reason = null)
        {
            var current = await JsonOf(await _admin.GetAsync($"{Base}/records/{doc}"));
            var res = await _admin.PutAsJsonAsync($"{Base}/records/{doc}", new
            {
                values = new Dictionary<string, object> { [d["狀態"]] = options[label] },
                rowVersion = current.GetProperty("rowVersion").GetString(), amendReason = reason
            });
            res.StatusCode.Should().Be(HttpStatusCode.OK, await Body(res));
        }
        var h = await FieldsByLabel(_admin, VHold);
        async Task<decimal> HeldAsync(long thing) =>
            (await JsonOf(await _admin.GetAsync($"{Base}/modules/{VHold}/records/paged?currentPage=1&pagesSize=200"))).GetProperty("items").EnumerateArray()
                .Select(x => x.GetProperty("values")).Where(v => RefId(v.GetProperty(h["物件"])) == thing).Sum(v => v.GetProperty(h["數量"]).GetDecimal());

        await SetStatusAsync("已確認");
        (await HeldAsync(a)).Should().Be(10m);
        await SetStatusAsync("變更中", "換物件");
        await SetStatusAsync("已確認");

        (await HeldAsync(a)).Should().Be(0m, "舊維度的佔用要釋放");
        (await HeldAsync(b)).Should().Be(10m, "新維度要取得佔用");
    }
}
