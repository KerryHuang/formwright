using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DynamicModules.TestSupport;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 上層過濾（config.parentFilter）的共用虛構情境：公司、聯絡人（所屬公司）、貨品、訂貨單（客戶公司、聯絡人）與訂貨明細（收件聯絡人）。
/// 欄位一律用標籤找，Id 與鍵由系統配發。
/// </summary>
public sealed class ParentFilterRig : IDisposable
{
    public const string Apps = Base + "/apps";
    public const string AppId = "pick-lite";

    public TestApp App { get; }
    public HttpClient Admin { get; }

    public ParentFilterRig() : this(new TestApp()) { }

    public ParentFilterRig(TestApp app)
    {
        App = app;
        Admin = app.AsUser();
    }

    public void Dispose() => App.Dispose();

    /// <summary>
    /// filters：欄位的 config 要附加的片段（例 "order.contact" → "\"parentFilter\": {...}"）。
    /// 轉換「訂貨單 → 提貨單」把主旨、客戶、聯絡人複製過去。
    /// </summary>
    /// <param name="chain">多一層下層：貨品有「保管人」，訂貨單與提貨單各有品項欄位，轉換一起複製。</param>
    /// <param name="states">公司加「往來狀態」、人員加「在職狀態」下拉，給參照守衛用（守衛本身經 filters 附到欄位上）。</param>
    public static string Package(int formatVersion = 11, Dictionary<string, string>? filters = null, bool lines = false, bool chain = false,
        bool states = false)
    {
        string State(string label, string on, string off) => states ? $$"""
            , { "code": "state", "type": "enum", "label": { "zh-TW": "{{label}}" }, "config": {}, "options": [
              { "code": "on", "label": { "zh-TW": "{{on}}" }, "color": null }, { "code": "off", "label": { "zh-TW": "{{off}}" }, "color": null } ] }
            """ : "";
        var keeper = chain ? """, { "code": "keeper", "type": "reference", "label": { "zh-TW": "保管人" }, "config": { "refTarget": { "kind": "module", "key": "person" } } }""" : "";
        var orderGoods = chain ? """, { "code": "goods", "type": "reference", "label": { "zh-TW": "訂貨品項" }, "config": { "refTarget": { "kind": "module", "key": "goods" } } }""" : "";
        var pickupGoods = chain ? """, { "code": "goods", "type": "reference", "label": { "zh-TW": "提貨品項" }, "config": { "refTarget": { "kind": "module", "key": "goods" } } }""" : "";
        var copyGoods = chain ? """, { "from": "order.goods", "to": "pickup.goods" }""" : "";
        string Extra(string field) => filters?.GetValueOrDefault(field) is { } x ? ", " + x : "";
        // lines：轉換改成帶明細（訂貨明細 → 提貨明細，帶數量與收件人）
        var rowQuantity = lines ? """, { "code": "qty", "type": "decimal", "label": { "zh-TW": "訂量" }, "config": {} }""" : "";
        var targetRows = lines ? $$"""
            ,
            { "code": "pickrow", "key": "pick-pickrow", "name": { "zh-TW": "提貨明細" }, "kind": "standalone", "titleField": "note",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "collapsed": false, "columns": 2, "fields": [
                { "code": "pickup", "type": "reference", "label": { "zh-TW": "提貨單" }, "config": { "relation": "detail", "refTarget": { "kind": "module", "key": "pickup" } } },
                { "code": "fromRow", "type": "integer", "label": { "zh-TW": "來源明細" }, "config": { "readOnly": true } },
                { "code": "note", "type": "text", "label": { "zh-TW": "提貨說明" }, "config": {} },
                { "code": "qty", "type": "decimal", "label": { "zh-TW": "提量" }, "config": {} },
                { "code": "receiver", "type": "reference", "label": { "zh-TW": "提貨收件人" }, "config": { "refTarget": { "kind": "module", "key": "person" }{{Extra("pickrow.receiver")}} } } ] } ] }
            """ : "";
        var conversionRows = lines ? """
            , "lines": { "sourceModule": "row", "targetModule": "pickrow", "sourceLineField": "pickrow.fromRow",
              "quantity": { "from": "row.qty", "to": "pickrow.qty" },
              "copy": [ { "from": "row.note", "to": "pickrow.note" }, { "from": "row.receiver", "to": "pickrow.receiver" } ] }
            """ : "";
        return $$"""
        {
          "format": "formwright-app", "formatVersion": {{formatVersion}},
          "manifest": { "id": "{{AppId}}", "version": "1.0.0", "name": { "zh-TW": "挑選測試" } },
          "modules": [
            { "code": "firm", "key": "pick-firm", "name": { "zh-TW": "公司" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "collapsed": false, "columns": 2, "fields": [
                { "code": "name", "type": "text", "label": { "zh-TW": "公司名稱" }, "config": { "required": true } }{{State("往來狀態", "往來中", "停止往來")}} ] } ] },
            { "code": "person", "key": "pick-person", "name": { "zh-TW": "人員" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "collapsed": false, "columns": 2, "fields": [
                { "code": "name", "type": "text", "label": { "zh-TW": "姓名" }, "config": { "required": true } },
                { "code": "firm", "type": "reference", "label": { "zh-TW": "所屬公司" }, "config": { "refTarget": { "kind": "module", "key": "firm" } } },
                { "code": "goods", "type": "reference", "label": { "zh-TW": "常用貨品" }, "config": { "refTarget": { "kind": "module", "key": "goods" } } }{{State("在職狀態", "在職", "離職")}} ] } ] },
            { "code": "goods", "key": "pick-goods", "name": { "zh-TW": "貨品" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "collapsed": false, "columns": 2, "fields": [
                { "code": "name", "type": "text", "label": { "zh-TW": "品名" }, "config": { "required": true } }{{keeper}} ] } ] },
            { "code": "order", "key": "pick-order", "name": { "zh-TW": "訂貨單" }, "kind": "standalone", "titleField": "subject",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "collapsed": false, "columns": 2, "fields": [
                { "code": "subject", "type": "text", "label": { "zh-TW": "主旨" }, "config": { "required": true } },
                { "code": "customer", "type": "reference", "label": { "zh-TW": "客戶" }, "config": { "refTarget": { "kind": "module", "key": "firm" }{{Extra("order.customer")}} } },
                { "code": "contact", "type": "reference", "label": { "zh-TW": "聯絡人" }, "config": { "refTarget": { "kind": "module", "key": "person" }{{Extra("order.contact")}} } },
                { "code": "memo", "type": "text", "label": { "zh-TW": "備註" }, "config": {} }{{orderGoods}} ] } ] },
            { "code": "row", "key": "pick-row", "name": { "zh-TW": "訂貨明細" }, "kind": "standalone", "titleField": "note",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "collapsed": false, "columns": 2, "fields": [
                { "code": "order", "type": "reference", "label": { "zh-TW": "訂貨單" }, "config": { "relation": "detail", "refTarget": { "kind": "module", "key": "order" } } },
                { "code": "note", "type": "text", "label": { "zh-TW": "品項說明" }, "config": {} },
                { "code": "receiver", "type": "reference", "label": { "zh-TW": "收件人" }, "config": { "refTarget": { "kind": "module", "key": "person" }{{Extra("row.receiver")}} } }{{rowQuantity}} ] } ] },
            { "code": "pickup", "key": "pick-pickup", "name": { "zh-TW": "提貨單" }, "kind": "standalone", "titleField": "subject",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "collapsed": false, "columns": 2, "fields": [
                { "code": "subject", "type": "text", "label": { "zh-TW": "提貨主旨" }, "config": { "required": true } },
                { "code": "fromOrder", "type": "reference", "label": { "zh-TW": "來源訂貨單" }, "config": { "readOnly": true, "refTarget": { "kind": "module", "key": "order" } } },
                { "code": "customer", "type": "reference", "label": { "zh-TW": "提貨客戶" }, "config": { "refTarget": { "kind": "module", "key": "firm" }{{Extra("pickup.customer")}} } },
                { "code": "contact", "type": "reference", "label": { "zh-TW": "提貨人" }, "config": { "refTarget": { "kind": "module", "key": "person" }{{Extra("pickup.contact")}} } }{{pickupGoods}} ] } ] }{{targetRows}}
          ],
          "conversions": [
            { "code": "pick-order-to-pickup", "name": { "zh-TW": "訂貨單轉提貨單" }, "active": true, "source": "order", "target": "pickup", "sourceStates": [],
              "header": { "sourceField": "pickup.fromOrder", "copy": [
                { "from": "order.subject", "to": "pickup.subject" }, { "from": "order.customer", "to": "pickup.customer" },
                { "from": "order.contact", "to": "pickup.contact" }{{copyGoods}} ] }{{conversionRows}} } ]
        }
        """;
    }

    /// <summary>附到參照欄位 config 的守衛片段：目標模組（套件代碼）的狀態必須是啟用的那個選項。</summary>
    public static string Guard(string module) => $$"""
        "refGuard": { "field": "{{module}}.state", "in": [ "on" ] }
        """;

    /// <summary>把公司或人員的狀態改成停用的那個選項。</summary>
    public async Task Disable(string module, long record)
    {
        var field = (await Module(module)).GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("type").GetString() == "enum");
        var off = field.GetProperty("options").EnumerateArray().Last().GetProperty("value").GetString();
        var res = await Put(record, new() { [field.GetProperty("key").GetString()!] = off });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    public static StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");

    public Task<HttpResponseMessage> Import(string json) => Admin.PostAsync($"{Apps}/packages/import", Body(json));

    public async Task Open(string? json = null)
    {
        var imported = await Import(json ?? Package());
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await imported.Content.ReadAsStringAsync());
        var opened = await Admin.PostAsJsonAsync($"{Apps}/packages/{AppId}/open", new { });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());
    }

    public async Task<JsonElement> Module(string module) => await JsonOf(await Admin.GetAsync($"{Base}/modules/{module}"));

    /// <summary>module 是模組鍵（pick-order），label 是欄位的繁中標籤。</summary>
    public async Task<JsonElement> Field(string module, string label) =>
        (await Module(module)).GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == label);

    public async Task<string> Key(string module, string label) => (await Field(module, label)).GetProperty("key").GetString()!;

    public async Task<long> Id(string module, string label) => (await Field(module, label)).GetProperty("id").GetInt64();

    /// <summary>用設計器的更新指令把上層過濾設到既有參照欄位上（filter 為 null 就清掉）。</summary>
    public async Task<HttpResponseMessage> SetFilter(string module, string label, object? filter)
    {
        var field = await Field(module, label);
        var id = field.GetProperty("id").GetInt64();
        var block = (await Module(module)).GetProperty("blocks").EnumerateArray()
            .Single(b => b.GetProperty("fields").EnumerateArray().Any(f => f.GetProperty("id").GetInt64() == id)).GetProperty("id").GetInt64();
        var config = JsonSerializer.Deserialize<Dictionary<string, object?>>(field.GetProperty("config").GetRawText())!;
        config["parentFilter"] = filter;
        return await Admin.PutAsJsonAsync($"{Base}/fields/{id}", new
        {
            type = field.GetProperty("type").GetString(), label = new Dictionary<string, string> { ["zh-TW"] = label }, blockId = block, config
        });
    }

    public async Task<object> Filter(string sourceModule, string source, string targetModule, string target, string? scope = null) =>
        new { sourceFieldId = await Id(sourceModule, source), targetFieldId = await Id(targetModule, target), scope };

    /// <summary>聯絡人依客戶過濾、明細收件人依表頭客戶過濾（兩個都經設計器設定）。</summary>
    public async Task SetStandardFilters()
    {
        var pickup = await SetFilter("pick-pickup", "提貨人", await Filter("pick-pickup", "提貨客戶", "pick-person", "所屬公司"));
        pickup.StatusCode.Should().Be(HttpStatusCode.OK, await pickup.Content.ReadAsStringAsync());
        var contact = await SetFilter("pick-order", "聯絡人", await Filter("pick-order", "客戶", "pick-person", "所屬公司"));
        contact.StatusCode.Should().Be(HttpStatusCode.OK, await contact.Content.ReadAsStringAsync());
        var receiver = await SetFilter("pick-row", "收件人", await Filter("pick-order", "客戶", "pick-person", "所屬公司", "header"));
        receiver.StatusCode.Should().Be(HttpStatusCode.OK, await receiver.Content.ReadAsStringAsync());
    }

    /// <summary>把模組授權給 sales 群組（全部資料），hidden 是對這個群組隱藏的欄位標籤。</summary>
    public async Task GrantSales(string module, params string[] hidden)
    {
        var salesId = (await JsonOf(await Admin.GetAsync($"{Base}/groups"))).EnumerateArray()
            .Single(g => g.GetProperty("key").GetString() == "sales").GetProperty("id").GetInt64();
        var fields = new List<object>();
        foreach (var label in hidden) fields.Add(new { fieldId = await Id(module, label), groupId = salesId, access = "hidden" });
        var res = await Admin.PutAsJsonAsync($"{Base}/modules/{module}/permissions", new
        {
            groups = new[] { new { groupId = salesId, privileges = new { read = true, add = true, edit = true, delete = false, printExport = false, pricing = false, approve = true }, scope = "all" } },
            users = Array.Empty<object>(), fields, options = Array.Empty<object>()
        });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    public async Task<long> CreateFirm(string name, bool states = false)
    {
        var values = new Dictionary<string, object?> { [await Key("pick-firm", "公司名稱")] = name };
        if (states) await Enable("pick-firm", "往來狀態", values);
        return await Create("pick-firm", values);
    }

    private async Task Enable(string module, string label, Dictionary<string, object?> values)
    {
        var field = await Field(module, label);
        values[field.GetProperty("key").GetString()!] = field.GetProperty("options")[0].GetProperty("value").GetString();
    }

    public async Task<long> CreatePerson(string name, long? firm, bool states = false)
    {
        var values = new Dictionary<string, object?> { [await Key("pick-person", "姓名")] = name };
        if (firm is not null) values[await Key("pick-person", "所屬公司")] = firm;
        if (states) await Enable("pick-person", "在職狀態", values);
        return await Create("pick-person", values);
    }

    public async Task<long> Create(string module, Dictionary<string, object?> values)
    {
        var res = await Post(module, values);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    public Task<HttpResponseMessage> Post(string module, Dictionary<string, object?> values, object? details = null, HttpClient? client = null) =>
        (client ?? Admin).PostAsJsonAsync($"{Base}/modules/{module}/records", new { values, details });

    public async Task<HttpResponseMessage> Put(long id, Dictionary<string, object?> values, object? details = null)
    {
        var current = await JsonOf(await Admin.GetAsync($"{Base}/records/{id}"));
        return await Admin.PutAsJsonAsync($"{Base}/records/{id}", new { values, rowVersion = current.GetProperty("rowVersion").GetString(), details });
    }

    public async Task<Dictionary<string, object?>> Order(string subject, long? customer, long? contact)
    {
        var values = new Dictionary<string, object?> { [await Key("pick-order", "主旨")] = subject };
        if (customer is not null) values[await Key("pick-order", "客戶")] = customer;
        if (contact is not null) values[await Key("pick-order", "聯絡人")] = contact;
        return values;
    }
}
