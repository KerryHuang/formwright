using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Rules;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using System.Text.Json;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>內建共用主檔 partner（往來對象）、contact（聯絡人，含任職經歷明細）與 item（品項、款式）的套件內容（共用主檔設計 §5.1～§5.3）。</summary>
public class BuiltInMasterPackagesTests
{
    private static readonly IReadOnlyList<AppPackageData> BuiltIns = AppCatalog.Load(AppCatalog.DefaultDirectory).BuiltIns;

    private static AppPackageData Package(string id) => BuiltIns.Single(p => p.Manifest.Id == id);

    private static List<string> Fields(TemplateModule m) =>
        m.Blocks.SelectMany(b => b.Fields).Select(f => $"{f.Code}:{f.Type}".ToLowerInvariant()).ToList();

    private static TemplateField Field(TemplateModule m, string code) => m.Blocks.SelectMany(b => b.Fields).Single(f => f.Code == code);

    [Fact]
    public void Partner_IsAnExtensibleMaster_WithTheBaseFieldsOfTheDesign()
    {
        var p = Package("partner");
        p.Manifest.IsMaster.Should().BeTrue();
        p.Groups.Select(g => g.Code).Should().Equal("steward");
        var m = p.Modules.Should().ContainSingle().Which;
        (m.Code, m.Key, m.Extensible, m.TitleField).Should().Be(("partner", "master-partner", true, "name"));
        Fields(m).Should().Equal("no:autonumber", "name:text", "role:enum", "taxid:text", "phone:phone", "email:email", "website:url", "address:text",
            "owner:user", "salespaymentterms:text", "purchasepaymentterms:text", "active:boolean");
        Field(m, "role").Options.Select(o => o.Code).Should().Equal("customer", "supplier", "both");
        Field(m, "role").Config.TryGetProperty("required", out _).Should().BeFalse("角色可以空白，轉換時由固定值補上");
        Field(m, "active").Config.GetProperty("defaultValue").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public void Partner_HasCustomerAndSupplierViews_FilteredByRole()
    {
        var views = Package("partner").Modules.Single().Views;
        views.Select(v => v.Name.Resolve("zh-TW")).Should().Equal("客戶", "我的客戶", "供應商");
        static List<string> Roles(TemplateView v) =>
            v.Filter!.Value.GetProperty("value").EnumerateArray().Select(x => x.GetString()!).ToList();
        Roles(views[0]).Should().Equal("opt_customer", "opt_both");
        Roles(views[2]).Should().Equal("opt_supplier", "opt_both");
        // 我的客戶（hr1b，HRM 設計 §8.5）：客戶角色且負責人是我
        var mine = views[1].Filter!.Value.GetProperty("all");
        mine[0].GetProperty("value").EnumerateArray().Select(x => x.GetString()).Should().Equal("opt_customer", "opt_both");
        (mine[1].GetProperty("field").GetString(), mine[1].GetProperty("op").GetString()).Should().Be(("owner", "isMe"));
        Package("partner").Modules.Single().Subject.Should().Be(new TemplateSubject("owner"));
    }

    [Fact]
    public void Contact_RequiresPartner_KeepsTheCurrentCompany_AndHasAnEmploymentHistoryDetail()
    {
        var p = Package("contact");
        p.Manifest.IsMaster.Should().BeTrue();
        p.Manifest.Requires.Masters.Should().ContainSingle().Which.Id.Should().Be("partner");
        var contact = p.Modules.Single(m => m.Code == "contact");
        contact.Extensible.Should().BeTrue();
        Fields(contact).Should().Equal("name:text", "partner:reference", "title:text", "phone:phone", "email:email");
        var current = Field(contact, "partner").Config;
        current.GetProperty("required").GetBoolean().Should().BeTrue();
        current.GetProperty("refTarget").GetProperty("app").GetString().Should().Be("partner");

        var employment = p.Modules.Single(m => m.Code == "employment");
        employment.Extensible.Should().NotBe(true, "任職經歷不接受別的應用程式貢獻欄位");
        Fields(employment).Should().Equal("contact:reference", "partner:reference", "title:text", "startdate:date", "enddate:date");
        Field(employment, "contact").Config.GetProperty("relation").GetString().Should().Be("detail");
        Field(employment, "contact").Config.GetProperty("refTarget").GetProperty("key").GetString().Should().Be("contact");
        var company = Field(employment, "partner").Config;
        company.GetProperty("required").GetBoolean().Should().BeTrue();
        company.GetProperty("refTarget").GetProperty("app").GetString().Should().Be("partner");
    }

    [Fact]
    public void Masters_AreFormat7_WithTasksOff()
    {
        // 純主檔預設不用任務（任務設計 §4.4）；明細模組 employment 沒有開關，不寫
        Package("partner").FormatVersion.Should().Be(31, "hr1b 加資料範圍依據與「我的客戶」（格式 31）");
        Package("partner").Modules.Single().TasksEnabled.Should().BeFalse();
        var contact = Package("contact");
        contact.FormatVersion.Should().Be(7);
        contact.Modules.Single(m => m.Code == "contact").TasksEnabled.Should().BeFalse();
        contact.Modules.Single(m => m.Code == "employment").TasksEnabled.Should().BeNull();
        Package("partner").Manifest.Version.Should().Be("1.2.0", "格式 7 只改格式不升版；區塊預設 4 欄時升 1.0.1；只改描述不升版（#139）；網站升基本欄位升 1.1.0（#161）；hr1b 加資料範圍依據與「我的客戶」升 1.2.0（格式 31）");
        var item = Package("item");
        (item.FormatVersion, item.Manifest.Version).Should().Be((24, "2.2.1"));
        item.Modules.Should().OnlyContain(m => m.TasksEnabled == false);
    }

    [Fact]
    public void TheCatalog_HasExactlyTheFiveMasters() =>
        BuiltIns.Where(p => p.Manifest.IsMaster).Select(p => p.Manifest.Id).Should().BeEquivalentTo(["partner", "contact", "item", "address", "equipment", "tax", "currency"]);

    [Fact]
    public void Address_IsAMasterOfDeliveryAddresses_OwnedByPartners()
    {
        // pb3 D-09：格式 7、一個模組，往來對象必填且刪除受限，狀態是下拉（給單據的參照守衛用）
        var p = Package("address");
        (p.FormatVersion, p.Manifest.Version).Should().Be((7, "1.0.0"));
        p.Manifest.IsMaster.Should().BeTrue();
        p.Manifest.Requires.Masters.Select(r => r.Id).Should().Equal("partner");
        p.Groups.Select(g => $"{g.Code}:{g.Name.Resolve("zh-TW")}").Should().Equal("steward:送貨地址管理員");
        var m = p.Modules.Should().ContainSingle().Which;
        (m.Code, m.Key, m.Extensible, m.TitleField).Should().Be(("address", "master-address", true, "name"));
        Fields(m).Should().Equal("name:text", "partner:reference", "recipient:text", "phone:phone", "address:text", "status:enum");
        Field(m, "partner").Config.GetProperty("onDelete").GetString().Should().Be("restrict");
        Field(m, "partner").Config.GetProperty("required").GetBoolean().Should().BeTrue();
        Field(m, "status").Options.Select(o => $"{o.Code}:{o.Label.Resolve("zh-TW")}")
            .Should().Equal("active:使用中", "inactive:停用");
    }

    [Fact]
    public void Item_HasTwoExtensibleModules_WithTheBaseFieldsOfTheDesign()
    {
        var p = Package("item");
        p.Manifest.IsMaster.Should().BeTrue();
        p.Groups.Select(g => g.Code).Should().Equal("steward");
        p.Modules.Select(m => (m.Code, m.Key, m.Extensible, m.TitleField, Section: m.Section!.Resolve("zh-TW"))).Should().Equal(
            ("unit", "master-unit", true, "name", "主檔"), ("item", "master-item", true, "name", "主檔"),
            ("style", "master-item-style", true, "name", "主檔"), ("item-uom", "master-item-uom", null, "seq", "主檔"));
        // 換算單位是品項的明細，權限跟著品項
        p.Modules.Where(m => m.Code != "item-uom").Should().OnlyContain(m => m.Permissions.Single().Group == "steward");

        var item = p.Modules.Single(m => m.Code == "item");
        item.Blocks.Should().ContainSingle().Which.Columns.Should().Be(4);
        Fields(item).Should().Equal("no:text", "name:text", "itemtype:enum", "category:enum", "stockunit:reference",
            "purchaseunit:reference", "salesunit:reference", "price:currency", "cost:currency",
            "supplytype:enum", "style:reference", "active:boolean");
        bool Required(string code) => Field(item, code).Config.TryGetProperty("required", out var r) && r.GetBoolean();
        item.Blocks.Single().Fields.Where(f => Required(f.Code)).Select(f => f.Code).Should().Equal("no", "name", "itemType", "stockUnit");
        Field(item, "itemType").Options.Select(o => o.Code).Should().Equal("goods", "service");
        Field(item, "itemType").Config.GetProperty("defaultValue").GetString().Should().Be("opt_goods");
        Field(item, "category").Options.Select(o => o.Code).Should().Equal("raw", "part", "finished", "merchandise", "consumable");
        Field(item, "supplyType").Options.Select(o => o.Code).Should().Equal("make", "buy");
        Field(item, "style").Config.GetProperty("refTarget").GetProperty("key").GetString().Should().Be("style");
        foreach (var money in new[] { "price", "cost" }) Field(item, money).Config.GetProperty("scale").GetInt32().Should().Be(0);
        Field(item, "active").Config.GetProperty("defaultValue").GetBoolean().Should().BeTrue();

        var style = p.Modules.Single(m => m.Code == "style");
        Fields(style).Should().Equal("no:text", "name:text", "active:boolean");
    }

    /// <summary>服務品項不顯示供應方式（P0-6 的自動化部分）：套件的規則交給前後端共用語意的規則引擎評估。</summary>
    [Theory]
    [InlineData("service", true)]
    [InlineData("goods", false)]
    public void Item_HidesSupplyTypeForServices(string type, bool hidden)
    {
        var item = Package("item").Modules.Single(m => m.Code == "item");
        var rule = item.Rules.Should().ContainSingle().Which;
        rule.Kind.Should().Be(RuleKind.Visibility);
        rule.Targets.Should().Equal("field:supplyType");

        var itemType = new Field
        {
            Id = 1, Key = "f_1", Type = FieldType.Enum, Status = FieldStatus.Active, Config = new FieldConfig(),
            Options = [new FieldOption { Id = 11, Active = true }, new FieldOption { Id = 12, Active = true }]
        };
        var supplyType = new Field { Id = 2, Key = "f_2", Type = FieldType.Enum, Status = FieldStatus.Active, Config = new FieldConfig() };
        // 套件代號換成欄位 Id 與選項值（開啟時系統做的事）
        var condition = rule.Condition.GetRawText().Replace("\"itemType\"", "1").Replace("opt_goods", "opt_11").Replace("opt_service", "opt_12");
        var module = new Module
        {
            Blocks = [new Block { Id = 1, Fields = [itemType, supplyType] }],
            Rules = [new Rule { Kind = rule.Kind, Active = rule.Active, Targets = ["field:2"], Condition = JsonDocument.Parse(condition).RootElement }]
        };
        var values = new Dictionary<string, JsonElement?> { ["f_1"] = JsonSerializer.SerializeToElement(type == "goods" ? "opt_11" : "opt_12") };

        var outcome = RuleEngine.Evaluate(module, values, null, FieldTypeRegistry.CreateDefault(), new HashSet<string>(), new DateOnly(2026, 1, 1));

        outcome.HiddenFieldIds.Contains(2).Should().Be(hidden);
    }

    [Fact]
    public void Apps_UseTheItemMasterInsteadOfTheirOwnProductAndItem()
    {
        foreach (var id in new[] { "sales", "purchase", "inventory", "production" })
        {
            var app = Package(id);
            string[] expected = id is "sales" or "inventory" or "purchase" or "production" ? ["item", "style", "unit", "item-uom"] : ["item", "style", "unit"];
            app.Manifest.Requires.Masters.Single(r => r.Id == "item").Modules.Should().Equal(expected, id);
            app.Modules.Select(m => m.Code).Should().NotContain(["product", "item"]);
            app.Contributions.Where(c => c.Master == "item").Select(c => c.Module).Should().Equal("item", "style", "unit");
            app.Contributions.Single(c => c is { Master: "item", Module: "style" }).Fields.Should().BeEmpty();
        }
        var references = new (string App, string Module, string Field, bool Guarded)[]
        {
            ("sales", "quote-line", "item", false), ("sales", "order-line", "item", false),
            ("purchase", "po-line", "item", false), ("inventory", "receipt-line", "item", true), ("inventory", "shipment-line", "item", true),
            ("inventory", "adjust-line", "item", true), ("inventory", "move", "item", true), ("production", "workorder", "item", true)
        };
        foreach (var (app, module, code, guarded) in references)
        {
            var config = Field(Package(app).Modules.Single(m => m.Code == module), code).Config;
            var target = config.GetProperty("refTarget");
            (target.GetProperty("app").GetString(), target.GetProperty("key").GetString()).Should().Be(("item", "item"), $"{app} {module}.{code}");
            config.TryGetProperty("refGuard", out var guard).Should().Be(guarded, $"{app} {module}.{code}");
            if (!guarded) continue;
            guard.GetProperty("field").GetString().Should().Be("item/item.itemType");
            guard.GetProperty("in").EnumerateArray().Select(x => x.GetString()).Should().Equal("goods");
        }
        Package("crm").Manifest.Version.Should().Be("2.3.0");   // hr1b 加資料範圍依據（格式 31）；2.2.0 是 v1「商機依階段」看板檢視
        Package("sales").Manifest.Version.Should().Be("3.6.0");   // s4p5 訂單明細加未出庫存單位量；3.5.0 是 s4p2 報價可複製（格式 37）；3.4.0 是 s3c4 訂單明細加已開票量、待開折讓；3.3.0 是 hr1b 資料範圍依據、業務本人與主管本部門含下級、「我的報價單」「我的訂單」（格式 31）；3.2.0 是 s3b4 接單摘要
        Package("purchase").Manifest.Version.Should().Be("3.5.0");   // s4p5 接收需求計畫的外購建議（格式 43）；3.4.0 是 s4p4 安全庫存補貨（格式 41）；3.3.0 是 gr1 請購單已送出、已轉採購只有採購人員與主管能改（格式 38）；3.2.0 是 s4p1 請購單與依供應商拆單；3.1.0 是 s3c6 採購明細加已開票量
        Package("inventory").Manifest.Version.Should().Be("4.9.0");   // #531 退回挑選不列已退完的列；   // s4p3 工令轉領料單、用料預留（格式 40）；4.7.0 是 fl1 出貨單加簽收單已回收、簽收日期（入帳後仍可補，格式 39）；4.6.0 是 s4p1 拿掉安全庫存（改由採購的最低量取代）；4.5.0 是 s3c6 進貨明細加已開票量；4.4.0 是 s3c4 出貨明細加已開票量；4.3.0 是 s3c3 出貨明細加已退回量（同積木包履約來源，格式 32；4.2.0 是 s3b4 加庫存進出存（量值期間，格式 27；4.1.0 是 s3b2 庫存月結）
        Package("production").Manifest.Version.Should().Be("3.5.0");   // s4p5 簡化 MRP（格式 43）；3.4.0 是 s4p3 工令用料、依物料表重算用料（格式 40）；3.3.0 是 s4p2 多層物料表與版本、工令帶物料表與製程（格式 37）；3.2.0 是 s3b4 加良率月報（列結構，格式 27）

        // 業務看不到進價
        Package("sales").Contributions.Single(c => c is { Master: "item", Module: "item" }).FieldAccess
            .Select(a => (a.Field, a.Group, a.Access)).Should().Equal(("item/item.cost", "sales", FieldAccess.Hidden));
        // pb4 D-12a：生產查詢對品項不看價，不必另外隱藏進價
        Package("production").Contributions.Single(c => c is { Master: "item", Module: "item" }).FieldAccess.Should().BeEmpty();
    }

    [Fact]
    public void Crm_UsesTheMastersInsteadOfItsOwnCustomerAndContact()
    {
        var crm = Package("crm");
        crm.Manifest.Requires.Masters.Select(r => r.Id).Should().Equal("partner", "contact");
        crm.Manifest.Requires.Apps.Should().BeEmpty();
        crm.Modules.Select(m => m.Code).Should().NotContain(["customer", "contact", "product"]);
        crm.Contributions.Select(c => $"{c.Master}/{c.Module}:{c.Block.Code}").Should()
            .Equal("partner/partner:crm", "contact/contact:crm");
        crm.Contributions[0].Fields.Select(f => f.Code).Should().Equal("industry", "fromLead");
        crm.Contributions[0].Permissions.Select(p => p.Group).Should().Equal("sales", "manager");
        // pb4 D-13：設計人員要讀客戶名稱，由設計案範本的貢獻提供（只帶權限）
        var designCase = Package("design-case").Contributions.Should().ContainSingle().Subject;
        (designCase.Master, designCase.Module, designCase.Fields.Count).Should().Be(("partner", "partner", 0));
        designCase.Permissions.Select(p => (p.Group, p.Privileges.Read, p.Privileges.Add, p.Privileges.Edit)).Should()
            .Equal(("sales", true, true, true), ("manager", true, true, true), ("designer", true, false, false));
        crm.Contributions[1].Permissions.Select(p => p.Group).Should().Equal("sales", "manager");
    }

    [Fact]
    public void ASalesSymbolThatIsNotABaseFieldOfPartner_RefusesStartup()
    {
        var dir = Directory.CreateTempSubdirectory("catalog-builtin-").FullName;
        try
        {
            foreach (var file in Directory.GetFiles(AppCatalog.DefaultDirectory, "*.app.json"))
                File.Copy(file, Path.Combine(dir, Path.GetFileName(file)));
            // pb2：報價單客戶欄位的帶值（partner/partner.phone）在銷售積木包
            var sales = Path.Combine(dir, "sales.app.json");
            File.WriteAllText(sales, File.ReadAllText(sales).Replace("\"partner/partner.phone\"", "\"partner/partner.fax\""));

            var act = () => AppCatalog.Load(dir);
            act.Should().Throw<InvalidOperationException>().Which.Message
                .Should().Contain("sales.app.json").And.Contain("partner/partner.fax 不是主檔 partner 的基本欄位");
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    // ---- txh：稅別 tax、幣別 currency（tax-currency 設計 §4.1、§5.1）----

    [Fact]
    public void Tax_IsAnExtensibleMaster_WithFourFactoryRecords_AndOneDefaultPerDirection()
    {
        var p = Package("tax");
        p.Manifest.IsMaster.Should().BeTrue();
        p.FormatVersion.Should().Be(23);
        p.Groups.Select(g => g.Code).Should().Equal("steward");
        var m = p.Modules.Should().ContainSingle().Which;
        (m.Code, m.Key, m.Extensible, m.TitleField).Should().Be(("tax", "master-tax", true, "name"));
        Fields(m).Should().Equal("name:text", "kind:enum", "rate:percent", "inclusive:boolean", "direction:enum", "defaultsales:boolean", "defaultpurchase:boolean", "active:boolean", "remark:textarea");
        Field(m, "kind").Options.Select(o => o.Code).Should().Equal("taxable", "zero_rated", "exempt");
        p.Checks.Select(c => c.Code).Should().Equal("tax-name-unique", "tax-default-sales-single", "tax-default-purchase-single");
        p.SeedRecords!.Should().HaveCount(4, "使用者 2026-12-03（U-04）：四筆出廠稅別");
    }

    [Fact]
    public void Currency_HasThreeModules_TwentyCurrencies_FourRateTypes_AndABotFeedThatDeclaresTheBase()
    {
        var p = Package("currency");
        p.Manifest.IsMaster.Should().BeTrue();
        p.Modules.Select(m => m.Code).Should().Equal("currency", "rate-type", "rate");
        Fields(p.Modules[0]).Should().Equal("code:text", "name:text", "pricedecimals:integer", "amountdecimals:integer", "rateunit:integer", "fixedrate:decimal", "isbase:boolean", "active:boolean");
        foreach (var locked in new[] { "code", "priceDecimals", "amountDecimals", "rateUnit", "isBase" })
            Field(p.Modules[0], locked).Config.GetProperty("lockWhenReferenced").GetBoolean().Should().BeTrue($"{locked} 被引用後不能改");
        p.SeedRecords!.Count(r => r.Module == "currency").Should().Be(20, "新台幣加臺灣銀行牌告的 19 種外幣");
        p.SeedRecords!.Where(r => r.Module == "rate-type").Select(r => (string?)r.Values["code"]).Should().Equal("spot-buy", "spot-sell", "mid", "customs");
        var feed = p.Feeds.Should().ContainSingle().Which;
        (feed.Provider, feed.Module).Should().Be(("bot-fx", "rate"));
        feed.Base.Should().NotBeNull("bot-fx 只報新台幣，本位幣必須宣告");
    }
}
