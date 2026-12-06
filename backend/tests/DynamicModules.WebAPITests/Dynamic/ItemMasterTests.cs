using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 共用主檔品項（apps/item.app.json）與改用它的內建積木包（共用主檔設計 §5.3、§11；方法名前綴 P0_n 是驗收案例編號）。
/// 群組對應：銷售 sales→sales（sales01）、manager→sales-manager（manager01）；庫存與採購 buyer→purchasing（buyer01）、
/// keeper→warehouse（keeper01，只有庫存）、manager→ops-manager（ops01）、viewer→design（designer01）；
/// 生產 viewer→floor（floor01）、planner→planner（planner01），其餘略過。
/// </summary>
public abstract class ItemMasterTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;
    private readonly Dictionary<string, JsonElement> _opened = new();

    public ItemMasterTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    // ---- 開啟 ----

    private T Db<T>(Func<DynamicDbContext, T> query)
    {
        using var scope = _app.Services.CreateScope();
        return query(scope.ServiceProvider.GetRequiredService<DynamicDbContext>());
    }

    private static readonly Dictionary<string, (string Code, string? Group)[]> DefaultMap = new()
    {
        ["crm"] = [("sales", "sales"), ("manager", "sales-manager")],
        ["sales"] = [("sales", "sales"), ("manager", "sales-manager"), ("viewer", null)],
        ["inventory"] = [("buyer", "purchasing"), ("keeper", "warehouse"), ("manager", "ops-manager"), ("viewer", "design")],
        ["purchase"] = [("buyer", "purchasing"), ("manager", "ops-manager"), ("viewer", "design")],
        ["production"] = [("viewer", "floor"), ("planner", "planner"), ("floor", null), ("qa", null)]
    };

    private async Task Open(string id, params (string Code, string? Group)[] map)
    {
        var ids = Db(db => db.Set<PermissionGroup>().ToDictionary(g => g.Key, g => g.Id));
        var groupMap = (map.Length > 0 ? map : DefaultMap[id]).ToDictionary(m => m.Code,
            m => m.Group is null ? (object)new { mode = "skip" } : new { mode = "map", groupId = ids[m.Group] });
        var res = await _admin.PostAsJsonAsync($"{Apps}/packages/{id}/open", new { groupMap });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync() + LastError());
        _opened[id] = await JsonOf(res);
    }

    private string LastError() => _app.Logs.Entries.LastOrDefault(e => e.Level >= Microsoft.Extensions.Logging.LogLevel.Error).Message ?? "";

    private string Key(string app, string code) =>
        _opened[app].GetProperty("modules").EnumerateArray().Single(m => m.GetProperty("code").GetString() == code).GetProperty("key").GetString()!;

    private AppStatus? StatusOf(string key) => Db(db => db.Set<App>().Where(a => a.Key == key).Select(a => (AppStatus?)a.Status).FirstOrDefault());

    // ---- 記錄 ----

    private static async Task<JsonElement> PostOk(HttpClient c, string url, object body, HttpStatusCode expected = HttpStatusCode.Created)
    {
        var res = await c.PostAsJsonAsync(url, body);
        res.StatusCode.Should().Be(expected, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private static long Id(JsonElement record) => record.GetProperty("id").GetInt64();

    private static bool Has(JsonElement record, string key) =>
        record.GetProperty("values").TryGetProperty(key, out var v) && v.ValueKind != JsonValueKind.Null;

    private static decimal? Num(JsonElement record, string key) => Has(record, key) ? record.GetProperty("values").GetProperty(key).GetDecimal() : null;

    private static string? Str(JsonElement record, string key) => Has(record, key) ? record.GetProperty("values").GetProperty(key).GetString() : null;

    private async Task<JsonElement> Get(HttpClient c, long id)
    {
        var res = await c.GetAsync($"{Base}/records/{id}");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private Task<long> PartAsync(decimal price = 100, decimal cost = 60) => ItemAsync(_admin, "示範品", "A-100", price, cost, "個");

    private Task<long> ServiceAsync() => ItemAsync(_admin, "安裝服務", "S-1", 500, 200, "次", "服務");

    private Task<long> WarehouseAsync() => CreateAsync("inv-warehouse", new() { ["倉庫代號"] = "W1", ["名稱"] = "主倉" });

    private async Task<long> CreateAsync(string moduleKey, Dictionary<string, object> byLabel)
    {
        var f = await FieldsByLabel(_admin, moduleKey);
        return Id(await PostOk(_admin, $"{Base}/modules/{moduleKey}/records", new { values = byLabel.ToDictionary(v => f[v.Key], v => v.Value) }));
    }

    /// <summary>一張表頭加一列明細；回傳原始回應。lineNo 是明細在回應裡的鍵。</summary>
    private async Task<HttpResponseMessage> DocAsync(HttpClient c, string header, Dictionary<string, object> headerValues,
        string line, Dictionary<string, object> lineValues)
    {
        var h = await FieldsByLabel(_admin, header);
        var l = await FieldsByLabel(_admin, line);
        return await c.PostAsJsonAsync($"{Base}/modules/{header}/records", new
        {
            values = headerValues.ToDictionary(v => h[v.Key], v => v.Value),
            details = new Dictionary<string, object[]> { [line] = [new { values = lineValues.ToDictionary(v => l[v.Key], v => v.Value) }] }
        });
    }

    private static async Task<JsonElement> Created(HttpResponseMessage res)
    {
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private static JsonElement LineOf(JsonElement doc, string line) => doc.GetProperty("details").GetProperty(line)[0];

    private async Task<int> Count(string moduleKey) =>
        (await JsonOf(await _admin.GetAsync($"{Base}/modules/{moduleKey}/records/paged?currentPage=1&pagesSize=50"))).GetProperty("totalCount").GetInt32();

    // ---- 單據 ----

    private async Task<JsonElement> PoAsync(HttpClient c, long item) => await Created(await DocAsync(c, "pur-po",
        new() { ["供應商"] = await PartnerAsync(_admin, "鑫盛五金" + Guid.NewGuid().ToString("N")[..4], "供應商") },
        "pur-po-line", new() { ["品項"] = item, ["數量"] = 1 }));

    private async Task<HttpResponseMessage> ReceiptAsync(long item, long warehouse) => await DocAsync(_admin, "inv-receipt",
        new() { ["供應商"] = await PartnerAsync(_admin, "鑫盛鋼鐵" + Guid.NewGuid().ToString("N")[..4], "供應商"), ["入庫倉"] = warehouse },
        "inv-receipt-line", new() { ["品項"] = item, ["數量"] = 1 });

    private async Task<HttpResponseMessage> ShipmentAsync(long item, long warehouse) => await DocAsync(_admin, "inv-shipment",
        new() { ["客戶"] = await PartnerAsync(_admin, "立新機械" + Guid.NewGuid().ToString("N")[..4]), ["出庫倉"] = warehouse },
        "inv-shipment-line", new() { ["品項"] = item, ["數量"] = 1 });

    private async Task<HttpResponseMessage> SalesDocAsync(string kind, long item) => await DocAsync(_admin, $"sales-{kind}",
        new() { ["客戶"] = await PartnerAsync(_admin, "宏達科技" + Guid.NewGuid().ToString("N")[..4]) },
        $"sales-{kind}-line", new() { ["品項"] = item, ["數量"] = 1 });

    // ---- P0-4 ----

    private static string AccessPackage(string group, string access) => $$"""
        {
          "format": "formwright-app", "formatVersion": 7,
          "manifest": { "id": "item-access", "version": "1.0.0", "name": { "zh-TW": "品項欄位存取（測試）" },
            "requires": { "masters": [ { "id": "item", "modules": ["item"] } ] } },
          "groups": [ { "code": "own", "name": { "zh-TW": "自己的群組" } } ],
          "modules": [ { "code": "note", "key": "item-access-note", "name": { "zh-TW": "筆記" }, "kind": "standalone", "titleField": "title",
            "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [
              { "code": "title", "type": "text", "label": { "zh-TW": "標題" }, "config": {} } ] } ],
            "permissions": [] } ],
          "contributions": [ {
            "master": "item", "module": "item",
            "block": { "code": "access", "name": { "zh-TW": "測試" } },
            "fields": [], "permissions": [],
            "fieldAccess": [ { "field": "item/item.cost", "group": "{{group}}", "access": "{{access}}" } ]
          } ]
        }
        """;

    /// <summary>參照欄位的候選清單（回應原文）。</summary>
    private async Task<string> Candidates(string moduleKey, string label)
    {
        var field = (await FieldsByLabel(_admin, moduleKey))[label];
        var res = await _admin.GetAsync($"{Base}/modules/{ItemModule}/records/light?sourceModule={moduleKey}&sourceField={field}");
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return System.Text.RegularExpressions.Regex.Unescape(body);
    }

    // ---- 權限：P0-13～P0-16 ----

    private HttpClient As(string user) => _app.AsUser(user);

    private async Task<string> CostKey() => (await FieldsByLabel(_admin, ItemModule))["進價"];

    private async Task<bool> SeesCost(string user, long item) => Has(await Get(As(user), item), await CostKey());

    private async Task<(HttpStatusCode Status, string Body)> ExportItems(string user)
    {
        var res = await As(user).GetAsync($"{Base}/modules/{ItemModule}/export?format=csv");
        return (res.StatusCode, await res.Content.ReadAsStringAsync());
    }

    private async Task<JsonElement> ListRow(string user, long item) =>
        (await JsonOf(await As(user).GetAsync($"{Base}/modules/{ItemModule}/records/paged?currentPage=1&pagesSize=50")))
        .GetProperty("items").EnumerateArray().Single(r => Id(r) == item);

    /// <summary>g1 是群組「業務」（sales01），同時對應銷售 sales 與庫存、採購的 buyer。<paramref name="inventory"/> 為 false 時不開庫存。</summary>
    private async Task OpenWithOneGroupForBoth(bool inventory = true)
    {
        await Open("sales");
        await Open("purchase", ("buyer", "sales"), ("manager", "ops-manager"), ("viewer", null));
        if (inventory) await Open("inventory", ("buyer", "sales"), ("keeper", "warehouse"), ("manager", "ops-manager"), ("viewer", null));
    }

    public sealed class Part1 : ItemMasterTests
    {
        // ---- P0-1、P0-2 ----

        [Fact]
        public async Task P0_1_ItemMaster_OpensWithInventory_AndClosesWithIt()
        {
            await Open("inventory");
            StatusOf("item").Should().Be(AppStatus.Open);
            foreach (var key in new[] { ItemModule, StyleModule })
            {
                var module = await JsonOf(await _admin.GetAsync($"{Base}/modules/{key}"));
                module.GetProperty("section").GetProperty("zh-TW").GetString().Should().Be("主檔");
            }
            var item = await PartAsync();

            var close = await _admin.PostAsJsonAsync($"{Apps}/inventory/close", new { cascade = false });
            close.StatusCode.Should().Be(HttpStatusCode.OK, await close.Content.ReadAsStringAsync());

            StatusOf("item").Should().Be(AppStatus.Closed);
            Str(await Get(_admin, item), (await FieldsByLabel(_admin, ItemModule))["品號"]).Should().Be("A-100");
            var f = await FieldsByLabel(_admin, ItemModule);
            (await _admin.PostAsJsonAsync($"{Base}/modules/{ItemModule}/records",
                new { values = new Dictionary<string, object> { [f["品號"]] = "A-2", [f["名稱"]] = "x", [f["庫存單位"]] = await ApiTestKit.UnitIdAsync(_admin) } })).StatusCode.Should().Be(HttpStatusCode.Conflict);
        }

        [Theory]
        [InlineData("sales")]
        [InlineData("production")]
        public async Task P0_1_ItemMaster_AlsoOpensWithSalesOrProductionAlone(string package)
        {
            await Open(package);
            StatusOf("item").Should().Be(AppStatus.Open);
        }

        [Fact]
        public async Task P0_2_OldProductAndItemModules_AreGone()
        {
            await Open("crm");
            await Open("inventory");
            await Open("production");

            foreach (var key in new[] { "crm-product", "inv-item" })
                (await _admin.GetAsync($"{Base}/modules/{key}")).StatusCode.Should().Be(HttpStatusCode.NotFound, key);

            var menu = (await JsonOf(await _admin.GetAsync($"{Base}/menu"))).EnumerateArray().ToList();
            menu.Select(m => m.GetProperty("key").GetString()).Should().NotContain(["crm-product", "inv-item"]).And.Contain([ItemModule, StyleModule]);
            var modules = Db(db => db.Set<Module>().ToList().Select(m => (m.Key, Name: m.NameI18n.Resolve("zh-TW"), Section: m.SectionI18n?.Resolve("zh-TW"))).ToList());
            modules.Where(m => m.Name is "產品" or "品項").Should().ContainSingle().Which.Key.Should().Be(ItemModule);
            modules.Where(m => m.Section == "主檔").Select(m => m.Name).Should().Contain(["品項", "款式"]);
        }

        [Theory]
        [InlineData("sales", "hidden", false)]
        [InlineData("own", "visible", false)]
        [InlineData("own", "hidden", true)]
        public async Task P0_4_ContributionFieldAccess_OnlyTightensOwnGroups(string group, string access, bool valid)
        {
            var res = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(AccessPackage(group, access), Encoding.UTF8, "application/json"));

            var body = await res.Content.ReadAsStringAsync();
            res.StatusCode.Should().Be(valid ? HttpStatusCode.Created : HttpStatusCode.BadRequest, body);
            if (!valid) body.Should().Contain("fieldAccess[0]");
        }

        // ---- P0-5、P0-7 ----

        [Fact]
        public async Task P0_5_RequiredFieldsAndDefaults()
        {
            await Open("inventory");
            var f = await FieldsByLabel(_admin, ItemModule);

            var onlyName = await _admin.PostAsJsonAsync($"{Base}/modules/{ItemModule}/records",
                new { values = new Dictionary<string, object> { [f["名稱"]] = "只有名稱", [f["庫存單位"]] = await ApiTestKit.UnitIdAsync(_admin) } });
            onlyName.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await JsonOf(onlyName)).GetProperty("errors").EnumerateObject().Select(e => e.Name).Should().Equal(f["品號"]);

            var ok = await PostOk(_admin, $"{Base}/modules/{ItemModule}/records",
                new { values = new Dictionary<string, object> { [f["品號"]] = "A-100", [f["名稱"]] = "示範品", [f["庫存單位"]] = await ApiTestKit.UnitIdAsync(_admin) } });
            var record = await Get(_admin, Id(ok));
            var module = await JsonOf(await _admin.GetAsync($"{Base}/modules/{ItemModule}"));
            var goods = module.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
                .Single(x => x.GetProperty("key").GetString() == f["品項類型"]).GetProperty("options").EnumerateArray()
                .Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == "實物").GetProperty("value").GetString();
            Str(record, f["品項類型"]).Should().Be(goods);
            Has(record, f["供應方式"]).Should().BeFalse();
        }

        [Fact]
        public async Task P0_7_PriceAndCost_FillSeparately()
        {
            await Open("sales");
            await Open("purchase");
            await Open("inventory");
            var item = await PartAsync(price: 100, cost: 60);
            var warehouse = await WarehouseAsync();

            var po = await PoAsync(_admin, item);
            Num(LineOf(po, "pur-po-line"), (await FieldsByLabel(_admin, "pur-po-line"))["單價"]).Should().Be(60m);
            var shipment = await Created(await ShipmentAsync(item, warehouse));
            // 手動出貨不自動帶售價（s2g1 B1）：參考售價是每一預設銷售單位的價，明細預設庫存單位
            LineOf(shipment, "inv-shipment-line").GetProperty("values")
                .TryGetProperty((await FieldsByLabel(_admin, "inv-shipment-line"))["單價"], out _).Should().BeFalse();
            foreach (var kind in new[] { "quote", "order" })
            {
                var doc = await Created(await SalesDocAsync(kind, item));
                var l = await FieldsByLabel(_admin, $"sales-{kind}-line");
                var line = LineOf(doc, $"sales-{kind}-line");
                Num(line, l["單價"]).Should().Be(100m, kind);
                Str(line, l["品名"]).Should().Be("示範品", kind);
                Num(line, l["單位"]).Should().Be(await ApiTestKit.UnitIdAsync(_admin), kind);
            }
        }

        // ---- P0-9 ----

        [Fact]
        public async Task P0_9_StyleListsItsItems_AndIsNotPickable()
        {
            await Open("purchase");
            await Open("inventory");
            var style = await CreateAsync(StyleModule, new() { ["名稱"] = "經典款" });
            var b1 = await ItemAsync(_admin, "經典款 藍", "B-1", style: style);
            var b2 = await ItemAsync(_admin, "經典款 紅", "B-2", style: style);

            var tab = (await JsonOf(await _admin.GetAsync($"{Base}/records/{style}/related"))).EnumerateArray()
                .Single(t => t.GetProperty("moduleKey").GetString() == ItemModule);
            var related = await JsonOf(await _admin.GetAsync($"{Base}/records/{style}/related/{tab.GetProperty("fieldId").GetInt64()}/paged?page=1&size=20"));
            related.GetProperty("items").EnumerateArray().Select(Id).Should().BeEquivalentTo([b1, b2]);

            var candidates = await Candidates("pur-po-line", "品項");
            candidates.Should().Contain("經典款 藍").And.Contain("經典款 紅").And.NotContain("\"經典款\"");
        }

        // ---- P0-10、P0-12 ----

        [Fact]
        public async Task P0_10_StockDocuments_CannotPickServiceItems()
        {
            await Open("inventory");
            var part = await PartAsync();
            var service = await ServiceAsync();
            var warehouse = await WarehouseAsync();

            var candidates = await Candidates("inv-receipt-line", "品項");
            candidates.Should().Contain("示範品").And.NotContain("安裝服務");

            var adjustReason = (await JsonOf(await _admin.GetAsync($"{Base}/modules/inv-adjust"))).GetProperty("blocks").EnumerateArray()
                .SelectMany(b => b.GetProperty("fields").EnumerateArray()).Single(x => x.GetProperty("label").GetProperty("zh-TW").GetString() == "原因")
                .GetProperty("options")[0].GetProperty("value").GetString()!;
            var m = await FieldsByLabel(_admin, "inv-move");
            var kind = (await JsonOf(await _admin.GetAsync($"{Base}/modules/inv-move"))).GetProperty("blocks").EnumerateArray()
                .SelectMany(b => b.GetProperty("fields").EnumerateArray()).Single(x => x.GetProperty("key").GetString() == m["類型"])
                .GetProperty("options")[0].GetProperty("value").GetString()!;

            async Task<HttpResponseMessage> Move(long item) => await _admin.PostAsJsonAsync($"{Base}/modules/inv-move/records", new
            {
                values = new Dictionary<string, object> { [m["品項"]] = item, [m["倉庫"]] = warehouse, [m["數量（庫存單位，入正出負）"]] = 1, [m["類型"]] = kind }
            });

            var writes = new (string Module, Func<long, Task<HttpResponseMessage>> Write)[]
            {
                ("inv-receipt", item => ReceiptAsync(item, warehouse)),
                ("inv-shipment", item => ShipmentAsync(item, warehouse)),
                ("inv-adjust", item => DocAsync(_admin, "inv-adjust", new() { ["倉庫"] = warehouse, ["原因"] = adjustReason },
                    "inv-adjust-line", new() { ["品項"] = item, ["調整數量"] = 1 })),
                ("inv-move", Move)
            };
            foreach (var (module, write) in writes)
            {
                await Created(await write(part));   // 對照：實物品項寫得進去
                var before = await Count(module);
                var res = await write(service);
                var body = await res.Content.ReadAsStringAsync();
                res.StatusCode.Should().Be(HttpStatusCode.BadRequest, module + body);
                (await Count(module)).Should().Be(before, module);
            }
        }
    }

    public sealed class Part2 : ItemMasterTests
    {
        [Fact]
        public async Task P0_12_SalesAndPurchase_CanPickServiceItems()
        {
            await Open("sales");
            await Open("purchase");
            await Open("inventory");
            var service = await ServiceAsync();

            await Created(await SalesDocAsync("quote", service));
            await Created(await SalesDocAsync("order", service));
            await PoAsync(_admin, service);
        }

        [Fact]
        public async Task P0_13_SalesCannotSeeCost()
        {
            await Open("sales");
            await Open("production");
            var item = await PartAsync(price: 100, cost: 60);
            var cost = await CostKey();

            foreach (var user in new[] { "sales01", "floor01" })   // 銷售 sales（看價、進價隱藏）、生產 viewer（不看價）
            {
                Has(await Get(As(user), item), cost).Should().BeFalse(user);
                Has(await ListRow(user, item), cost).Should().BeFalse(user);
            }
            foreach (var user in new[] { "manager01", "planner01" })    // 銷售 manager、生產 planner
            {
                Num(await Get(As(user), item), cost).Should().Be(60m, user);
                Num(await ListRow(user, item), cost).Should().Be(60m, user);
                var export = await ExportItems(user);
                export.Status.Should().Be(HttpStatusCode.OK, export.Body);
                export.Body.Should().Contain("進價", user);
            }
            // pb4 D-12a：生產查詢對品項只有唯讀，不看價也不匯出（原本生產業務看得到參考售價）
            Has(await Get(As("floor01"), item), (await FieldsByLabel(_admin, ItemModule))["參考售價"]).Should().BeFalse("生產查詢不看價");
            (await ExportItems("floor01")).Status.Should().Be(HttpStatusCode.Forbidden, "生產查詢對品項沒有匯出權");
            (await ExportItems("sales01")).Status.Should().Be(HttpStatusCode.Forbidden, "銷售業務對品項沒有匯出權");
        }

        [Fact]
        public async Task P0_14_ItemPermissions()
        {
            await Open("sales");
            await Open("inventory");
            await Open("production");
            var item = await PartAsync();
            var f = await FieldsByLabel(_admin, ItemModule);

            var current = await Get(_admin, item);
            (await As("keeper01").PutAsJsonAsync($"{Base}/records/{item}", new
            {
                values = new Dictionary<string, object> { [f["名稱"]] = "改名" }, rowVersion = current.GetProperty("rowVersion").GetString()
            })).StatusCode.Should().Be(HttpStatusCode.Forbidden);

            var seen = await Get(As("designer01"), item);   // 庫存檢視者
            Str(seen, f["名稱"]).Should().Be("示範品");
            Has(seen, f["參考售價"]).Should().BeFalse();
            Has(seen, f["進價"]).Should().BeFalse();

            var unit = await ApiTestKit.UnitIdAsync(_admin);
            object NewItem(string no) => new { values = new Dictionary<string, object> { [f["品號"]] = no, [f["名稱"]] = no, [f["庫存單位"]] = unit } };
            await PostOk(As("planner01"), $"{Base}/modules/{ItemModule}/records", NewItem("P-1"));
            (await As("sales01").PostAsJsonAsync($"{Base}/modules/{ItemModule}/records", NewItem("P-2"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        [Fact]
        public async Task P0_15_SameGroupMappedTwice_TighteningWins()
        {
            await OpenWithOneGroupForBoth();
            var item = await PartAsync();

            (await SeesCost("sales01", item)).Should().BeFalse();
            (await SeesCost("ops01", item)).Should().BeTrue("對照：庫存主管看得到");
        }

        [Fact]
        public async Task P0_16_CloseAndDeleteContributor_CostVisibility()
        {
            // 不開庫存：庫存對銷售有整合（訂單轉出貨，pb3 D-06）時銷售刪不掉；sales01 靠採購人員看進價
            await OpenWithOneGroupForBoth(inventory: false);
            var item = await PartAsync(cost: 60);

            var close = await _admin.PostAsJsonAsync($"{Apps}/sales/close", new { cascade = false });
            close.StatusCode.Should().Be(HttpStatusCode.OK, await close.Content.ReadAsStringAsync());
            (await SeesCost("sales01", item)).Should().BeFalse("收緊不因關閉而放寬");

            var preview = await JsonOf(await _admin.DeleteAsync($"{Apps}/sales?purged=-1"));
            preview.GetProperty("canDelete").GetBoolean().Should().BeTrue(preview.ToString());
            var deleted = await _admin.DeleteAsync($"{Apps}/sales?purged={preview.GetProperty("purgedTotal").GetInt32()}");
            deleted.StatusCode.Should().Be(HttpStatusCode.OK, await deleted.Content.ReadAsStringAsync() + LastError());

            Num(await Get(As("sales01"), item), await CostKey()).Should().Be(60m);
        }

        /// <summary>有合法操作權的身分（可採購、可匯出）在匯出、報表、帶值都拿不到進價。進價用不會和別的數字混淆的值。</summary>
        [Fact]
        public async Task CostHidden_AcrossExportReportAndFill()
        {
            await OpenWithOneGroupForBoth();
            const decimal Cost = 7351;
            var item = await ItemAsync(_admin, "示範品", "A-100", price: 100, cost: Cost, unit: "個");
            var f = await FieldsByLabel(_admin, ItemModule);

            var export = await ExportItems("sales01");
            export.Status.Should().Be(HttpStatusCode.OK, export.Body);
            export.Body.Should().Contain("A-100").And.NotContain("進價").And.NotContain("7351");
            (await ExportItems("ops01")).Body.Should().Contain("7351", "對照");

            long FieldId(string label) => long.Parse(f[label]["f_".Length..]);
            var definition = new Dictionary<string, object?>
            {
                ["version"] = 1, ["mainModuleKey"] = ItemModule, ["child"] = null, ["columns"] = Array.Empty<object>(),
                ["groups"] = new object[] { new { field = new { source = "main", fieldId = FieldId("名稱"), viaFieldId = (long?)null }, bucket = (string?)null } },
                ["measures"] = new object[] { new { id = "cost", kind = "sum", field = new { source = "main", fieldId = FieldId("進價"), viaFieldId = (long?)null }, condition = (object?)null } },
                ["filters"] = Array.Empty<object>(), ["primaryDateField"] = null, ["dateRange"] = null, ["sort"] = Array.Empty<object>(), ["viz"] = "table"
            };
            var forAdmin = await _admin.PostAsJsonAsync($"{Base}/reports/preview", definition);
            forAdmin.StatusCode.Should().Be(HttpStatusCode.OK, await forAdmin.Content.ReadAsStringAsync());
            (await forAdmin.Content.ReadAsStringAsync()).Should().Contain("7351", "對照");
            var forSales = await As("sales01").PostAsJsonAsync($"{Base}/reports/preview", definition);
            var salesBody = await forSales.Content.ReadAsStringAsync();
            forSales.StatusCode.Should().Be(HttpStatusCode.BadRequest, "度量用到看不到的進價，報表被擋下：" + salesBody);
            salesBody.Should().Contain($"欄位 {FieldId("進價")} ").And.NotContain("7351");

            var po = await PoAsync(As("sales01"), item);
            var line = await FieldsByLabel(_admin, "pur-po-line");
            var saved = LineOf(await Get(_admin, Id(po)), "pur-po-line");
            Str(saved, line["品名"]).Should().Be("示範品");
            Has(saved, line["單價"]).Should().BeFalse("帶值不帶出看不到的欄位");

            // 經參照取值：採購單帶採購明細，從明細的「品項」取進價，同樣拿不到。
            long LineFieldId(string label) => long.Parse(line[label]["f_".Length..]);
            var viaRef = new Dictionary<string, object?>(definition)
            {
                ["mainModuleKey"] = "pur-po",
                ["child"] = new { moduleKey = "pur-po-line", linkFieldId = LineFieldId("採購單") },
                ["groups"] = new object[] { new { field = new { source = "child", fieldId = LineFieldId("品名"), viaFieldId = (long?)null }, bucket = (string?)null } },
                ["measures"] = new object[] { new { id = "cost", kind = "sum", field = new { source = "child", fieldId = FieldId("進價"), viaFieldId = (long?)LineFieldId("品項") }, condition = (object?)null } }
            };
            var viaAdmin = await _admin.PostAsJsonAsync($"{Base}/reports/preview", viaRef);
            viaAdmin.StatusCode.Should().Be(HttpStatusCode.OK, await viaAdmin.Content.ReadAsStringAsync());
            (await viaAdmin.Content.ReadAsStringAsync()).Should().Contain("7351", "對照：經參照取得到進價");
            var viaSales = await As("sales01").PostAsJsonAsync($"{Base}/reports/preview", viaRef);
            var viaSalesBody = await viaSales.Content.ReadAsStringAsync();
            viaSales.StatusCode.Should().Be(HttpStatusCode.BadRequest, viaSalesBody);
            viaSalesBody.Should().NotContain("7351");
        }

        // ---- 舊單據 ----

        [Fact]
        public async Task ItemChangedToService_ExistingReceiptStaysReadable()
        {
            await Open("inventory");
            var item = await PartAsync();
            var warehouse = await WarehouseAsync();
            var receipt = await Created(await ReceiptAsync(item, warehouse));

            var f = await FieldsByLabel(_admin, ItemModule);
            var module = await JsonOf(await _admin.GetAsync($"{Base}/modules/{ItemModule}"));
            var service = module.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
                .Single(x => x.GetProperty("key").GetString() == f["品項類型"]).GetProperty("options").EnumerateArray()
                .Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == "服務").GetProperty("value").GetString()!;
            var current = await Get(_admin, item);
            var changed = await _admin.PutAsJsonAsync($"{Base}/records/{item}", new
            {
                values = new Dictionary<string, object> { [f["品項類型"]] = service }, rowVersion = current.GetProperty("rowVersion").GetString()
            });
            changed.StatusCode.Should().Be(HttpStatusCode.OK, await changed.Content.ReadAsStringAsync());

            var read = await Get(_admin, Id(receipt));
            var rl = await FieldsByLabel(_admin, "inv-receipt-line");
            Num(LineOf(read, "inv-receipt-line"), rl["品項"]).Should().Be(item);
        }
    }
}
