using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Reports;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static DynamicModules.WebAPITests.Dynamic.AccountingRig;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 會計 1.3.0（s3c5 實際出貨的版本，測試資源 Fixtures/apps-prev/accounting-1.3.0.json 取自 73e9a2498）升到 1.4.0（s3c6）；
/// 採購 3.0.0 → 3.1.0、庫存 4.4.0 → 4.5.0 由目前的內建檔倒推（兩份只差版號與已開票量欄位）。
/// 舊版目錄的主機開啟並建資料，再接同一個資料庫、用目前的內建目錄升級（同「重新啟動」）。
/// </summary>
public sealed class AccountingUpgradeFrom130Tests : IDisposable
{
    private readonly string _oldDir = Path.Combine(Path.GetTempPath(), $"dm-acc130-{Guid.NewGuid():N}");
    private readonly TestApp _old;
    private TestApp? _new;

    public AccountingUpgradeFrom130Tests()
    {
        Directory.CreateDirectory(_oldDir);
        foreach (var file in Directory.GetFiles(AppCatalog.DefaultDirectory, "*.app.json"))
            File.Copy(file, Path.Combine(_oldDir, Path.GetFileName(file)));
        File.Copy(Path.Combine(AppContext.BaseDirectory, "apps-prev", "accounting-1.3.0.json"), Path.Combine(_oldDir, "accounting.app.json"), true);
        Rewrite("purchase.app.json", p => StripBilledQty(p, "3.0.0"));
        Rewrite("inventory.app.json", p => StripBilledQty(p, "4.4.0"));
        var catalog = AppCatalog.Load(_oldDir);
        _old = new TestApp { ExtraServices = s => { s.RemoveAll<AppCatalog>(); s.AddSingleton(catalog); } };
        _old.Clock.Fixed = new DateTime(2026, 12, 16, 10, 0, 0);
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

    /// <summary>s3c6 在採購明細、進貨明細加的已開票量（會計整合的履約欄位）拿掉，版號退回。</summary>
    private static void StripBilledQty(JsonNode p, string version)
    {
        p["manifest"]!["version"] = version;
        var removed = 0;
        foreach (var m in p["modules"]!.AsArray())
            foreach (var b in m!["blocks"]!.AsArray())
            {
                var fields = b!["fields"]!.AsArray();
                foreach (var f in fields.Where(f => (string?)f!["code"] == "billedQty").ToList()) { fields.Remove(f); removed++; }
            }
        removed.Should().Be(1, "採購、庫存各只加了一個已開票量欄位");
    }

    private HttpClient NewAdmin()
    {
        if (_new is null)
        {
            _new = new TestApp(seedDemoPeople: false, sharedConnectionString: _old.ConnectionString);
            _new.Clock.Fixed = _old.Clock.Fixed;
        }
        return _new.AsUser();
    }

    private T Db<T>(TestApp app, Func<DynamicDbContext, T> body)
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var result = body(db);
        db.SaveForTests();
        return result;
    }

    private static Report VatSummary(DynamicDbContext db) =>
        db.Set<Report>().Single(r => r.Id == db.Set<AppReport>().Single(x => x.Code == "accVatSummary").ReportId);

    private string VersionOf(TestApp app, string key) => Db(app, db => db.Set<App>().Single(a => a.Key == key).PackageVersion);

    private static async Task UpgradeAsync(HttpClient admin, string app)
    {
        var res = await admin.PostAsJsonAsync($"{Apps}/{app}/upgrade/preview", new { });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var preview = await JsonOf(res);
        var items = preview.GetProperty("items").EnumerateArray()
            .Where(i => i.GetProperty("applicable").GetBoolean() && i.GetProperty("defaultSelected").GetBoolean())
            .Select(i => i.GetProperty("id").GetString()).ToArray();
        var applied = await admin.PostAsJsonAsync($"{Apps}/{app}/upgrade", new { token = preview.GetProperty("token").GetString(), items });
        applied.StatusCode.Should().Be(HttpStatusCode.OK, await applied.Content.ReadAsStringAsync());
    }

    private static async Task<long> PostDocAsync(AccountingRig acc, HttpClient c, string header, string line, Dictionary<string, object> values,
        decimal amount)
    {
        var h = await acc.F(header);
        var l = await acc.F(line);
        var res = await c.PostAsJsonAsync($"{Base}/modules/{acc.Key(header)}/records", new
        {
            values = values.ToDictionary(kv => h[kv.Key], kv => kv.Value),
            details = new Dictionary<string, object[]>
            {
                [acc.Key(line)] = [new { values = new Dictionary<string, object> { [l["品名"]] = "顧問費", [l["數量"]] = 1, [l["單價"]] = amount } }]
            }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync() + string.Join(",", h.Select(kv => $"{kv.Value}={kv.Key}")));
        return Id(await JsonOf(res));
    }

    private static async Task MoveAsync(AccountingRig acc, HttpClient c, string code, long id, string state, Dictionary<string, object> values)
    {
        var f = await acc.F(code);
        var body = values.ToDictionary(kv => f[kv.Key], kv => kv.Value);
        body[f["狀態"]] = await acc.Opt(code, "狀態", state);
        var current = await acc.GetAsync(id);
        var res = await c.PutAsJsonAsync($"{Base}/records/{id}", new { values = body, rowVersion = current.GetProperty("rowVersion").GetString() });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    private static bool? Bool(JsonElement record, string key) =>
        record.GetProperty("values").TryGetProperty(key, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;

    private static decimal? Value(JsonElement report, string id) =>
        report.GetProperty("statement").GetProperty("lines").EnumerateArray().Single(l => l.GetProperty("id").GetString() == id)
            .GetProperty("values").EnumerateArray().First() is { ValueKind: JsonValueKind.Number } v ? v.GetDecimal() : null;

    /// <summary>
    /// 最終審查必修 1（I-59）：同一期升級前開銷項（稅額 5,000）、升級後入帳可扣抵進項（稅額 3,000），401 的本期應納是 2,000，
    /// 不是只算升級後資料的 −3,000；升級前開立的銷項發票升級後照常能作廢（作廢鏡像進營業稅明細帳）。
    /// 另驗客製保留：改名的報表、取消分享的群組、群組多給的權限、報表上客戶加的跨應用程式文字條件（定義原樣、查詢語意不變）升級後都還在；
    /// 採購、庫存升到 s3c6 版。
    /// </summary>
    [Fact]
    public async Task From130_SalesBeforeUpgrade_PurchaseAfter_PayableCountsBoth_CustomizationsKept()
    {
        var oldAdmin = _old.AsUser();
        var inv = await InventoryRig.OpenAsync(oldAdmin, purchase: true, inventory: true);
        var acc = await AccountingRig.OpenAsync(oldAdmin);
        VersionOf(_old, "accounting").Should().Be("1.3.0");
        VersionOf(_old, "purchase").Should().Be("3.0.0");
        VersionOf(_old, "inventory").Should().Be("4.4.0");
        var customer = await PartnerAsync(oldAdmin, "晨曦機械");
        var sinv = await PostDocAsync(acc, oldAdmin, "sinv", "sinv-line", new() { ["客戶"] = customer }, 100000);
        await MoveAsync(acc, _old.AsUser(Clerk), "sinv", sinv, "已開立", new() { ["發票號碼"] = "AB00000001" });

        // 客製：營業稅明細帳報表改名、不再分享給會計查詢；會計查詢多給營業稅明細帳的列印匯出
        var viewer = Db(_old, db => db.Set<PermissionGroup>().AsEnumerable().Single(g => g.NameI18n.Resolve("zh-TW") == "會計查詢").Id);
        var vatProgram = Db(_old, db => db.Set<Module>().Single(m => m.Key == acc.Key("vat")).ProgramCode);
        Db(_old, db =>
        {
            var report = VatSummary(db);
            report.NameI18n = new Domain.ValueObjects.I18nText(new Dictionary<string, string> { ["zh-TW"] = "我們的進銷項" });
            db.Set<ReportShare>().RemoveRange(db.Set<ReportShare>().Where(s => s.ReportId == report.Id && s.GroupId == viewer));
            db.Set<GroupProgramPrivilege>().Single(p => p.GroupId == viewer && p.ProgramCode == vatProgram).CanPrint = true;
            return 0;
        });
        // 客製條件（修正第二輪建議 1）：同一份報表加跨應用程式的文字條件「往來對象（夥伴主檔）的名稱＝晨曦機械」
        var vatPartner = long.Parse((await acc.F("vat"))["往來對象"]["f_".Length..]);
        var partnerName = long.Parse((await FieldsByLabel(oldAdmin, BuiltInMasterTests.Partner))["名稱"]["f_".Length..]);
        var customDefinition = Db(_old, db =>
        {
            var report = VatSummary(db);
            var definition = ReportDefinition.Parse(report.DefinitionJson);
            report.DefinitionJson = ReportDefinition.Serialize(definition with
            {
                Filters = [.. definition.Filters, new ReportFilter(new ReportFieldRef("main", partnerName, vatPartner), "eq", JsonSerializer.SerializeToElement("晨曦機械"))]
            });
            return report.DefinitionJson;
        });

        var admin = NewAdmin();
        await UpgradeAsync(admin, "purchase");
        await UpgradeAsync(admin, "inventory");
        await UpgradeAsync(admin, "accounting");
        VersionOf(_new!, "accounting").Should().Be("1.6.0");   // ac2r；1.5.0 是 fl1；1.4.0 是 s3c6
        VersionOf(_new!, "purchase").Should().Be("3.5.0");   // s4p5 接收需求計畫的外購建議；3.4.0 是 s4p4 安全庫存補貨；3.3.0 是 gr1 請購單狀態的可修改群組；3.2.0 是 s4p1 請購單
        VersionOf(_new!, "inventory").Should().Be("4.9.0");   // s4p3 工令轉領料單與用料預留；4.7.0 是 fl1 出貨單簽收註記（4.6.0 是 s4p1 拿掉安全庫存）

        var renamed = Db(_new!, db => VatSummary(db));
        renamed.NameI18n.Resolve("zh-TW").Should().Be("我們的進銷項", "客戶改的報表名稱保留");
        Db(_new!, db => db.Set<ReportShare>().Any(s => s.ReportId == renamed.Id && s.GroupId == viewer)).Should().BeFalse("取消的分享不被補回");
        Db(_new!, db => db.Set<GroupProgramPrivilege>().Single(p => p.GroupId == viewer && p.ProgramCode == vatProgram).CanPrint).Should().BeTrue("群組權限的客製保留");

        var now = await AccountingRig.AttachAsync(admin);
        // 升版不補建、不改出廠記錄（I-13、#509）：1.3.0 已有進項的發票格式，但沒有 1.4.0 才有的「進項預設」，
        // 升級後由會計主管勾一個（手冊「從舊版升級」）；沒勾時每張進項發票要自己選格式
        var fmt = await now.F("invoice-format");
        var f21 = (await now.ListAsync("invoice-format")).Single(r => Str(r, fmt["格式代號"]) == "21");
        Bool(f21, fmt["進項預設"]).Should().BeNull("升版不改既有的出廠記錄");
        var flagged = await admin.PutAsJsonAsync($"{Base}/records/{Id(f21)}", new
        {
            values = new Dictionary<string, object> { [fmt["進項預設"]] = true },
            rowVersion = f21.GetProperty("rowVersion").GetString()
        });
        flagged.StatusCode.Should().Be(HttpStatusCode.OK, await flagged.Content.ReadAsStringAsync());
        var supplier = await PartnerAsync(admin, "青嵐五金", "供應商");
        var pinv = await PostDocAsync(now, admin, "pinv", "pinv-line", new() { ["供應商"] = supplier, ["賣方統編"] = "24681357" }, 60000);
        await MoveAsync(now, _new!.AsUser(Clerk), "pinv", pinv, "已入帳", new() { ["發票號碼"] = "QB00000001", ["賣方統編"] = "24681357" });

        var report = await now.RunAsync("營業稅申報彙總（401 對照）");
        Value(report, "outTax").Should().Be(5000, "升級前開立的銷項照常計入");
        Value(report, "inGoodsTax").Should().Be(3000);
        Value(report, "inAssetTax").Should().BeNull("沒有固定資產進項，資料列照常空白");
        Value(report, "payable").Should().Be(2000, "5,000 − 3,000：升級前的銷項也算進應納");

        // 升級前開立的發票升級後作廢：作廢事件照常寫鏡像，應納跟著變成留抵 −3,000
        var f = await now.F("sinv");
        var current = await now.GetAsync(sinv);
        var voided = await _new.AsUser(Manager).PutAsJsonAsync($"{Base}/records/{sinv}", new
        {
            values = new Dictionary<string, object> { [f["狀態"]] = await now.Opt("sinv", "狀態", "已作廢"), [f["作廢原因"]] = "開錯客戶" },
            rowVersion = current.GetProperty("rowVersion").GetString()
        });
        voided.StatusCode.Should().Be(HttpStatusCode.OK, await voided.Content.ReadAsStringAsync());
        var after = await now.RunAsync("營業稅申報彙總（401 對照）");
        Value(after, "outTax").Should().Be(0);
        Value(after, "payable").Should().Be(-3000);

        // 客製條件原樣保留、查詢語意不變：只剩晨曦機械（銷項與它的作廢鏡像），升級後入帳的青嵐五金進項不出現
        renamed.DefinitionJson.Should().Be(customDefinition, "客戶加的跨應用程式文字條件升級後原樣保留，不被換成選項或洗掉");
        var filtered = await now.RunAsync("我們的進銷項");
        var directions = filtered.GetProperty("groups").EnumerateArray().Select(g => g.GetProperty("groupLabels")[0].GetString()).Distinct().ToList();
        directions.Should().Equal(["銷項"], "同期有青嵐五金的進項（401 的進項稅額 3,000），條件照舊把它排除");
    }
}
