using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 內建 MES、庫存、採購改用共用主檔往來對象與聯絡人（共用主檔設計 §11.2、§11.3、§11.5、§15.2「開啟」「生命週期」「匯出匯入」「往來對象與聯絡人行為」）：
/// 只開其中一個時自動開啟的主檔、各自的貢獻區塊、單據的客戶與供應商守衛、匯出內容、三個內建應用程式任意順序開啟後主檔相同。
/// </summary>
public abstract class BuiltInAppsMasterTests
{
    private const string Partner = BuiltInMasterTests.Partner;

    private static readonly object NoGroups = new { groupMap = new Dictionary<string, object>() };

    private static string Key(JsonElement app, string code) =>
        app.GetProperty("modules").EnumerateArray().Single(m => m.GetProperty("code").GetString() == code).GetProperty("key").GetString()!;

    private static async Task<Dictionary<string, string>> FieldKeys(HttpClient c, string moduleKey)
    {
        var module = await JsonOf(await c.GetAsync($"{Base}/modules/{moduleKey}"));
        return module.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .ToDictionary(f => f.GetProperty("label").GetProperty("zh-TW").GetString()!, f => f.GetProperty("key").GetString()!);
    }

    // ---- 庫存與採購 ----

    private static async Task<HttpStatusCode> CreateAsync(HttpClient c, string module, Dictionary<string, object> values) =>
        (await c.PostAsJsonAsync($"{Base}/modules/{module}/records", new { values })).StatusCode;

    // ---- 內建應用程式的開啟順序（§11.5 最後一點、§15.2「開啟」）----

    /// <summary>客戶開發、銷售、庫存任意排列（pb3 起庫存對往來對象只授權限，貢獻欄位的只剩客戶開發、銷售），生產放最後；另加兩組生產先開（生產仍對品項、款式授權限與隱藏進價，先開時主檔完整性也要成立）。</summary>
    public static IEnumerable<object[]> OpeningOrders =>
        new[] { "crm", "sales", "inventory" }.Permutations().Select(o => new object[] { (string[])[.. o, "production"] })
            .Append([new[] { "production", "sales", "crm", "inventory" }])
            .Append([new[] { "production", "inventory", "crm", "sales" }]);

    public sealed class Part1 : BuiltInAppsMasterTests
    {
        [Fact]
        public async Task OpeningOnlyMes_DoesNotOpenThePartnerMaster()
        {
            // pb4 D-12b：生產沒有欄位參照往來對象，依賴拿掉後只開生產不會開往來對象（PB4-17）
            using var rig = new SharedMasterRig();
            await rig.OpenOkAsync("production", NoGroups);
            await rig.AssertIntegrityAsync();

            rig.StatusOf("partner").Should().BeNull("生產只依賴品項");
            rig.StatusOf("contact").Should().BeNull("MES 沒有用到聯絡人");
            (await rig.Admin.GetAsync($"{Base}/modules/{Partner}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await rig.Admin.GetAsync($"{Base}/modules/mes-customer-info")).StatusCode.Should().Be(HttpStatusCode.NotFound, "客戶擴充模組已移除");
        }

        [Fact]
        public async Task SalesQuotes_TakeCustomersOrBoth_NotSuppliers()
        {
            using var rig = new SharedMasterRig();
            var sales = await rig.OpenOkAsync("sales", NoGroups);
            var q = await FieldKeys(rig.Admin, Key(sales, "quote"));

            async Task<HttpStatusCode> QuoteFor(long partner) =>
                (await rig.Admin.PostAsJsonAsync($"{Base}/modules/{Key(sales, "quote")}/records",
                    new { values = new Dictionary<string, object> { [q["客戶"]] = partner } })).StatusCode;

            (await QuoteFor(await PartnerAsync(rig.Admin, "嵐岳精密"))).Should().Be(HttpStatusCode.Created);
            (await QuoteFor(await PartnerAsync(rig.Admin, "恆展工業", "客戶與供應商"))).Should().Be(HttpStatusCode.Created);
            (await QuoteFor(await PartnerAsync(rig.Admin, "昌盛鋼鐵", "供應商"))).Should().Be(HttpStatusCode.BadRequest, "供應商不能當報價單的客戶");
        }

        [Fact]
        public async Task ExportingTheBuiltInMes_RequiresOnlyTheItemMaster_AndContributesNothingToThePartner()
        {
            using var rig = new SharedMasterRig();
            await rig.OpenOkAsync("production", NoGroups);

            var (package, _) = await rig.ExportAsync("production");

            var requires = package.GetProperty("manifest").GetProperty("requires");
            (requires.TryGetProperty("apps", out var apps) ? apps.EnumerateArray().Select(a => a.GetProperty("id").GetString()).ToList() : [])
                .Should().NotContain("partner");
            (requires.TryGetProperty("entities", out var entities) ? entities.EnumerateArray().Select(e => e.GetString()).ToList() : [])
                .Should().BeEmpty("MES 不依賴任何既有實體");
            requires.GetProperty("masters").EnumerateArray().Select(m => m.GetProperty("id").GetString()).Should().BeEquivalentTo(["item"], "pb4 D-12b：生產沒有欄位參照往來對象");
            package.GetProperty("modules").EnumerateArray().Select(m => m.GetProperty("code").GetString()).Should().NotContain("customer");
            package.GetProperty("contributions").EnumerateArray().Select(c => c.GetProperty("master").GetString())
                .Should().NotContain("partner", "pb4 D-12b：只帶權限的往來對象貢獻拿掉");
        }

        [Fact]
        public async Task ShopFloorGroups_NoLongerReadThePartnerThroughProduction_SalesSeesCreditLevelAndWebsite()
        {
            // 信用等級只給業務（pb2 起由銷售貢獻）；pb4 D-12b 起生產不再替往來對象授權，只在生產群組的現場讀不到往來對象
            using var rig = new SharedMasterRig();
            await rig.OpenOkAsync("production", new
            {
                groupMap = new Dictionary<string, object>
                {
                    ["viewer"] = new { mode = "map", groupId = rig.GroupId("sales") }, ["floor"] = new { mode = "map", groupId = rig.GroupId("floor") }
                }
            });
            await rig.OpenOkAsync("sales", new { groupMap = new Dictionary<string, object> { ["sales"] = new { mode = "map", groupId = rig.GroupId("sales") } } });
            var p = await FieldKeys(rig.Admin, Partner);
            var schema = (await JsonOf(await rig.Admin.GetAsync($"{Base}/modules/{Partner}"))).GetProperty("blocks").EnumerateArray()
                .SelectMany(b => b.GetProperty("fields").EnumerateArray()).ToList();
            string Option(string field, string label) => schema.Single(f => f.GetProperty("key").GetString() == p[field]).GetProperty("options").EnumerateArray()
                .Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == label).GetProperty("value").GetString()!;
            var created = await rig.Admin.PostAsJsonAsync($"{Base}/modules/{Partner}/records", new
            {
                values = new Dictionary<string, object>
                {
                    [p["名稱"]] = "嵐岳精密", [p["角色"]] = Option("角色", "客戶"),
                    [p["信用等級"]] = schema.Single(f => f.GetProperty("key").GetString() == p["信用等級"]).GetProperty("options")[0].GetProperty("value").GetString()!,
                    [p["網站"]] = "https://example.com"
                }
            });
            created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await JsonOf(created)).GetProperty("id").GetInt64();

            async Task<HashSet<string>> Visible(string user)
            {
                var res = await rig.App.AsUser(user).GetAsync($"{Base}/records/{id}");
                res.StatusCode.Should().Be(HttpStatusCode.OK, user);
                return (await JsonOf(res)).GetProperty("values").EnumerateObject().Select(v => v.Name).ToHashSet();
            }

            (await rig.App.AsUser("floor01").GetAsync($"{Base}/records/{id}")).StatusCode.Should().Be(HttpStatusCode.NotFound, "現場只在生產群組，讀不到的記錄回 404");
            (await Visible("sales01")).Should().Contain([p["名稱"], p["信用等級"], p["網站"]]);
        }

        [Fact]
        public async Task OpeningOnlyInventory_OpensPartnerAndAddressButNotContact_NoInventoryBlock_AndClosingItClosesPartner()
        {
            using var rig = new SharedMasterRig();
            await rig.OpenOkAsync("inventory", NoGroups);
            await rig.AssertIntegrityAsync();

            rig.StatusOf("partner").Should().Be(Domain.Entities.Dynamic.AppStatus.Open);
            rig.StatusOf("contact").Should().BeNull("庫存不依賴聯絡人，聯絡人改由採購帶進來");
            rig.StatusOf("address").Should().Be(Domain.Entities.Dynamic.AppStatus.Open, "出貨單選送貨地址（pb3 D-10）");
            rig.Blocks(Partner).Select(b => b.Block).Should().Equal(["基本資料"], "pb3 D-09：出貨地址改由送貨地址主檔管，庫存對往來對象只授權限");
            foreach (var gone in new[] { "inv-supplier", "inv-customer" })
                (await rig.Admin.GetAsync($"{Base}/modules/{gone}")).StatusCode.Should().Be(HttpStatusCode.NotFound, gone);

            await rig.CloseOkAsync("inventory");
            rig.StatusOf("partner").Should().Be(Domain.Entities.Dynamic.AppStatus.Closed, "庫存是唯一的使用者");
            await rig.AssertIntegrityAsync();
            await rig.ReopenOkAsync("inventory");
            rig.StatusOf("partner").Should().Be(Domain.Entities.Dynamic.AppStatus.Open);
        }
    }

    public sealed class Part2 : BuiltInAppsMasterTests
    {
        [Fact]
        public async Task OpeningPurchase_OpensPartnerAndContact_ContactGetsOnlyRights()
        {
            using var rig = new SharedMasterRig();
            await rig.OpenOkAsync("purchase", NoGroups);
            await rig.AssertIntegrityAsync();

            rig.StatusOf("partner").Should().Be(Domain.Entities.Dynamic.AppStatus.Open);
            rig.StatusOf("contact").Should().Be(Domain.Entities.Dynamic.AppStatus.Open, "採購的聯絡人用共用主檔聯絡人");
            rig.Blocks(BuiltInMasterTests.Contact).Select(b => b.Block).Should().HaveCount(1, "採購對聯絡人只授予權限，不加區塊");
            await rig.CloseOkAsync("purchase");
            rig.StatusOf("contact").Should().Be(Domain.Entities.Dynamic.AppStatus.Closed);
        }

        [Fact]
        public async Task InventoryDocuments_PurchasesTakeSuppliersOrBoth_ShipmentsTakeCustomersOrBoth()
        {
            using var rig = new SharedMasterRig();
            var pur = await rig.OpenOkAsync("purchase", NoGroups);
            var inv = await rig.OpenOkAsync("inventory", NoGroups);
            var po = await FieldKeys(rig.Admin, Key(pur, "po"));
            var sh = await FieldKeys(rig.Admin, Key(inv, "shipment"));
            var warehouse = await FieldKeys(rig.Admin, Key(inv, "warehouse"));
            var wh = (await JsonOf(await rig.Admin.PostAsJsonAsync($"{Base}/modules/{Key(inv, "warehouse")}/records",
                new { values = new Dictionary<string, object> { [warehouse["倉庫代號"]] = "A", [warehouse["名稱"]] = "主倉" } }))).GetProperty("id").GetInt64();
            var supplier = await PartnerAsync(rig.Admin, "昌盛鋼鐵", "供應商");
            var customer = await PartnerAsync(rig.Admin, "遠航機械");
            var both = await PartnerAsync(rig.Admin, "恆展工業", "客戶與供應商");

            Task<HttpStatusCode> Po(long partner) => CreateAsync(rig.Admin, Key(pur, "po"), new() { [po["供應商"]] = partner });
            Task<HttpStatusCode> Ship(long partner) => CreateAsync(rig.Admin, Key(inv, "shipment"), new() { [sh["客戶"]] = partner, [sh["出庫倉"]] = wh });

            (await Po(supplier)).Should().Be(HttpStatusCode.Created);
            (await Po(both)).Should().Be(HttpStatusCode.Created);
            (await Po(customer)).Should().Be(HttpStatusCode.BadRequest, "客戶不能當採購單的供應商");
            (await Ship(customer)).Should().Be(HttpStatusCode.Created);
            (await Ship(both)).Should().Be(HttpStatusCode.Created);
            (await Ship(supplier)).Should().Be(HttpStatusCode.BadRequest, "供應商不能當出貨單的客戶");
        }

        [Fact]
        public async Task InventoryGroups_GetTheirRightsOnTheMastersFromTheContributions()
        {
            using var app = new TestApp();
            var admin = app.AsUser();
            await InventoryRig.OpenAsync(admin);
            var supplier = await PartnerAsync(admin, "昌盛鋼鐵", "供應商");
            var c = await FieldKeys(admin, BuiltInMasterTests.Contact);
            var p = await FieldKeys(admin, Partner);

            // 採購：往來對象與聯絡人都能新增修改，但不能刪除（刪除留給主檔的 steward）
            var buyer = app.AsUser(InventoryRig.Buyer);
            (await CreateAsync(buyer, Partner, new() { [p["名稱"]] = "宏達五金" })).Should().Be(HttpStatusCode.Created);
            var contact = await buyer.PostAsJsonAsync($"{Base}/modules/{BuiltInMasterTests.Contact}/records",
                new { values = new Dictionary<string, object> { [c["姓名"]] = "林經理", [c["目前公司"]] = supplier } });
            contact.StatusCode.Should().Be(HttpStatusCode.Created, await contact.Content.ReadAsStringAsync());
            var record = await JsonOf(await buyer.GetAsync($"{Base}/records/{supplier}"));
            (await buyer.DeleteAsync($"{Base}/records/{supplier}?rowVersion={Uri.EscapeDataString(record.GetProperty("rowVersion").GetString()!)}"))
                .StatusCode.Should().Be(HttpStatusCode.Forbidden);

            // 倉管：只讀
            var keeper = app.AsUser(InventoryRig.Keeper);
            (await keeper.GetAsync($"{Base}/records/{supplier}")).StatusCode.Should().Be(HttpStatusCode.OK);
            (await CreateAsync(keeper, BuiltInMasterTests.Contact, new() { [c["姓名"]] = "陳小姐", [c["目前公司"]] = supplier }))
                .Should().Be(HttpStatusCode.Forbidden);
        }

        [Fact]
        public async Task ExportingTheBuiltInInventory_PutsPartnerAddressAndItemInRequiresMasters()
        {
            using var rig = new SharedMasterRig();
            // 只授權限、沒有欄位的品項貢獻要有群組拿到權限才會匯出
            await rig.OpenOkAsync("inventory", new { groupMap = new Dictionary<string, object> { ["buyer"] = new { mode = "create" } } });

            var (package, _) = await rig.ExportAsync("inventory");

            var requires = package.GetProperty("manifest").GetProperty("requires");
            (requires.TryGetProperty("apps", out var apps) ? apps.EnumerateArray().Select(a => a.GetProperty("id").GetString()).ToList() : [])
                .Should().NotContain(["partner", "contact"]);
            requires.GetProperty("masters").EnumerateArray().Select(m => m.GetProperty("id").GetString()).Should().BeEquivalentTo(["partner", "address", "item", "currency"]);
            package.GetProperty("modules").EnumerateArray().Select(m => m.GetProperty("code").GetString()).Should().NotContain(["supplier", "customer", "item"]);
            var contributions = package.GetProperty("contributions").EnumerateArray().ToList();
            contributions.Select(x => $"{x.GetProperty("master").GetString()}/{x.GetProperty("module").GetString()}")
                .Should().BeEquivalentTo(["partner/partner", "item/item", "item/style", "item/unit", "address/address",
                    "currency/currency", "currency/rate-type", "currency/rate"], "txh：幣別三個模組只授予權限");
            contributions.Single(x => x.GetProperty("master").GetString() == "partner").GetProperty("fields").EnumerateArray()
                .Should().BeEmpty("pb3 D-09：出貨地址改由送貨地址主檔管");
        }

        /// <summary>
        /// txh：銷售貢獻到往來對象的預設稅別、幣別，守衛引用另一個主檔（稅別、幣別）的欄位；匯出（含升級比對的現況）要原樣帶出，
        /// 不能因為主檔模組逐一匯出時解析不到別的主檔符號就整個拿掉（拿掉等於放寬守衛）。
        /// </summary>
        [Fact]
        public async Task ExportingTheBuiltInSales_KeepsTheCrossMasterRefGuardsOfItsPartnerContribution()
        {
            using var rig = new SharedMasterRig();
            await rig.OpenOkAsync("sales", NoGroups);

            var (package, _) = await rig.ExportAsync("sales");

            var fields = package.GetProperty("contributions").EnumerateArray().Single(x => x.GetProperty("master").GetString() == "partner")
                .GetProperty("fields").EnumerateArray().ToDictionary(f => f.GetProperty("code").GetString()!, f => f.GetProperty("config"));
            Compact(fields["salesTax"].GetProperty("refGuard")).Should().Be(
                """[{"field":"tax/tax.direction","in":["sales","both"]},{"field":"tax/tax.active","eq":true}]""");
            Compact(fields["salesCurrency"].GetProperty("refGuard")).Should().Be("""[{"field":"currency/currency.active","eq":true}]""");
            static string Compact(JsonElement e) => System.Text.Json.Nodes.JsonNode.Parse(e.GetRawText())!.ToJsonString();
        }

        [Theory]
        [MemberData(nameof(OpeningOrders))]
        public async Task AnyOpeningOrderOfTheThreeBuiltInApps_GivesTheSameMasterFieldsAndBlockSequence(string[] order)
        {
            using var rig = new SharedMasterRig();
            foreach (var id in order) await rig.OpenOkAsync(id, id == "crm" ? CrmMasterTests.CrmBody : NoGroups);
            await rig.AssertIntegrityAsync();

            var partner = rig.Blocks(Partner);
            partner.Select(b => b.Block).Should().Equal(["基本資料", "客戶開發", "銷售"], "基本區塊在前，貢獻區塊依應用程式 id（crm、sales）排序；生產、庫存沒有欄位，不成區塊");
            partner[0].Fields.Should().Equal("編號:AutoNumber:Active", "名稱:Text:Active", "角色:Enum:Active", "統一編號:Text:Active", "電話:Phone:Active",
                "Email:Email:Active", "網站:Url:Active", "地址:Text:Active", "負責人:User:Active", "銷售付款條件:Text:Active", "採購付款條件:Text:Active", "啟用:Boolean:Active");
            partner[1].Fields.Should().Equal("產業:Enum:Active", "來源潛在客戶:Reference:Active");
            partner[2].Fields.Should().Equal("信用等級:Enum:Active", "超交容許 %:Percent:Active", "預設銷項稅別:Reference:Active", "預設銷售幣別:Reference:Active");
            rig.Blocks(BuiltInMasterTests.Contact).Should().ContainSingle("客戶開發與銷售對聯絡人只授予權限");
            rig.Db(db => db.Set<Domain.Entities.Dynamic.App>().Count(a => a.Kind == Domain.Entities.Dynamic.AppKind.Master)).Should().Be(6, "往來對象、聯絡人、品項、送貨地址、稅別、幣別（txh：銷售用稅別與幣別、庫存用幣別）");
        }
    }
}

/// <summary>往來對象「網站」是基本欄位（#161，PWB-02～04、07、08）。</summary>
public class PartnerWebsiteTests
{
    private const string Partner = BuiltInMasterTests.Partner;

    private static readonly object NoGroups = new { groupMap = new Dictionary<string, object>() };

    private static object MapTo(SharedMasterRig rig, string code, string groupKey) =>
        new { groupMap = new Dictionary<string, object> { [code] = new { mode = "map", groupId = rig.GroupId(groupKey) } } };

    private static async Task<(Dictionary<string, string> Keys, JsonElement[] Fields)> SchemaAsync(HttpClient c)
    {
        var module = await JsonOf(await c.GetAsync($"{Base}/modules/{Partner}"));
        var fields = module.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray()).ToArray();
        return (fields.ToDictionary(f => f.GetProperty("label").GetProperty("zh-TW").GetString()!, f => f.GetProperty("key").GetString()!), fields);
    }

    private static async Task<HttpResponseMessage> PutAsync(HttpClient c, long id, string key, string? value)
    {
        var current = await JsonOf(await c.GetAsync($"{Base}/records/{id}"));
        return await c.PutAsJsonAsync($"{Base}/records/{id}",
            new { values = new Dictionary<string, object?> { [key] = value }, rowVersion = current.GetProperty("rowVersion").GetString() });
    }

    private static async Task<string?> ValueAsync(HttpClient c, long id, string key)
    {
        var values = (await JsonOf(await c.GetAsync($"{Base}/records/{id}"))).GetProperty("values");
        return values.TryGetProperty(key, out var v) ? v.GetString() : null;
    }

    [Fact]
    public async Task OnlyPurchase_TheBuyerFillsASupplierWebsite_PWB02()
    {
        using var rig = new SharedMasterRig();
        await rig.OpenOkAsync("purchase", MapTo(rig, "buyer", "purchasing"));

        var blocks = rig.Blocks(Partner);
        blocks.Select(b => b.Block).Should().Equal(["基本資料", "採購"], "採購只貢獻超收容許 %（s2f §8），網站在基本資料");
        var block = blocks[0];
        block.Fields.SkipWhile(f => f != "Email:Email:Active").Skip(1).First().Should().Be("網站:Url:Active");

        var (k, fields) = await SchemaAsync(rig.Admin);
        var supplier = fields.Single(f => f.GetProperty("key").GetString() == k["角色"]).GetProperty("options").EnumerateArray()
            .Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == "供應商").GetProperty("value").GetString()!;
        var buyer = rig.App.AsUser("buyer01");
        var res = await buyer.PostAsJsonAsync($"{Base}/modules/{Partner}/records", new
        {
            values = new Dictionary<string, object> { [k["名稱"]] = "青嶂五金", [k["角色"]] = supplier, [k["網站"]] = "https://supplier.example.com" }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        var id = (await JsonOf(res)).GetProperty("id").GetInt64();

        (await ValueAsync(buyer, id, k["網站"])).Should().Be("https://supplier.example.com");
    }

    [Fact]
    public async Task OnlyCrm_TheSalesRepFillsTheWebsite_PWB03()
    {
        using var rig = new SharedMasterRig();
        await rig.OpenOkAsync("crm", MapTo(rig, "sales", "sales"));
        rig.Blocks(Partner).Select(b => b.Block).Should().Equal("基本資料", "客戶開發");
        rig.Blocks(Partner)[0].Fields.Should().Contain("網站:Url:Active");
        var (k, _) = await SchemaAsync(rig.Admin);
        var id = await PartnerAsync(rig.Admin, "晨曦機械");
        var sales = rig.App.AsUser("sales01");

        var res = await PutAsync(sales, id, k["網站"], "https://customer.example.com");

        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        (await ValueAsync(sales, id, k["網站"])).Should().Be("https://customer.example.com");
    }

    [Fact]
    public async Task Website_MustStartWithHttp_PWB04()
    {
        using var rig = new SharedMasterRig();
        await rig.OpenOkAsync("sales", NoGroups);
        var (k, _) = await SchemaAsync(rig.Admin);
        var id = await PartnerAsync(rig.Admin, "晨曦機械");

        foreach (var bad in new[] { "www.example.com", "ftp://example.com" })
        {
            var res = await PutAsync(rig.Admin, id, k["網站"], bad);
            var body = await res.Content.ReadAsStringAsync();
            res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
            using var doc = JsonDocument.Parse(body);
            var error = doc.RootElement.GetProperty("errors").EnumerateObject().Should().ContainSingle().Which;
            error.Name.Should().Contain(k["網站"]);
            error.Value[0].GetString().Should().Be("網址必須以 http:// 或 https:// 開頭", bad);
        }

        var english = rig.App.AsUser();
        english.DefaultRequestHeaders.Add("X-Locale", "en-US");
        (await (await PutAsync(english, id, k["網站"], "www.example.com")).Content.ReadAsStringAsync())
            .Should().Contain("The URL must start with http:// or https://");

        // 清空欄位時前端送 null
        foreach (var good in new[] { null, "https://www.example.com" })
        {
            var res = await PutAsync(rig.Admin, id, k["網站"], good);
            res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task NoPackagesOpened_ThereIsNoPartnerModule_PWB07()
    {
        using var rig = new SharedMasterRig();

        (await rig.Admin.GetAsync($"{SharedMasterRig.Apps}/packages")).StatusCode.Should().Be(HttpStatusCode.OK);
        rig.StatusOf("partner").Should().BeNull();
        var modules = await rig.Admin.GetAsync($"{Base}/modules");
        modules.StatusCode.Should().Be(HttpStatusCode.OK);
        (await modules.Content.ReadAsStringAsync()).Should().NotContain(Partner);
    }

    [Fact]
    public async Task Export_TheWebsiteBelongsToTheMaster_NotToSales_PWB08()
    {
        using var rig = new SharedMasterRig();
        // 銷售的三個群組都要建：沒對應到群組的欄位權限不會出現在匯出檔
        await rig.OpenOkAsync("sales", CrmMasterTests.SalesBody);
        var (k, _) = await SchemaAsync(rig.Admin);
        var id = await PartnerAsync(rig.Admin, "晨曦機械");
        (await PutAsync(rig.Admin, id, k["網站"], "https://www.example.com")).StatusCode.Should().Be(HttpStatusCode.OK);

        var (master, _) = await rig.ExportAsync("partner");
        var main = master.GetProperty("modules")[0].GetProperty("blocks")[0].GetProperty("fields").EnumerateArray();
        main.Where(f => f.GetProperty("type").GetString() == "url").Select(f => f.GetProperty("code").GetString()).Should().Equal("website");

        var (sales, _) = await rig.ExportAsync("sales");
        var contribution = sales.GetProperty("contributions").EnumerateArray().Single(c => c.GetProperty("master").GetString() == "partner");
        contribution.GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("code").GetString()).Should().Equal("creditLevel", "overDeliveryPercent", "salesTax", "salesCurrency");
        contribution.GetProperty("fieldAccess").EnumerateArray().Select(a => a.GetProperty("field").GetString())
            .Should().Equal("partner/partner.creditLevel");
    }
}

internal static class PermutationExtensions
{
    public static IEnumerable<T[]> Permutations<T>(this IReadOnlyList<T> items) =>
        items.Count <= 1
            ? [items.ToArray()]
            : items.SelectMany((x, i) => items.Where((_, j) => j != i).ToList().Permutations().Select(rest => (T[])[x, .. rest]));
}
