using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 新版拿掉流水帳的餘額設定，而佔用帳還引用它（#577）：只套用餘額帳那一項的話，佔用帳之後的寫入會全部失敗。
/// 要和佔用帳的修改一起套用；新版沒有處理那本佔用帳時不能套用並說明原因。虛構套件 lb-app：存量（餘額）、保留（佔用存量）。
/// </summary>
public sealed class AppUpgradeLedgerBalanceTests : IDisposable
{
    private const string Key = "lb-app", Stock = "ledger:stock", Hold = "ledger:hold";
    private readonly SharedMasterRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private static JsonObject Base10() => JsonNode.Parse("""
        {
          "format": "formwright-app", "formatVersion": 21,
          "manifest": { "id": "lb-app", "version": "1.0.0", "name": { "zh-TW": "餘額測試" } }, "groups": [],
          "modules": [
            { "code": "thing", "key": "lb-thing", "name": { "zh-TW": "物件" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [ { "code": "name", "type": "text", "label": { "zh-TW": "名稱" }, "config": {} } ] } ] },
            { "code": "stock", "key": "lb-stock", "name": { "zh-TW": "存量" }, "kind": "standalone", "titleField": "note",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "thing", "type": "reference", "label": { "zh-TW": "物件" }, "config": { "refTarget": { "kind": "module", "key": "thing" }, "isFilterable": true } },
                { "code": "qty", "type": "decimal", "label": { "zh-TW": "數量" }, "config": { "scale": 3, "isFilterable": true } },
                { "code": "note", "type": "text", "label": { "zh-TW": "說明" }, "config": {} },
                { "code": "reverses", "type": "reference", "label": { "zh-TW": "沖銷" }, "config": { "readOnly": true, "refTarget": { "kind": "module", "key": "stock" } } } ] } ] },
            { "code": "hold", "key": "lb-hold", "name": { "zh-TW": "保留" }, "kind": "standalone", "titleField": "note",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "thing", "type": "reference", "label": { "zh-TW": "物件" }, "config": { "refTarget": { "kind": "module", "key": "thing" }, "isFilterable": true } },
                { "code": "qty", "type": "decimal", "label": { "zh-TW": "數量" }, "config": { "scale": 3, "isFilterable": true } },
                { "code": "note", "type": "text", "label": { "zh-TW": "說明" }, "config": {} },
                { "code": "reverses", "type": "reference", "label": { "zh-TW": "沖銷" }, "config": { "readOnly": true, "refTarget": { "kind": "module", "key": "hold" } } } ] } ] } ],
          "ledgers": [
            { "module": "stock", "reversalField": "stock.reverses", "negate": ["stock.qty"], "swap": [], "balance": { "qty": "stock.qty", "dims": ["stock.thing"], "exclude": [] } },
            { "module": "hold", "reversalField": "hold.reverses", "negate": ["hold.qty"], "swap": [],
              "allocation": { "of": "stock", "qty": "hold.qty", "dims": ["hold.thing"], "guard": { "severity": "warn" } } } ]
        }
        """)!.AsObject();

    /// <summary>1.1.0：存量不再有餘額；保留改成一般流水帳（keepHold），或整個模組從新版拿掉。</summary>
    private static string Next(bool keepHold)
    {
        var p = Base10();
        p["manifest"]!["version"] = "1.1.0";
        var ledgers = p["ledgers"]!.AsArray();
        ledgers[0]!.AsObject().Remove("balance");
        ledgers[1]!.AsObject().Remove("allocation");
        if (!keepHold)
        {
            ledgers.RemoveAt(1);
            p["modules"]!.AsArray().RemoveAt(2);
        }
        return p.ToJsonString();
    }

    private async Task<JsonElement> UpgradePreviewAsync(string next)
    {
        await _rig.ImportAsync(Base10().ToJsonString());
        await _rig.OpenOkAsync(Key, new { groupMap = new Dictionary<string, object>() });
        var imported = await _rig.Admin.PostAsync($"{SharedMasterRig.Apps}/packages/import", new StringContent(next, Encoding.UTF8, "application/json"));
        imported.IsSuccessStatusCode.Should().BeTrue(await imported.Content.ReadAsStringAsync());
        var res = await _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/{Key}/upgrade/preview", new { });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync() + _rig.LastError());
        return await JsonOf(res);
    }

    private Task<HttpResponseMessage> ApplyAsync(JsonElement preview, params string[] items) =>
        _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/{Key}/upgrade", new { token = preview.GetProperty("token").GetString(), items });

    private static JsonElement Item(JsonElement preview, string id) =>
        preview.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == id);

    private LedgerDefinition Ledger(string module) => _rig.Db(db =>
    {
        var id = db.Set<Module>().AsNoTracking().Single(m => m.Key == module).Id;
        return db.Set<ModuleLedger>().AsNoTracking().Single(l => l.ModuleId == id).Definition;
    });

    /// <summary>佔用帳的寫入要讀餘額帳的定義；引用斷掉時整個寫入失敗。</summary>
    private async Task HoldStillWritesAsync()
    {
        var keys = await FieldsByLabel(_rig.Admin, "lb-hold");
        var things = await FieldsByLabel(_rig.Admin, "lb-thing");
        var thing = (await _rig.CreateRecordAsync(_rig.Admin, "lb-thing", new Dictionary<string, object> { [things["名稱"]] = "甲" })).GetProperty("id").GetInt64();
        var req = new HttpRequestMessage(HttpMethod.Post, $"{Base}/modules/lb-hold/records")
        {
            Content = JsonContent.Create(new { values = new Dictionary<string, object> { [keys["物件"]] = thing, [keys["數量"]] = 0, [keys["說明"]] = "升級後" } })
        };
        var res = await _rig.Admin.SendAsync(req);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync() + _rig.LastError());
    }

    [Fact]
    public async Task RemovingTheBalance_NeedsTheAllocationItem()
    {
        var preview = await UpgradePreviewAsync(Next(keepHold: true));
        var stock = Item(preview, Stock);
        stock.GetProperty("applicable").GetBoolean().Should().BeTrue(stock.ToString());
        stock.GetProperty("dependsOn").EnumerateArray().Select(x => x.GetString()).Should().Contain(Hold);
        Item(preview, Hold).GetProperty("dependsOn").EnumerateArray().Select(x => x.GetString()).Should().NotContain(Stock, "佔用帳可以先改，餘額留著不影響");

        // 略過佔用帳那一項
        (await ApplyAsync(preview, Stock)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        Ledger("lb-stock").Balance.Should().NotBeNull();

        var res = await ApplyAsync(preview, Stock, Hold);

        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync() + _rig.LastError());
        Ledger("lb-stock").Balance.Should().BeNull();
        Ledger("lb-hold").Allocation.Should().BeNull();
        await HoldStillWritesAsync();
    }

    /// <summary>只套用佔用帳、略過餘額帳也可以。</summary>
    [Fact]
    public async Task OnlyTheAllocationItem_CanBeApplied()
    {
        var preview = await UpgradePreviewAsync(Next(keepHold: true));

        var res = await ApplyAsync(preview, Hold);

        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync() + _rig.LastError());
        Ledger("lb-stock").Balance.Should().NotBeNull();
        await HoldStillWritesAsync();
    }

    /// <summary>新版不再有那本佔用帳，更新不會動到它：餘額不能拿掉，說明是哪一本。</summary>
    [Fact]
    public async Task AllocationNotCoveredByTheNewVersion_BlocksTheItem()
    {
        var preview = await UpgradePreviewAsync(Next(keepHold: false));

        var stock = Item(preview, Stock);
        stock.GetProperty("applicable").GetBoolean().Should().BeFalse(stock.ToString());
        stock.GetProperty("reason").GetString().Should().Be("balanceInUse");
        stock.GetProperty("detail").GetString().Should().Be("保留");
        (await ApplyAsync(preview, Stock)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await HoldStillWritesAsync();
    }
}
