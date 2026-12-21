using DynamicModules.Application.Dynamic.DemoService;
using DynamicModules.Application.Dynamic.DemoService.Scenarios;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic.Demo;

/// <summary>
/// Demo 的共用主檔情境（共用主檔設計 §11.5）：只建立已開啟的應用程式需要的角色；聯絡人掛在客戶公司下，幾位換過公司、任職經歷兩筆以上；
/// CRM 的客戶、潛在客戶轉出的客戶都在往來對象裡。
/// </summary>
[Collection(DemoGeneratedCollection.Name)]
public class MasterScenarioTests(DemoGeneratedFixture fx)
{
    private static DemoPlan PlanFor(params string[] openApps)
    {
        var plan = new DemoPlan(DemoTestHost.Today, new Random(1), new Dictionary<string, IReadOnlyList<DemoRecord>>());
        new MasterScenario(openApps).Plan(plan);
        return plan;
    }

    /// <summary>規劃階段的 <see cref="MasterScenario.ForApp"/>：<see cref="DemoPlan.Records"/> 要等整份時間軸合併後才有，這裡直接讀這個情境建的記錄。</summary>
    private static List<DemoRecord> Of(DemoPlan plan, string appId) =>
        plan.Created.Where(r => r.ModuleCode == MasterScenario.PartnerModule && ((string[])r.Facts["apps"]!).Contains(appId)).ToList();

    [Fact]
    public void OnlyTheRolesTheOpenAppsNeed_AreCreated()
    {
        PlanFor().Steps.Should().BeEmpty("沒有開啟任何用到主檔的應用程式");

        var mesPlan = PlanFor(DemoCatalog.ProductionAppId).Created;
        mesPlan.Should().NotContain(r => r.ModuleCode == MasterScenario.ContactModule, "MES 不用聯絡人");
        mesPlan.Should().NotContain(r => r.ModuleCode == MasterScenario.PartnerModule, "pb4 D-12b：生產不依賴往來對象，只開生產不建公司");
        var mes = Of(PlanFor(DemoCatalog.ProductionAppId, DemoCatalog.SalesAppId), DemoCatalog.ProductionAppId);
        mes.Should().HaveCount(8).And.OnlyContain(p => (string)p.Facts["role"]! == "customer");
        mes.Select(p => (string)p.Facts["name"]!).Should().Equal(["晨曦機械", "遠見電子", "新航物流", "綠野食品", "嵐岳精密", "恆川機械", "曜陽電子", "岳峰精機"],
            "前四家與 CRM 共用，後四家沿用 MES 原本的虛構客戶名稱");

        var crm = PlanFor(DemoCatalog.CrmAppId);
        var partners = crm.Created.Where(r => r.ModuleCode == MasterScenario.PartnerModule).ToList();
        partners.Select(p => (string)p.Facts["role"]!).Distinct().Should().BeEquivalentTo(["customer", "both"], "只開 CRM 時不建供應商");
        partners.Should().HaveCount(10);

        var inventory = PlanFor(DemoCatalog.InventoryAppId).Created;
        var stock = inventory.Where(r => r.ModuleCode == MasterScenario.PartnerModule).ToList();
        stock.Select(p => (string)p.Facts["name"]!).Should().Equal(["晨曦機械", "遠見電子", "新航物流", "綠野食品", "昌盛鋼鐵", "宏達五金", "精工材料", "恆久工業"],
            "三家供應商與一家只有庫存用的客戶沿用原本的虛構名稱，其餘四家客戶由 CRM 的客戶兼任");
        stock.Count(p => (string)p.Facts["role"]! == "supplier").Should().Be(3);
        inventory.Count(r => r.ModuleCode == MasterScenario.ContactModule).Should().Be(0, "庫存不依賴聯絡人（pb3 D-14）");

        var purchase = PlanFor(DemoCatalog.PurchaseAppId).Created;
        purchase.Where(r => r.ModuleCode == MasterScenario.PartnerModule).Select(p => (string)p.Facts["name"]!)
            .Should().Equal(["昌盛鋼鐵", "宏達五金", "精工材料"], "只開採購時只建供應商");
        purchase.Count(r => r.ModuleCode == MasterScenario.ContactModule).Should().Be(3, "供應商各一位聯絡人");
    }

    [Fact]
    public void OnlyTheItemsTheOpenAppsUse_AreCreated()
    {
        static List<DemoRecord> Of(DemoPlan plan, string module) => plan.Created.Where(r => r.ModuleCode == module).ToList();
        static string[] Nos(DemoPlan plan) => [.. Of(plan, MasterScenario.ItemModule).Select(i => (string)i.Facts["no"]!)];

        var mes = PlanFor(DemoCatalog.ProductionAppId);
        Nos(mes).Should().Contain(["SH-01", "BR-09", "RM-003", "TB-01", "TB-07"]).And.NotContain(["RM-001", "FG-101", "SV-001"], "沒開庫存與 CRM 就不建它們的原料、成品與服務");
        Of(mes, MasterScenario.StyleModule).Should().BeEmpty("沒有任何品項屬於款式");

        var crm = PlanFor(DemoCatalog.CrmAppId);
        Nos(crm).Should().Contain(["P-2001", "FG-101", "FG-102", "SV-001"]).And.NotContain(["RM-001", "RM-003", "SH-01"]);
        Of(crm, MasterScenario.StyleModule).Should().ContainSingle();

        var all = PlanFor(DemoCatalog.ProductionAppId, DemoCatalog.CrmAppId, DemoCatalog.InventoryAppId);
        Nos(all).Should().HaveCount(41, "含兩個有換算單位的品項（s2g1）與生產物料表示範的七個品項（s4p2）").And.OnlyHaveUniqueItems();
    }

    /// <summary>產生器用 <see cref="DemoCatalog.ScenariosFor"/> 組情境：主檔情境照傳入的已開啟應用程式決定角色，不看固定清單。</summary>
    [Fact]
    public void ScenariosFor_TheMasterScenarioFollowsTheAppsActuallyOpen()
    {
        static List<DemoRecord> Partners(params string[] openApps)
        {
            var plan = new DemoPlan(DemoTestHost.Today, new Random(1), new Dictionary<string, IReadOnlyList<DemoRecord>>());
            DemoCatalog.ScenariosFor(openApps).OfType<MasterScenario>().Single().Plan(plan);
            return plan.Created.Where(r => r.ModuleCode == MasterScenario.PartnerModule).ToList();
        }
        static IEnumerable<string> Roles(List<DemoRecord> partners) => partners.Select(p => (string)p.Facts["role"]!).Distinct();

        var mesSales = Partners(DemoCatalog.ProductionAppId, DemoCatalog.SalesAppId);
        var all = Partners([.. DemoCatalog.AppIds]);

        Partners(DemoCatalog.ProductionAppId).Should().BeEmpty("pb4 D-12b：生產不依賴往來對象");
        Roles([.. mesSales.Where(p => ((string[])p.Facts["apps"]!).Contains(DemoCatalog.ProductionAppId))]).Should().BeEquivalentTo(["customer"]);
        Roles(all).Should().BeEquivalentTo(["customer", "supplier", "both"]);
        mesSales.Should().HaveCountLessThan(all.Count);
        mesSales.Should().OnlyContain(p => ((string[])p.Facts["apps"]!).All(a => a == DemoCatalog.ProductionAppId || a == DemoCatalog.SalesAppId), "沒開的應用程式不算進公司的使用者");
        Partners().Should().BeEmpty();
    }

    [Fact]
    public void WithAllThreeApps_FourCrmCustomersAreAlsoMesAndInventoryCustomers_EighteenCompaniesInTotal()
    {
        // 生產自己的四家客戶要有銷售開著才建（pb4 D-12b）
        var plan = PlanFor(DemoCatalog.ProductionAppId, DemoCatalog.SalesAppId, DemoCatalog.CrmAppId, DemoCatalog.InventoryAppId, DemoCatalog.PurchaseAppId);
        var partners = plan.Created.Where(r => r.ModuleCode == MasterScenario.PartnerModule).ToList();
        partners.Should().HaveCount(18, "25 家降到 18 家；採購的三家供應商也是庫存的");
        partners.Select(p => (string)p.Facts["name"]!).Should().OnlyHaveUniqueItems();

        var crm = Of(plan, DemoCatalog.CrmAppId);
        var mes = Of(plan, DemoCatalog.ProductionAppId);
        var inventory = Of(plan, DemoCatalog.InventoryAppId);
        crm.Should().HaveCount(10);
        mes.Should().HaveCount(8);
        inventory.Should().HaveCount(8);
        crm.Intersect(mes).Select(p => (string)p.Facts["name"]!).Should().Equal("晨曦機械", "遠見電子", "新航物流", "綠野食品");
        crm.Intersect(inventory).Should().HaveCount(4);
        mes.Intersect(inventory).Should().HaveCount(4);

        // 同一筆往來對象只建一次，早於所有應用程式的第一張引用它的單據
        partners.Should().OnlyContain(p => p.Facts.ContainsKey("apps"));
        plan.Created.Count(r => r.ModuleCode == MasterScenario.ContactModule).Should().Be(18, "CRM 十位、採購開啟時原本進銷存的八位");
    }

    [Fact]
    public void Owners_SalesOwnTheCompaniesCrmOrMesUse_InventoryOnlyCustomersBelongToTheInventoryManager()
    {
        var all = PlanFor(DemoCatalog.ProductionAppId, DemoCatalog.SalesAppId, DemoCatalog.CrmAppId, DemoCatalog.InventoryAppId);
        Of(all, DemoCatalog.CrmAppId).Concat(Of(all, DemoCatalog.ProductionAppId)).Select(p => (string)p.Facts["owner"]!)
            .Should().OnlyContain(o => o == "sales01" || o == "sales02");
        Of(all, DemoCatalog.InventoryAppId).Where(p => (string)p.Facts["role"]! == "supplier").Select(p => (string)p.Facts["owner"]!)
            .Should().OnlyContain(o => o == "buyer01");

        Of(all, DemoCatalog.InventoryAppId).Single(p => (string)p.Facts["name"]! == "恆久工業").Facts["owner"].Should().Be("ops01", "只有庫存用的客戶由庫存主管負責");

        var onlyInventory = Of(PlanFor(DemoCatalog.InventoryAppId), DemoCatalog.InventoryAppId);
        onlyInventory.Where(p => (string)p.Facts["role"]! == "customer").Select(p => (string)p.Facts["owner"]!)
            .Should().HaveCount(5).And.OnlyContain(o => o == "ops01", "只開庫存時客戶的負責人是庫存主管，不是採購人員");
    }

    [Fact]
    public void Contacts_HangUnderCustomers_AndSomeChangedCompanies()
    {
        var contacts = PlanFor(DemoCatalog.CrmAppId).Created.Where(r => r.ModuleCode == MasterScenario.ContactModule).ToList();
        contacts.Should().HaveCount(10);
        contacts.Count(c => (int)c.Facts["employment"]! >= 2).Should().BeGreaterThanOrEqualTo(2);
        contacts.Should().Contain(c => (int)c.Facts["employment"]! == 3, "有人待過兩家以上");
    }

    [Fact]
    public async Task Generated_PartnersAreCustomersWithTheCrmIndustry_AndContactsKeepTheirEmploymentHistory()
    {
        fx.Generated();
        const string partner = "master-partner", contact = "master-contact", employment = "master-employment";
        var role = await fx.Key(partner, "角色");
        var industry = await fx.Key(partner, "產業");
        var partners = await fx.Records(partner);
        partners.Should().HaveCount(24, "共 18 家（CRM 十家，其中四家兼 MES 與庫存客戶；MES 另四家、採購與庫存另三家供應商、庫存另一家客戶），加上兩筆由潛在客戶轉出的客戶、稅別幣別示範的三家客戶與一家日本供應商（txh）");
        var customer = await fx.Opt(partner, "角色", "客戶");
        var both = await fx.Opt(partner, "角色", "客戶與供應商");
        var supplier = await fx.Opt(partner, "角色", "供應商");
        partners.Select(p => DemoGeneratedFixture.Text(p, role)).Should().OnlyContain(r => r == customer || r == both || r == supplier);
        partners.Count(p => DemoGeneratedFixture.Text(p, role) == supplier).Should().Be(4, "只有採購與庫存需要供應商（三家），加稅別幣別示範的日本供應商（txh）");
        partners.Count(p => DemoGeneratedFixture.Text(p, industry) is not null).Should().BeGreaterThanOrEqualTo(10, "CRM 補上產業");

        var contacts = await fx.Records(contact);
        contacts.Should().HaveCount(20, "CRM 十位、採購八位，加銷售示範分支的王雅婷、李家豪");
        var rows = new List<int>();
        foreach (var c in contacts)
        {
            var full = (DynamicRecordResponse)(await fx.As("admin", new GetRecordRequest(c.Id))).Data!;
            rows.Add(full.Details![employment].Count);
        }
        rows.Should().OnlyContain(n => n >= 1);
        rows.Count(n => n >= 2).Should().BeGreaterThanOrEqualTo(2, "幾位聯絡人換過公司");

        (await fx.Records(contact, "sales01")).Should().HaveCount(20, "業務靠 CRM 貢獻的權限看得到聯絡人");
    }

    [Fact]
    public void Addresses_OnlyWhenSalesOrInventoryIsOpen()
    {
        // pb3 D-09、D-15：送貨地址主檔隨銷售或庫存開啟
        static int Count(params string[] openApps) => PlanFor(openApps).Created.Count(r => r.ModuleCode == MasterScenario.AddressModule);
        Count(DemoCatalog.SalesAppId).Should().Be(4);
        Count(DemoCatalog.InventoryAppId).Should().Be(4);
        Count(DemoCatalog.PurchaseAppId, DemoCatalog.ProductionAppId).Should().Be(0);

        // 建立者：銷售開著由業務建，只開庫存時由倉管建（不寫死成業務，只開庫存時業務沒有送貨地址權限）
        static List<string> Creators(params string[] openApps) =>
            PlanFor(openApps).Steps.Where(s => s.Label.StartsWith("送貨地址 ")).Select(s => s.UserId).Distinct().ToList();
        Creators(DemoCatalog.SalesAppId, DemoCatalog.InventoryAppId).Should().Equal("sales01");
        Creators(DemoCatalog.InventoryAppId).Should().Equal("keeper01");
    }

    [Fact]
    public async Task Generated_DawnHasThreeAddresses_VisionOne()
    {
        // pb3 D-15、#178：晨曦機械「中部廠」「南部倉」「東部倉」、遠見電子「北部倉」；業務、倉管看得到（銷售、庫存的權限貢獻）
        fx.Generated();
        const string address = "master-address";
        var name = await fx.Key(address, "名稱");
        var partner = await fx.Key(address, "往來對象");
        var detail = await fx.Key(address, "地址");
        var recipient = await fx.Key(address, "收件人");
        var phone = await fx.Key(address, "電話");
        var partners = (await fx.Records("master-partner")).ToDictionary(p => p.Id, p => p.Title);
        var rows = await fx.Records(address);
        rows.Select(r => $"{partners[r.Values[partner]!.Value.GetInt64()]}/{DemoGeneratedFixture.Text(r, name)}")
            .Should().BeEquivalentTo(["晨曦機械/中部廠", "晨曦機械/南部倉", "晨曦機械/東部倉", "遠見電子/北部倉"]);
        var central = rows.Single(r => DemoGeneratedFixture.Text(r, name) == "中部廠");
        (DemoGeneratedFixture.Text(central, recipient), DemoGeneratedFixture.Text(central, phone), DemoGeneratedFixture.Text(central, detail))
            .Should().Be(("林志明", "02-5550-0101", "示範市工業一路 10 號"));
        (await fx.Records(address, "sales01")).Should().HaveCount(4);
        (await fx.Records(address, "keeper01")).Should().HaveCount(4);
    }
}
