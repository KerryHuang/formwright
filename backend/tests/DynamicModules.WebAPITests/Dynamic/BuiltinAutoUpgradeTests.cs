using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 內建銷售 1.4.0 → 1.5.0、庫存 2.1.0 → 2.2.0 的升級回歸（s2e §4.9 第 2 條、§4.12；審查 4）。
/// 舊版由目前的內建檔倒推（本段對這兩份檔只改了這幾處：版號、格式 15、訂單 confirmed → shipped 的 auto、
/// confirmed → completed 換回 shipped → confirmed、庫存 fromSales 來源的 where），用舊版目錄的主機開啟，
/// 再接同一個資料庫、用目前的內建目錄升級（同「重新啟動」）。
/// </summary>
public sealed class BuiltinAutoUpgradeTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private readonly string _oldDir = Path.Combine(Path.GetTempPath(), $"dm-oldapps-{Guid.NewGuid():N}");
    private readonly TestApp _old;
    private TestApp? _new;

    public BuiltinAutoUpgradeTests()
    {
        Directory.CreateDirectory(_oldDir);
        foreach (var file in Directory.GetFiles(AppCatalog.DefaultDirectory, "*.app.json"))
            File.Copy(file, Path.Combine(_oldDir, Path.GetFileName(file)));
        Rewrite("sales.app.json", OldSales);
        Rewrite("inventory.app.json", OldInventory);
        // 會計舊版從 1.5.0 夾具（格式 39）倒回去，現行套件之後新增的鍵不用逐版剝除
        File.Copy(Path.Combine(AppContext.BaseDirectory, "apps-prev", "accounting-1.5.0.json"), Path.Combine(_oldDir, "accounting.app.json"), true);
        // 會計 1.0.0（s3c2）：沒有出廠過帳設定（#509 的 {by, value} 是格式 33），也沒有 s3c4 的銷項發票、折讓、營業稅明細帳（格式 34）
        Rewrite("accounting.app.json", p =>
        {
            p["formatVersion"] = 30;
            p["manifest"]!["version"] = "1.0.0";
            var seeds = p["seedRecords"]!.AsArray();
            foreach (var seed in seeds.Where(x => (string?)x!["module"] == "posting").ToList()) seeds.Remove(seed);
            StripSalesInvoicing(p);
        });
        // 新版生產的訂單工令整合讀訂單明細的換算率與庫存單位數量，舊版銷售沒有這兩欄；完工入庫整合引用批號模組（s2g5），舊版庫存沒有。
        // 本測試不開生產，用前一版 3.4.0（還沒有引用這些的 MRP，s4p5）拿掉兩個整合讓目錄載得進來
        File.Copy(Path.Combine(AppContext.BaseDirectory, "apps-prev", "production-3.4.0.json"), Path.Combine(_oldDir, "production.app.json"), true);
        Rewrite("production.app.json", p =>
        {
            var integrations = p["integrations"]!.AsArray();
            foreach (var g in integrations.Where(i => (string?)i!["code"] is "fromSales" or "toInventory").ToList()) integrations.Remove(g);
        });
        // 新版採購的補貨讀庫存的餘額與預留（s4p4），舊版庫存沒有；本測試不開採購，換成沒有補貨的 3.3.0
        File.Copy(Path.Combine(AppContext.BaseDirectory, "apps-prev", "purchase-3.3.0.json"), Path.Combine(_oldDir, "purchase.app.json"), overwrite: true);
        var catalog = AppCatalog.Load(_oldDir);
        _old = new TestApp { ExtraServices = s => { s.RemoveAll<AppCatalog>(); s.AddSingleton(catalog); } };
    }

    public void Dispose()
    {
        _new?.Dispose();
        _old.Dispose();
        Directory.Delete(_oldDir, true);
    }

    private void Rewrite(string file, Action<JsonNode> change)
    {
        var path = Path.Combine(_oldDir, file);
        var node = JsonNode.Parse(File.ReadAllText(path))!;
        change(node);
        File.WriteAllText(path, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>s2g1（格式 19）才有的鍵：查表、位數來源、每單位價格、追溯 derive、被引用後鎖定，以及單位欄位的帶值鏈。</summary>
    private static void StripUnitKeys(JsonNode? node)
    {
        if (node is JsonArray array)
        {
            // 舊版沒有換算率與庫存單位數量欄位，轉換也不照抄換算率
            foreach (var added in array.Where(IsUnitAddition).ToList()) array.Remove(added);
            foreach (var child in array) StripUnitKeys(child);
        }
        if (node is not JsonObject o) return;
        if (o["config"] is JsonObject config)
        {
            foreach (var key in new[] { "lookup", "scaleFrom", "perUnitOf", "derive", "lockWhenReferenced" }) config.Remove(key);
            if ((string?)o["code"] == "unit") config.Remove("defaultChain");
        }
        foreach (var (_, child) in o) StripUnitKeys(child);
    }

    private static bool IsUnitAddition(JsonNode? n) => n is JsonObject o
        && ((string?)o["code"] is "unitRatio" or "stockQty" or "openStockQty" or "docUnit" or "docQty" || ((string?)(o["from"] as JsonValue))?.EndsWith(".unitRatio", StringComparison.Ordinal) == true
        || (string?)(o["to"] as JsonValue) is "move.docUnit" or "move.docQty" or "move.unitRatio");

    /// <summary>格式 31（hr1b、sales 3.3.0）才有的鍵：模組 subject、檢視 mineOnly 與用了 isMe／userActive 的檢視、本部門範圍（舊版是全部）。</summary>
    private static void StripSubjectKeys(JsonNode p)
    {
        foreach (var module in (p["modules"]?.AsArray() ?? []).OfType<JsonObject>())
        {
            module.Remove("subject");
            if (module["views"] is JsonArray views)
            {
                foreach (var v in views.Where(v => v!["filter"]?.ToJsonString() is { } f && (f.Contains("\"isMe\"") || f.Contains("\"userActive\""))).ToList()) views.Remove(v);
                foreach (var v in views.OfType<JsonObject>()) v.Remove("mineOnly");
            }
            foreach (var perm in (module["permissions"]?.AsArray() ?? []).OfType<JsonObject>())
                if ((string?)perm["scope"] is "department" or "departmentTree") perm["scope"] = "all";
        }
    }

    /// <summary>拿掉 s3c4（會計 1.2.0）加的發票格式、銷項發票、折讓、營業稅明細帳，s3c5（1.3.0）加的收款單、應收帳齡、收款天數，s3c6（1.4.0）加的進項發票、進貨折讓、付款、應付帳齡、401 對照，與引用它們的一切（欄位、事件、整合、報表、出廠記錄）。</summary>
    internal static void StripSalesInvoicing(JsonNode p)
    {
        string[] marks = ["\"invoice-format", "\"sinv", "\"sallow", "\"vat", "acc-sinv", "acc-sallow", "acc-vat", "acc-invoice-format", "accVatSummary",
            // 收款：傳票與手動傳票本來就有「收款」類別選項（receipt），比對要避開它
            "acc-receipt", "\"receipt-line", "\"receipt.", "\"module\":\"receipt\"", "accArAging", "\"arTermDays", "\"arMonthEnd",
            // s3c6（1.4.0）的進項發票、進貨折讓、付款、應付帳齡、401 對照與主檔貢獻；傳票類別也有「付款」選項（payment），同樣避開
            "\"pinv", "\"pallow", "acc-pinv", "acc-pallow", "acc-payment", "\"payment-line", "\"payment.", "\"module\":\"payment\"", "accApAging", "acc401",
            "\"apTermDays", "\"apMonthEnd", "\"billPolicy", "\"expenseAccount", "\"inputTaxAccount", "\"defaultPurchase"];
        void Walk(JsonNode? node)
        {
            if (node is JsonObject o) foreach (var kv in o.ToList()) Walk(kv.Value);
            if (node is not JsonArray a) return;
            // 先往內剝（例：期間鎖的成員），剝完整個項目仍引用到才拿掉整項
            foreach (var item in a.ToList())
            {
                Walk(item);
                if (item is JsonObject && marks.Any(item.ToJsonString().Contains)) a.Remove(item);
            }
        }
        p.AsObject().Remove("integrations");   // 整合（訂單、出貨開票）是 1.2.0 才有
        Walk(p);
        // 剝完變空的頂層宣告（例：只有發票、折讓用到的頂層 traceTotals，格式 32 才有）整個拿掉
        foreach (var key in p.AsObject().Where(kv => kv.Value is JsonArray { Count: 0 } && kv.Key is "traceTotals" or "ledgers" or "integrations").Select(kv => kv.Key).ToList())
            p.AsObject().Remove(key);
    }

    internal static void OldSales(JsonNode p)
    {
        StripUnitKeys(p);
        StripSubjectKeys(p);
        // s2g4（2.1.0）才有的「搭配庫存」整合（出貨倉、已預留、缺量）
        var integrations = p["integrations"]!.AsArray();
        integrations.Remove(integrations.Single(i => (string?)i!["code"] == "withInventory"));
        foreach (var m in p["modules"]!.AsArray()) m!.AsObject().Remove("copy");   // s4p2（3.5.0、格式 37）才有的報價複製
        p["formatVersion"] = 23; // txh：舊版仍帶稅別、幣別（格式 23 才支援），格式不再倒回 15
        p["manifest"]!["version"] = "1.4.0";
        // s3b3（3.1.0、格式 26）才有的小計與前 3 大客戶報表；s3b4（3.2.0、格式 27）才有的接單摘要
        var reports = p["reports"]!.AsArray();
        foreach (var r in reports.Where(r => (string?)r!["code"] is "orderAmountBySalesCustomer" or "orderTop3CustomersBySales" or "orderSummaryMonthly").ToList()) reports.Remove(r);
        var transitions = p["workflows"]!.AsArray().Single(w => (string?)w!["module"] == "order")!["transitions"]!.AsArray();
        transitions.Single(t => (string?)t!["from"] == "confirmed" && (string?)t!["to"] == "shipped")!.AsObject().Remove("auto").Should().BeTrue();
        var completed = transitions.Single(t => (string?)t!["from"] == "confirmed" && (string?)t!["to"] == "completed")!;
        completed["from"] = "shipped";
        completed["to"] = "confirmed";
        // s2f（1.6.0）才有的變更中：狀態、轉移、選項一併拿掉
        foreach (var t in transitions.Where(t => (string?)t!["from"] == "changing" || (string?)t!["to"] == "changing").ToList()) transitions.Remove(t);
        var order = p["workflows"]!.AsArray().Single(w => (string?)w!["module"] == "order")!;
        var states = order["states"]!.AsArray();
        states.Remove(states.Single(s => (string?)s!["option"] == "changing"));
        var status = p["modules"]!.AsArray().Single(m => (string?)m!["code"] == "order")!["blocks"]!.AsArray()
            .SelectMany(b => b!["fields"]!.AsArray()).Single(f => (string?)f!["code"] == "status")!["options"]!.AsArray();
        status.Remove(status.Single(o => (string?)o!["code"] == "changing"));
        // s2f（1.6.0）才有的超交容許 %：明細欄位、品項與夥伴貢獻、數量的 toleranceField 一併拿掉
        foreach (var fields in p.AsObject().SelectMany(Fields).ToList())
        {
            foreach (var f in fields.Where(f => (string?)f!["code"] == "overDeliveryPercent").ToList()) fields.Remove(f);
            foreach (var f in fields) (f!["config"] as JsonObject)?.Remove("toleranceField");
        }
    }

    private static IEnumerable<JsonArray> Fields(KeyValuePair<string, JsonNode?> property) => property.Value switch
    {
        JsonObject o when o["fields"] is JsonArray a => [a, .. o.SelectMany(Fields)],
        JsonObject o => o.SelectMany(Fields),
        JsonArray a => a.OfType<JsonObject>().SelectMany(n => Fields(new(property.Key, n))),
        _ => []
    };

    internal static void OldInventory(JsonNode p)
    {
        // 異動模組的欄位保留新版（生產的完工入庫整合寫這些欄位，舊版庫存要載得進來），只拿掉本包事件對它們的寫入
        var modules = p["modules"]!.AsArray();
        var move = modules.Single(m => (string?)m!["code"] == "move")!;
        var keptMove = move.DeepClone();
        StripUnitKeys(p);
        modules[modules.IndexOf(modules.Single(m => (string?)m!["code"] == "move"))] = keptMove;
        // 舊版異動直接寫明細數量
        foreach (var set in p["events"]!.AsArray().SelectMany(e => e!["effects"]!.AsArray()).SelectMany(x => x!["set"]?.AsArray() ?? []))
        {
            if (set!["from"]?["field"] is JsonValue from) set["from"]!["field"] = from.GetValue<string>().Replace(".stockQty", ".qty");
            if (set["formula"]?["expr"] is JsonValue expr) set["formula"]!["expr"] = expr.GetValue<string>().Replace(".stockQty", ".qty");
        }
        // fl1（4.7.0、格式 39）才有的出貨單簽收註記：兩個入帳後仍可補欄位與出廠檢視「簽收單未回收」
        var shipment = modules.Single(m => (string?)m!["code"] == "shipment")!.AsObject();
        shipment.Remove("views");
        foreach (var b in shipment["blocks"]!.AsArray())
            foreach (var f in b!["fields"]!.AsArray().Where(f => (string?)f!["code"] is "signReturned" or "signDate").ToList()) b["fields"]!.AsArray().Remove(f);
        p["formatVersion"] = 23; // txh：同上
        p.AsObject().Remove("periodLocks"); // s3b2（4.1.0）才有的庫存月結，格式 25 起才收
        p.AsObject().Remove("traceTotals"); // s3c3（4.3.0、格式 32）才有的出貨明細已退回量
        foreach (var b in p["modules"]!.AsArray().Single(m => (string?)m!["code"] == "shipment-line")!["blocks"]!.AsArray())
            foreach (var f in b!["fields"]!.AsArray().Where(f => (string?)f!["code"] == "returnedQty").ToList()) b["fields"]!.AsArray().Remove(f);
        var invReports = p["reports"]!.AsArray(); // s3b4（4.2.0、格式 27）才有的庫存進出存
        foreach (var r in invReports.Where(r => (string?)r!["code"] == "invStockMovement").ToList()) invReports.Remove(r);
        p["manifest"]!["version"] = "2.1.0";
        var fromSales = p["integrations"]!.AsArray().Single(i => (string?)i!["code"] == "fromSales")!;
        foreach (var t in fromSales["traceTotals"]!.AsArray()) t!.AsObject().Remove("where");
        StripLots(p);
        StripStockDocs(p);
        StripReturns(p);
        StripAllocation(p);
    }

    /// <summary>s2g5 才有的批號：批號主檔與分配子表、已分配彙總、異動的批號、品項的批號欄位、批號事件與檢查、不可負依批號。</summary>
    private static void StripLots(JsonNode p)
    {
        string[] added = ["lot", "receipt-lot", "shipment-lot", "transfer-lot", "misc-lot", "issue-lot", "adjust-lot", "sreturn-lot", "preturn-lot"];
        void RemoveWhere(JsonArray array, Func<JsonNode?, bool> match)
        {
            foreach (var n in array.Where(match).ToList()) array.Remove(n);
        }
        RemoveWhere(p["modules"]!.AsArray(), n => added.Contains((string?)n!["code"]));
        foreach (var m in p["modules"]!.AsArray())
            foreach (var b in m!["blocks"]!.AsArray())
                RemoveWhere(b!["fields"]!.AsArray(), f => (string?)f!["code"] is "lotQty" or "lotControlled" || (string?)m["code"] == "move" && (string?)f!["code"] == "lot");
        foreach (var c in p["contributions"]?.AsArray() ?? [])
            RemoveWhere(c!["fields"]!.AsArray(), f => (string?)f!["code"] is "lotControlled" or "expiryControlled" or "expiryWarnDays" or "shelfLifeDays");
        foreach (var e in p["events"]!.AsArray())
        {
            var effects = e!["effects"]!.AsArray();
            RemoveWhere(effects, fx => (string?)fx!["code"] is "lot" || ((string?)fx!["code"])?.EndsWith("-lot") == true);
            foreach (var fx in effects) fx!.AsObject().Remove("eachWhere");
        }
        foreach (var c in p["conversions"]?.AsArray() ?? []) c!["lines"]?.AsObject().Remove("subLines");
        RemoveWhere(p["checks"]!.AsArray(), c => (string?)c!["code"] is "inv-lot-unique" or "inv-lot-expired-ship" or "inv-lot-expired-issue" or "inv-sreturn-lot-within" or "inv-preturn-lot-within" || c!["onEnter"] is not null);
        foreach (var c in p["checks"]!.AsArray().Where(c => (string?)c!["code"] == "inv-no-negative-stock"))
            RemoveWhere(c!["groupBy"]!.AsArray(), g => (string?)g == "move.lot");
        RemoveWhere(p["reports"]!.AsArray(), r => (string?)r!["code"] is "invLotBalance" or "invLotTrace");
        // r4 列印範本在明細列下列子表（批號分配）：子表模組拿掉後迴圈也拿掉（fix3 回歸）
        foreach (var t in p["printTemplates"]?.AsArray() ?? [])
            if (t!["body"] is JsonValue body && body.TryGetValue<string>(out var text))
                t["body"] = System.Text.RegularExpressions.Regex.Replace(text, @"\{\{#each [a-z]+-lot\}\}.*?\{\{/each\}\}", "", System.Text.RegularExpressions.RegexOptions.Singleline);
    }

    /// <summary>s2g4 才有的預留：預留帳模組與分錄、餘額定義、倉庫的計入可用量旗標、預留與釋放事件、已預留履約與帶出貨倉。</summary>
    private static void StripAllocation(JsonNode p)
    {
        void RemoveWhere(JsonArray array, Func<JsonNode?, bool> match)
        {
            foreach (var n in array.Where(match).ToList()) array.Remove(n);
        }
        RemoveWhere(p["modules"]!.AsArray(), n => (string?)n!["code"] == "reserve");
        foreach (var fields in p.AsObject().SelectMany(Fields).ToList()) RemoveWhere(fields, f => (string?)f!["code"] == "countsAvailable");
        RemoveWhere(p["ledgers"]!.AsArray(), n => (string?)n!["module"] == "reserve");
        foreach (var l in p["ledgers"]!.AsArray()) l!.AsObject().Remove("balance");
        var fromSales = p["integrations"]!.AsArray().Single(i => (string?)i!["code"] == "fromSales")!;
        RemoveWhere(fromSales["fields"]!.AsArray(), n => (string?)n!["module"] == "reserve");
        RemoveWhere(fromSales["traceTotals"]!.AsArray(), n => (string?)n!["module"] == "reserve");
        fromSales.AsObject().Remove("events");
        foreach (var c in fromSales["conversions"]!.AsArray())
            if (c!["header"]?["copy"] is JsonArray copy) RemoveWhere(copy, n => ((string?)n!["from"])?.EndsWith(".shipWarehouse") == true);
    }

    /// <summary>s2g3 才有的調撥、雜項、領退料與領料帳：模組、流程、事件、分錄與生產整合。</summary>
    private static void StripStockDocs(JsonNode p)
    {
        string[] added = ["transfer", "transfer-line", "misc", "misc-line", "issue", "issue-line", "issue-use"];
        void RemoveWhere(JsonArray array, Func<JsonNode?, bool> match)
        {
            foreach (var n in array.Where(match).ToList()) array.Remove(n);
        }
        RemoveWhere(p["modules"]!.AsArray(), n => added.Contains((string?)n!["code"]));
        RemoveWhere(p["workflows"]!.AsArray(), n => added.Contains((string?)n!["module"]));
        RemoveWhere(p["events"]!.AsArray(), n => added.Contains((string?)n!["source"]));
        RemoveWhere(p["ledgers"]!.AsArray(), n => added.Contains((string?)n!["module"]));
        RemoveWhere(p["integrations"]!.AsArray(), n => (string?)n!["code"] == "fromProduction");
        if (p["printTemplates"] is JsonArray templates) RemoveWhere(templates, n => added.Contains((string?)n!["module"]));   // r4 的調撥單範本
    }

    /// <summary>s2g2（格式 20）才有的銷貨與採購退回：四個模組與其流程、事件、檢查、轉換、整合欄位與履約來源，以及進貨的 fulfills。</summary>
    private static void StripReturns(JsonNode p)
    {
        string[] added = ["sreturn", "sreturn-line", "preturn", "preturn-line"];
        bool IsAdded(JsonNode? n, string key) => added.Contains((string?)n?[key]);
        void RemoveWhere(JsonArray array, Func<JsonNode?, bool> match)
        {
            foreach (var n in array.Where(match).ToList()) array.Remove(n);
        }
        RemoveWhere(p["modules"]!.AsArray(), n => IsAdded(n, "code"));
        RemoveWhere(p["workflows"]!.AsArray(), n => IsAdded(n, "module"));
        RemoveWhere(p["checks"]!.AsArray(), n => IsAdded(n, "module"));
        RemoveWhere(p["events"]!.AsArray(), n => ((string?)n!["code"])!.Contains("return"));
        p.AsObject().Remove("conversions");
        foreach (var integration in p["integrations"]!.AsArray())
        {
            RemoveWhere(integration!["fields"]!.AsArray(), n => IsAdded(n, "module"));
            // 採購的已進貨量（含進貨來源）整段是 s2g2 才加的
            if ((string?)integration["code"] == "fromPurchase") integration.AsObject().Remove("traceTotals");
            else RemoveWhere(integration["traceTotals"]!.AsArray(), n => IsAdded(n, "module"));
            foreach (var c in integration["conversions"]!.AsArray()) c!["lines"]?.AsObject().Remove("fulfills");
        }
    }

    private T Db<T>(TestApp app, Func<DynamicDbContext, T> body)
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var result = body(db);
        db.SaveForTests();
        return result;
    }

    private long OptionOf(TestApp app, string name) => Db(app, db =>
        db.Set<AppOption>().Single(o => o.AppId == db.Set<App>().Single(a => a.Key == "sales").Id && o.Name == name).OptionId);

    private Workflow OrderWorkflow(TestApp app) => Db(app, db =>
        db.Set<Workflow>().AsNoTracking().Single(w => w.ModuleId == db.Set<Module>().Single(m => m.Key == SalesRig.Order).Id));

    /// <summary>開舊版銷售與庫存（不開採購），回訂單狀態的幾個選項 id。</summary>
    private async Task<(long Confirmed, long Shipped, long Completed, long Cancelled, long Draft)> OpenOldAsync()
    {
        await new SalesRig(_old).OpenAsync("sales");
        await InventoryRig.OpenAsync(_old.AsUser(), purchase: false);
        Db(_old, db => db.Set<App>().Single(a => a.Key == "sales").PackageVersion).Should().Be("1.4.0");
        Db(_old, db => db.Set<App>().Single(a => a.Key == "inventory").PackageVersion).Should().Be("2.1.0");
        return (OptionOf(_old, "order.confirmed"), OptionOf(_old, "order.shipped"), OptionOf(_old, "order.completed"),
            OptionOf(_old, "order.cancelled"), OptionOf(_old, "order.draft"));
    }

    private HttpClient NewAdmin()
    {
        _new ??= new TestApp(seedDemoPeople: false, sharedConnectionString: _old.ConnectionString);
        return _new.AsUser();
    }

    private static async Task<JsonElement> PreviewAsync(HttpClient admin, string app)
    {
        var res = await admin.PostAsJsonAsync($"{Apps}/{app}/upgrade/preview", new { });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private static JsonElement Item(JsonElement preview, string id) =>
        preview.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == id);

    private static async Task<HttpResponseMessage> ApplyDefaultsAsync(HttpClient admin, string app, JsonElement preview)
    {
        var items = preview.GetProperty("items").EnumerateArray()
            .Where(i => i.GetProperty("applicable").GetBoolean() && i.GetProperty("defaultSelected").GetBoolean())
            .Select(i => i.GetProperty("id").GetString()).ToArray();
        return await admin.PostAsJsonAsync($"{Apps}/{app}/upgrade", new { token = preview.GetProperty("token").GetString(), items });
    }

    private const string Auto = "transition:order:confirmed>shipped", Reverse = "transition:order:shipped>confirmed";

    /// <summary>
    /// #509：會計 1.0.0 → 1.4.0（s3c6 起；1.3.0 是 s3c5；原本是 1.1.0、1.2.0）照「升版不比對、不重建」，不補建出廠過帳設定；客戶自己建的過帳設定與科目對應不被覆蓋。
    /// </summary>
    [Fact]
    public async Task Accounting100To110_FactoryPostingRolesAreNotBackfilled_ExistingKept()
    {
        var rig = await AccountingRig.OpenAsync(_old.AsUser(), assignMembers: false);
        Db(_old, db => db.Set<App>().Single(a => a.Key == "accounting").PackageVersion).Should().Be("1.0.0");
        (await rig.ListAsync("posting")).Should().BeEmpty();
        var f = await rig.F("posting");
        var mine = await rig.AccountAsync("1131");
        var created = await rig.Admin.PostAsJsonAsync($"{Base}/modules/{rig.Key("posting")}/records", new
        {
            values = new Dictionary<string, object> { [f["角色代碼"]] = "ar", [f["名稱"]] = "自訂應收", [f["科目"]] = mine }
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());

        var admin = NewAdmin();
        var preview = await PreviewAsync(admin, "accounting");
        var res = await ApplyDefaultsAsync(admin, "accounting", preview);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        Db(_new!, db => db.Set<App>().Single(a => a.Key == "accounting").PackageVersion).Should().Be("1.6.0");   // ac2r 已結清可折讓；   // fl1 折讓證明單入帳後可補；1.4.0 是 s3c6

        var after = (await JsonOf(await admin.GetAsync($"{Base}/modules/{rig.Key("posting")}/records/paged?currentPage=1&pagesSize=500")))
            .GetProperty("items").EnumerateArray().ToList();
        after.Should().ContainSingle("升版不補建出廠過帳設定");
        AccountingRig.Str(after[0], f["名稱"]).Should().Be("自訂應收");
        AccountingRig.Num(after[0], f["科目"]).Should().Be(mine, "客戶的科目對應不被覆蓋");
    }

    [Fact]
    public async Task Sales140To150_Uncustomized_ReverseRemoved_CustomizationsKept_ExportReimports()
    {
        var s = await OpenOldAsync();
        // 客製：取消狀態改名、草稿 → 取消多一個群組、自己加一條取消 → 草稿、出貨轉換的超轉容許
        var salesGroup = Db(_old, db => db.Set<PermissionGroup>().Single(g => g.Key == "sales").Id);
        Db(_old, db =>
        {
            db.Set<FieldOption>().Single(o => o.Id == s.Cancelled).LabelI18n = new Domain.ValueObjects.I18nText(new Dictionary<string, string> { ["zh-TW"] = "作廢" });
            var wf = db.Set<Workflow>().Single(w => w.ModuleId == db.Set<Module>().Single(m => m.Key == SalesRig.Order).Id);
            wf.Transitions = [.. wf.Transitions.Select(t => t.From == s.Draft && t.To == s.Cancelled ? t with { GroupIds = [.. t.GroupIds, salesGroup] } : t),
                new WorkflowTransition(s.Cancelled, s.Draft, [salesGroup])];
            var conversion = db.Set<Conversion>().Single(c => c.Key == "inv-order-to-shipment");
            conversion.Definition = conversion.Definition.WithTolerance(5);
            return 0;
        });
        var admin = NewAdmin();

        var preview = await PreviewAsync(admin, "sales");
        var reverse = Item(preview, Reverse);
        reverse.GetProperty("category").GetString().Should().Be("removedInNew");
        reverse.GetProperty("applicable").GetBoolean().Should().BeTrue(reverse.ToString());
        reverse.GetProperty("defaultSelected").GetBoolean().Should().BeTrue();
        var auto = Item(preview, Auto);
        auto.GetProperty("applicable").GetBoolean().Should().BeTrue(auto.ToString());
        auto.GetProperty("dependsOn").EnumerateArray().Select(d => d.GetString()).Should().Contain(Reverse);
        var res = await ApplyDefaultsAsync(admin, "sales", preview);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());

        var wf = OrderWorkflow(_new!);
        wf.Find(s.Confirmed, s.Shipped)!.Auto.Should().NotBeNull();
        wf.Find(s.Shipped, s.Confirmed).Should().BeNull("未客製的舊反向跟著移除");
        wf.Find(s.Confirmed, s.Completed).Should().NotBeNull();
        wf.Find(s.Draft, s.Cancelled)!.GroupIds.Should().Contain(salesGroup, "客製群組保留");
        wf.Find(s.Cancelled, s.Draft).Should().NotBeNull("無關的客製轉移保留");
        Db(_new!, db => db.Set<FieldOption>().Single(o => o.Id == s.Cancelled).LabelI18n.Resolve("zh-TW")).Should().Be("作廢");
        Db(_new!, db => db.Set<App>().Single(a => a.Key == "sales").PackageVersion).Should().Be("3.6.0");   // s4p5 加未出庫存單位量；3.5.0 是 s4p2 報價可複製；3.4.0 是 s3c4 加已開票量

        // 庫存 2.1.0 → 2.2.0：出貨來源加 where，超轉容許保留
        var inventory = await PreviewAsync(admin, "inventory");
        var applied = await ApplyDefaultsAsync(admin, "inventory", inventory);
        applied.StatusCode.Should().Be(HttpStatusCode.OK, await applied.Content.ReadAsStringAsync());
        Db(_new!, db => db.Set<App>().Single(a => a.Key == "inventory").PackageVersion).Should().Be("4.9.0");   // s4p3 工令轉領料單與用料預留；4.7.0 是 fl1 出貨單簽收註記；4.6.0 是 s4p1 拿掉安全庫存（4.5.0 是 s3c6 進貨明細加已開票量、4.4.0 是 s3c4 出貨明細）
        // fl1 T-AN19：出貨單補上兩個入帳後仍可補的欄位與出廠檢視「簽收單未回收」（格式 39 隨預設勾選一起套）
        Db(_new!, db =>
        {
            var shipment = db.Set<Module>().Single(m => m.Key == "inv-shipment").Id;
            var flagged = db.Set<Field>().Where(f => f.ModuleId == shipment && f.Status == FieldStatus.Active).AsEnumerable()
                .Where(f => f.Config.EditableAfterBooking).Select(f => f.LabelI18n.Resolve("zh-TW")).ToList();
            flagged.Should().BeEquivalentTo("簽收單已回收", "簽收日期");
            db.Set<ListView>().Count(v => v.ModuleId == shipment && v.OwnerUserId == null).Should().Be(1, "出廠檢視「簽收單未回收」");
            return 0;
        });
        Db(_new!, db => db.Set<TraceTotalSource>().Count(x => x.IntegrationCode == "")).Should().Be(1, "4.3.0 的同積木包履約來源（出貨明細已退回量，s3c3 K-04）升級時建立");
        Db(_new!, db => db.Set<TraceTotalSource>().Count(x => x.Where != null)).Should().Be(2, "出貨明細補上 where，s2g2 新增的銷退明細來源也帶 where；本測試沒開採購，fromPurchase 的來源不建");
        Db(_new!, db => db.Set<Conversion>().Single(c => c.Key == "inv-order-to-shipment").Definition.Lines!.TolerancePercent).Should().Be(5);

        // 匯出再匯入（換個 id 才不撞內建）：新版的反向互斥規則照樣過
        var exported = JsonNode.Parse(await (await admin.GetAsync($"{Apps}/sales/export")).Content.ReadAsStringAsync())!;
        var order = exported["workflows"]!.AsArray().Single(w => (string?)w!["module"] == "order")!["transitions"]!.AsArray();
        order.Should().NotContain(t => (string?)t!["from"] == "shipped" && (string?)t!["to"] == "confirmed");
        order.Single(t => (string?)t!["from"] == "confirmed" && (string?)t!["to"] == "shipped")!["auto"].Should().NotBeNull();
        exported["manifest"]!["id"] = "sales-copy";
        var reimport = await admin.PostAsync($"{Apps}/packages/import", new StringContent(exported.ToJsonString(), System.Text.Encoding.UTF8, "application/json"));
        reimport.StatusCode.Should().Be(HttpStatusCode.Created, await reimport.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Sales140To150_ReverseCustomized_AutoBlockedWithReason_OthersApply()
    {
        var s = await OpenOldAsync();
        var salesGroup = Db(_old, db => db.Set<PermissionGroup>().Single(g => g.Key == "sales").Id);
        // 客戶讓業務也能把已出貨退回已確認
        Db(_old, db =>
        {
            var wf = db.Set<Workflow>().Single(w => w.ModuleId == db.Set<Module>().Single(m => m.Key == SalesRig.Order).Id);
            wf.Transitions = [.. wf.Transitions.Select(t => t.From == s.Shipped && t.To == s.Confirmed ? t with { GroupIds = [.. t.GroupIds, salesGroup] } : t)];
            return 0;
        });
        var admin = NewAdmin();

        var preview = await PreviewAsync(admin, "sales");
        var auto = Item(preview, Auto);
        auto.GetProperty("applicable").GetBoolean().Should().BeFalse();
        auto.GetProperty("reason").GetString().Should().Be("autoReplacesCustomized");
        auto.GetProperty("detail").GetString().Should().Contain(Reverse);
        Item(preview, Reverse).GetProperty("applicable").GetBoolean().Should().BeFalse("客製過的不替客戶移除");

        var res = await ApplyDefaultsAsync(admin, "sales", preview);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var wf = OrderWorkflow(_new!);
        wf.AutoTransitions.Should().BeEmpty("沒套 auto，也沒有違反第 2 條的組合");
        wf.Find(s.Shipped, s.Confirmed)!.GroupIds.Should().Contain(salesGroup);
    }
}
