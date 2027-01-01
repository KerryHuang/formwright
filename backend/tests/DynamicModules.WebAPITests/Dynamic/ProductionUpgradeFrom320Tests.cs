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
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 內建生產 3.2.0 → 3.3.0（s4p2 物料表）的升級回歸（修正第一輪 P1）：升級不准改既有欄位型別，所以工令製程的工序序號維持自動編號，
/// 物料表帶出的序號寫進新增的整數欄位「物料表工序序號」。舊版由 3.4.0 倒推（拿掉 s4p2 加的物料表、結構、事件、欄位與設定），
/// 用舊版目錄的主機開啟、建一張有製程的工令，再接同一個資料庫、用目前的內建目錄預覽並套用升級（同 <see cref="BuiltinAutoUpgradeTests"/>）。
/// </summary>
public sealed class ProductionUpgradeFrom320Tests : IDisposable
{
    private const string Apps = Base + "/apps";
    private const string WoOp = "prod-wo-op";
    private readonly string _oldDir = Path.Combine(Path.GetTempPath(), $"dm-oldprod-{Guid.NewGuid():N}");
    private readonly TestApp _old;
    private TestApp? _new;

    public ProductionUpgradeFrom320Tests()
    {
        Directory.CreateDirectory(_oldDir);
        foreach (var file in Directory.GetFiles(AppCatalog.DefaultDirectory, "*.app.json"))
            File.Copy(file, Path.Combine(_oldDir, Path.GetFileName(file)));
        var path = Path.Combine(_oldDir, "production.app.json");
        // 從 3.4.0 夾具（格式 40）倒回去，現行套件之後新增的鍵不用逐版剝除
        var node = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "apps-prev", "production-3.4.0.json")))!;
        OldProduction(node);
        File.WriteAllText(path, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        // 目前的採購（3.5.0 起）整合 MRP 執行，舊版生產沒有；這個測試不開採購，換成沒有這個整合的 3.3.0
        File.Copy(Path.Combine(AppContext.BaseDirectory, "apps-prev", "purchase-3.3.0.json"), Path.Combine(_oldDir, "purchase.app.json"), true);
        // 目前的庫存（4.8.0 起）整合工令用料，和倒推的 3.2.0 對不上；這個測試不開庫存，舊目錄的庫存拿掉整合工令用料的部分
        var inventory = Path.Combine(_oldDir, "inventory.app.json");
        var inv = JsonNode.Parse(File.ReadAllText(inventory))!;
        OldInventory(inv);
        File.WriteAllText(inventory, inv.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        var catalog = AppCatalog.Load(_oldDir);
        _old = new TestApp { ExtraServices = s => { s.RemoveAll<AppCatalog>(); s.AddSingleton(catalog); } };
    }

    public void Dispose()
    {
        _new?.Dispose();
        _old.Dispose();
        Directory.Delete(_oldDir, true);
    }

    /// <summary>3.2.0：沒有物料表三個模組、結構、物料表的狀態流程／檢查／報表、帶出製程的事件；工令沒有物料表欄位、完工工序序號不帶預設；
    /// 工令製程沒有來源追溯與物料表工序序號，工序序號是自動編號，預計工時 1 位小數；不需要品項單位換算。</summary>
    private static void OldInventory(JsonNode p)
    {
        var g = p["integrations"]!.AsArray().OfType<JsonObject>().Single(i => (string?)i["code"] == "fromProduction");
        g["with"]![0]!["modules"] = new JsonArray("workorder");
        static void RemoveWhere(JsonNode? array, Func<JsonNode, bool> match)
        {
            if (array is not JsonArray a) return;
            foreach (var n in a.Where(n => n is not null && match(n)).ToList()) a.Remove(n);
        }
        RemoveWhere(g["fields"], f => (string?)f["code"] is "woMaterial" or "returnMaterial" or "materialLines" or "returnLines");
        g.Remove("conversions");
        g.Remove("traceTotals");
        RemoveWhere(g["events"], e => ((string?)e["code"])!.StartsWith("inv-wo-", StringComparison.Ordinal));
        RemoveWhere(g["checks"], c => (string?)c["code"] is "inv-issue-line-stock-qty" or "inv-issue-line-one-trace" or "inv-issue-no-return-material"
            or "inv-issue-return-no-source-material" or "inv-issue-material-needs-order");
    }

    private static void OldProduction(JsonNode p)
    {
        p["formatVersion"] = 36;
        p["manifest"]!["version"] = "3.2.0";
        foreach (var master in p["manifest"]!["requires"]!["masters"]!.AsArray())
            if (master!["modules"] is JsonArray modules)
                foreach (var m in modules.Where(m => (string?)m == "item-uom").ToList()) modules.Remove(m);
        p.AsObject().Remove("structures");
        static void RemoveWhere(JsonArray? array, Func<JsonNode?, bool> match)
        {
            if (array is null) return;
            foreach (var n in array.Where(match).ToList()) array.Remove(n);
        }
        static bool IsBom(string? code) => code is "bom" or "bom-line" or "bom-op" or "wo-material";   // 工令用料是 s4p3（3.4.0）
        RemoveWhere(p["modules"]!.AsArray(), n => IsBom((string?)n!["code"]));
        RemoveWhere(p["workflows"]!.AsArray(), n => IsBom((string?)n!["module"]));
        RemoveWhere(p["checks"]!.AsArray(), n => IsBom((string?)n!["module"]));
        RemoveWhere(p["reports"]!.AsArray(), n => n!.ToJsonString().Contains("\"bom"));
        RemoveWhere(p["events"]!.AsArray(), n => ((string?)n!["code"]) is "prod-wo-ops-from-bom" or "prod-wo-ops-resync" || ((string?)n!["code"])!.StartsWith("prod-wo-materials-"));
        foreach (var g in p["integrations"]!.AsArray()) RemoveWhere(g!["fields"] as JsonArray, f => IsBom((string?)f!["module"]));
        JsonObject Module(string code) => p["modules"]!.AsArray().OfType<JsonObject>().Single(m => (string?)m["code"] == code);
        IEnumerable<JsonObject> Fields(JsonObject m) => m["blocks"]!.AsArray().SelectMany(b => b!["fields"]!.AsArray()).OfType<JsonObject>();
        var workorder = Module("workorder");
        foreach (var block in workorder["blocks"]!.AsArray()) RemoveWhere(block!["fields"]!.AsArray(), f => (string?)f!["code"] == "bom");
        Fields(workorder).Single(f => (string?)f["code"] == "finalSeq")["config"]!.AsObject().Remove("defaultChain");
        foreach (var rule in workorder["rules"]!.AsArray()) RemoveWhere(rule!["targets"] as JsonArray, t => (string?)t == "field:bom");
        var op = Module("wo-op");
        foreach (var block in op["blocks"]!.AsArray()) RemoveWhere(block!["fields"]!.AsArray(), f => (string?)f!["code"] is "bomOp" or "bomSeq");
        Fields(op).Single(f => (string?)f["code"] == "plannedHours")["config"]!["scale"] = 1;
        // 3.2.0 的工序序號是同一張工令內的自動編號，記錄標題也是它（明寫出來，不依賴目前的內建檔）
        var seq = Fields(op).Single(f => (string?)f["code"] == "seq");
        seq["type"] = "autonumber";
        seq["config"] = new JsonObject { ["format"] = "{0}", ["scope"] = "parent" };
        op["titleField"] = "seq";
    }

    private T Db<T>(TestApp app, Func<DynamicDbContext, T> body)
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var result = body(db);
        db.SaveForTests();
        return result;
    }

    private FieldType TypeOf(TestApp app, string module, string field) => Db(app, db =>
    {
        var moduleId = db.Set<Module>().Single(m => m.Key == module).Id;
        return db.Set<Field>().AsNoTracking().Where(f => f.ModuleId == moduleId).AsEnumerable().Single(f => f.LabelI18n.Resolve("zh-TW") == field).Type;
    });

    [Fact]
    public async Task Production320To330_SeqKeptAutonumber_BomSeqAdded_OldOpsKept()
    {
        var rig = new R(_old);
        await rig.OpenAsync("production");
        Db(_old, db => db.Set<App>().Single(a => a.Key == "production").PackageVersion).Should().Be("3.2.0");
        var admin = rig.Admin;
        var item = await ItemAsync(admin, "餐桌");
        var cut = await ProcessAsync(admin, "裁切");
        var w = await rig.KeysAsync(R.Workorder);
        var o = await rig.KeysAsync(WoOp);
        var wo = R.Id(await R.OkAsync(await admin.PostAsJsonAsync($"{Base}/modules/{R.Workorder}/records", new
        {
            values = new Dictionary<string, object?> { [w["品項"]] = item, [w["品名"]] = "餐桌", [w["工令數量"]] = 5, [w["預計開工"]] = "2026-12-05" },
            details = new Dictionary<string, object[]>
            {
                [WoOp] = [new { values = new Dictionary<string, object> { [o["工序"]] = cut } }, new { values = new Dictionary<string, object> { [o["工序"]] = cut } }]
            }
        })));
        TypeOf(_old, WoOp, "工序序號").Should().Be(FieldType.AutoNumber);

        _new ??= new TestApp(seedDemoPeople: false, sharedConnectionString: _old.ConnectionString);
        var upgrader = _new.AsUser();
        var res = await upgrader.PostAsJsonAsync($"{Apps}/production/upgrade/preview", new { });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var preview = await JsonOf(res);
        var items = preview.GetProperty("items").EnumerateArray().ToList();
        items.Where(i => !i.GetProperty("applicable").GetBoolean()).Should().BeEmpty("升級不能有套不上的項目（例如改既有欄位型別）：" + preview);
        var ids = items.Where(i => i.GetProperty("defaultSelected").GetBoolean()).Select(i => i.GetProperty("id").GetString()).ToArray();
        var applied = await upgrader.PostAsJsonAsync($"{Apps}/production/upgrade", new { token = preview.GetProperty("token").GetString(), items = ids });
        applied.StatusCode.Should().Be(HttpStatusCode.OK, await applied.Content.ReadAsStringAsync());
        Db(_new, db => db.Set<App>().Single(a => a.Key == "production").PackageVersion).Should().Be("3.5.0");   // s4p5 簡化 MRP；3.4.0 是 s4p3 工令用料

        TypeOf(_new, WoOp, "工序序號").Should().Be(FieldType.AutoNumber, "不改既有欄位型別");
        TypeOf(_new, WoOp, "物料表工序序號").Should().Be(FieldType.Integer);
        var after = await JsonOf(await upgrader.GetAsync($"{Base}/records/{wo}"));
        after.GetProperty("details").GetProperty(WoOp).EnumerateArray()
            .Select(r => r.GetProperty("values").GetProperty(o["工序序號"]).ToString()).Should().Equal("1", "2");
    }
}
