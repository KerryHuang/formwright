using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetPagedRecords;
using static DynamicModules.Application.Dynamic.DemoService.DemoText;

namespace DynamicModules.Application.Dynamic.DemoService.Scenarios;

/// <summary>
/// 共用主檔的虛構資料（共用主檔設計 §11.5）：往來對象、聯絡人（含任職經歷）、款式與品項，排在使用它們的情境之前，其他情境從
/// <see cref="DemoPlan.Records"/> 的 <see cref="PartnerModule"/>、<see cref="ContactModule"/>、<see cref="ItemModule"/> 引用
/// （公司用 <see cref="ForApp"/>、品項用 <see cref="ItemsForApp"/> 挑自己的那幾筆，指定某一項品項時用 <see cref="ItemByNo"/>）。
/// 只建立當下已開啟、而且已改用主檔的應用程式需要的公司、角色與品項（<see cref="Needs"/>）；沒有任何應用程式需要時什麼都不建。
/// 公司、人名、電話、Email、網站全是虛構（Email 與網站一律 example.com），公司名稱沿用各情境原本的虛構名稱。
/// </summary>
public sealed class MasterScenario(IReadOnlyCollection<string> openApps) : IDemoScenario
{
    public const string PartnerModule = "partner", ContactModule = "contact";
    public const string PartnerSymbol = "partner/partner", ContactSymbol = "contact/contact", EmploymentSymbol = "contact/employment";
    public const string ItemModule = "item", StyleModule = "style";
    public const string ItemSymbol = "item/item", StyleSymbol = "item/style";
    public const string AddressModule = "address", AddressSymbol = "address/address";

    /// <summary>
    /// 銷售示範分支（pb2 設計 D-19）用的兩位聯絡人放在這個代號底下，不混進其他情境輪流取用的 <see cref="ContactModule"/>；
    /// 客戶開發的劇本讓 <see cref="ShowcaseMover"/> 在報價之後換到 <see cref="ShowcaseNewCompany"/>。
    /// </summary>
    public const string ShowcaseContactModule = "contact-showcase";
    public const string ShowcaseMover = "王雅婷", ShowcaseColleague = "李家豪";
    public const string ShowcaseCompany = "晨曦機械", ShowcaseNewCompany = "遠見電子";

    /// <summary>往來對象的負責人（建立時記在 Facts）：銷售的單據由負責人建立，業務的範圍是「本人」、依客戶負責人（hr1b）。</summary>
    public static string OwnerOf(DemoRecord partner) => (string)partner.Facts["owner"]!;

    /// <summary>銷售走查指定的品項（示範單價 120、單位「盒」）。</summary>
    public const string ShowcaseItemNo = "A-100";

    /// <summary>庫存不足走查用的品項（pb3 設計 D-15）：不進期初盤點，只有 <see cref="InventoryScenario"/> 另建的一張盤點調整入庫少量。</summary>
    public const string ShortageItemNo = "A-200";

    /// <summary>容許比例示範（s2f §8）：示範客戶超交、精工材料超收（不用昌盛鋼鐵：出貨劇本的超收示範採購單要看轉換設定的 5%）。</summary>
    public const decimal ShowcaseOverDelivery = 5m, ToleranceItemOverDelivery = 10m, ToleranceSupplierOverReceipt = 3m;
    public const string ToleranceItemNo = "BS-02", ToleranceSupplier = "精工材料";

    public string Key => "master";
    public int Seed => 20261110;

    /// <summary>
    /// 已改用主檔的應用程式：要不要建聯絡人、由誰建立往來對象、從今天前幾天開始建（要早於該應用程式最早引用它的單據）。
    /// </summary>
    private static readonly Dictionary<string, (bool Contacts, string[] Creators, int FromDay)> Needs = new()
    {
        [DemoCatalog.CrmAppId] = (true, ["sales01", "sales02"], -80),
        // 銷售的客戶都同時屬於客戶開發或生產，建立者與時間照那一邊（這裡的日子不早於它們）
        [DemoCatalog.SalesAppId] = (false, ["sales01", "sales02"], -80),
        [DemoCatalog.ProductionAppId] = (false, ["manager01"], -95),
        // 聯絡人只有採購用（庫存的進貨、出貨沒有聯絡人欄位）；供應商、品項兩邊都用，建立者與時間照庫存（排在採購前面）
        [DemoCatalog.InventoryAppId] = (false, ["buyer01"], -100),
        [DemoCatalog.PurchaseAppId] = (true, ["buyer01"], -100)
    };

    /// <summary>
    /// 負責人（只有一位使用者）：橫跨客戶開發或生產的公司由業務輪流負責（客戶開發的「負責業務」與生產的「客戶業務窗口」是同一個欄位）；
    /// 只有庫存或採購用的公司，客戶由庫存主管、供應商由採購人員負責。
    /// </summary>
    private static readonly string[] SalesOwners = ["sales01", "sales02"];

    /// <summary>
    /// 依賴往來對象主檔的應用程式。生產不在內（pb4 D-12b 拿掉依賴）：標著生產的公司是工令來源訂單的客戶，要有銷售開著才建；只開生產時往來對象不開、不建公司。
    /// </summary>
    private static readonly string[] PartnerApps = [DemoCatalog.CrmAppId, DemoCatalog.SalesAppId, DemoCatalog.InventoryAppId, DemoCatalog.PurchaseAppId];
    private const string InventoryCustomerOwner = "ops01", InventorySupplierOwner = "buyer01";

    /// <summary>
    /// 公司：每家列出用它的應用程式（只有其中一個開啟，就會建立）。客戶開發與生產的客戶也都是銷售的客戶（報價、訂單在銷售）。
    /// 共 18 家：客戶開發的十家客戶（其中一家也是供應商）；
    /// 前四家同時是生產與庫存的客戶（同一筆往來對象，角色合併）；生產另有四家自己的客戶，
    /// 庫存另有一家客戶，採購與庫存共用三家供應商。採購開啟時，表上有聯絡人的公司各帶一位聯絡人（沿用原本「聯絡人」文字欄位的稱呼）。
    /// 每個應用程式的公司順序就是這張表的順序。
    /// </summary>
    private static readonly (string Name, string Role, string[] Apps, string? Contact)[] Companies =
    [
        ("晨曦機械", "customer", [DemoCatalog.CrmAppId, DemoCatalog.SalesAppId, DemoCatalog.ProductionAppId, DemoCatalog.InventoryAppId], "張經理"),
        ("遠見電子", "customer", [DemoCatalog.CrmAppId, DemoCatalog.SalesAppId, DemoCatalog.ProductionAppId, DemoCatalog.InventoryAppId], "李小姐"),
        ("新航物流", "customer", [DemoCatalog.CrmAppId, DemoCatalog.SalesAppId, DemoCatalog.ProductionAppId, DemoCatalog.InventoryAppId], "吳先生"),
        ("綠野食品", "customer", [DemoCatalog.CrmAppId, DemoCatalog.SalesAppId, DemoCatalog.ProductionAppId, DemoCatalog.InventoryAppId], "鄭小姐"),
        ("恆展工業", "both", [DemoCatalog.CrmAppId, DemoCatalog.SalesAppId], null), ("藍海貿易", "customer", [DemoCatalog.CrmAppId, DemoCatalog.SalesAppId], null),
        ("巨峰營造", "customer", [DemoCatalog.CrmAppId, DemoCatalog.SalesAppId], null), ("明日設計", "customer", [DemoCatalog.CrmAppId, DemoCatalog.SalesAppId], null),
        ("安泰五金", "customer", [DemoCatalog.CrmAppId, DemoCatalog.SalesAppId], null), ("雲端製造", "customer", [DemoCatalog.CrmAppId, DemoCatalog.SalesAppId], null),
        ("嵐岳精密", "customer", [DemoCatalog.ProductionAppId, DemoCatalog.SalesAppId], null), ("恆川機械", "customer", [DemoCatalog.ProductionAppId, DemoCatalog.SalesAppId], null),
        ("曜陽電子", "customer", [DemoCatalog.ProductionAppId, DemoCatalog.SalesAppId], null), ("岳峰精機", "customer", [DemoCatalog.ProductionAppId, DemoCatalog.SalesAppId], null),
        ("昌盛鋼鐵", "supplier", [DemoCatalog.InventoryAppId, DemoCatalog.PurchaseAppId], "林經理"), ("宏達五金", "supplier", [DemoCatalog.InventoryAppId, DemoCatalog.PurchaseAppId], "陳小姐"),
        ("精工材料", "supplier", [DemoCatalog.InventoryAppId, DemoCatalog.PurchaseAppId], "王先生"),
        ("恆久工業", "customer", [DemoCatalog.InventoryAppId], "黃經理")
    ];

    private static readonly string[] Surnames = ["林", "陳", "王", "張", "李", "黃", "吳", "劉", "蔡", "楊"];
    // 第三格不用「雅婷」：示範分支另有聯絡人王雅婷（ShowcaseMover），避免 Demo 出現兩位同名聯絡人
    private static readonly string[] GivenNames = ["怡君", "家豪", "雅雯", "志明", "淑芬", "建宏", "佩珊", "俊傑", "美玲", "宗翰"];
    private static readonly string[] Titles = ["採購經理", "工廠廠長", "資訊主管", "業務窗口", "財務主管"];

    /// <summary>換過公司的客戶開發聯絡人：聯絡人序號 → 前一家公司的序號（任職經歷兩筆以上）。第 7 位待過兩家。</summary>
    private static readonly Dictionary<int, int[]> FormerCompanies = new() { [2] = [5], [4] = [8], [7] = [0, 3] };

    /// <summary>
    /// 品項的建立者與建立日（距今天數），依這個順序取第一個開啟中且用到該品項的應用程式：庫存排最前；採購緊接在後（只開採購時由採購人員建立）。兩者的建立者（ops01、buyer01）都對到採購群組，寫得進採購貢獻的最低量與主要供應商。
    /// 建立日要早於最早引用品項的單據；款式比品項早一天。
    /// </summary>
    private static readonly (string App, string Creator, int FromDay)[] ItemCreators =
    [
        (DemoCatalog.InventoryAppId, "ops01", -90), (DemoCatalog.PurchaseAppId, "buyer01", -90), (DemoCatalog.ProductionAppId, "planner01", -90), (DemoCatalog.CrmAppId, "manager01", -77),
        (DemoCatalog.SalesAppId, "manager01", -77)
    ];

    /// <summary>送貨地址的建立者：依序取第一個開著的應用程式（銷售業務、只開庫存時是庫存倉管；兩邊的群組都有送貨地址的新增權）。</summary>
    private static readonly (string App, string Creator)[] AddressCreators =
    [
        (DemoCatalog.SalesAppId, "sales01"), (DemoCatalog.InventoryAppId, "keeper01")
    ];

    private const string ClassicStyleNo = "ST-001", ClassicStyleName = "經典款";

    // 會出現在採購單上的品項（PurchaseScenario）也列採購
    private static readonly string[] Stock = [DemoCatalog.InventoryAppId, DemoCatalog.PurchaseAppId];
    private static readonly string[] Sold = [DemoCatalog.CrmAppId, DemoCatalog.SalesAppId, DemoCatalog.InventoryAppId];
    private static readonly string[] SoldBought = [.. Sold, DemoCatalog.PurchaseAppId];
    private static readonly string[] Traded = [DemoCatalog.SalesAppId, DemoCatalog.InventoryAppId, DemoCatalog.PurchaseAppId];
    private static readonly string[] Made = [DemoCatalog.ProductionAppId, DemoCatalog.SalesAppId, DemoCatalog.InventoryAppId];

    /// <summary>
    /// 品項：分類是成品的實物自製、其他實物外購、服務不設供應方式。<c>Price</c> 是參考售價、<c>Cost</c> 是進價（採購明細帶它）；
    /// <c>ReorderMin</c> 是最低量（採購貢獻，s4p D-06 取代原本的安全庫存；採購開啟時才寫）；<c>Classic</c> 表示屬於款式「經典款」。
    /// <c>Supplier</c> 是主要供應商（採購貢獻，s4p §5.3；採購開啟時才寫），請購明細預設帶它。
    /// </summary>
    private sealed record ItemSpec(string No, string Name, string Category, string Unit, int Price, int Cost, string[] Apps,
        int? ReorderMin = null, bool Service = false, bool Classic = false, string? Supplier = null);

    /// <summary>主要供應商示範：請購轉採購依它拆成兩張（<see cref="PurchaseScenario"/>）。</summary>
    public const string SteelSupplier = "昌盛鋼鐵", HardwareSupplier = "宏達五金";

    private static readonly ItemSpec[] Items =
    [
        new("RM-001", "鋼材 S45C 板", "raw", "kg", 110, 85, Stock, 200, Supplier: SteelSupplier),
        new("RM-002", "合金鋼棒", "raw", "kg", 156, 120, Stock, 150, Supplier: SteelSupplier),
        new("RM-003", "鋁錠", "raw", "kg", 140, 105, Made),
        new("PT-001", "標準軸承", "part", "pcs", 234, 180, Stock, 50, Supplier: HardwareSupplier),
        new("PT-002", "標準襯套", "part", "pcs", 195, 150, Stock, 50, Supplier: HardwareSupplier),
        new("PT-003", "定位銷組", "part", "set", 830, 640, Stock, 20),
        new("CS-001", "潤滑油", "consumable", "L", 338, 260, Stock, 30), new("CS-002", "拋光砂紙", "consumable", "pack", 125, 95, Stock, 40),
        new("FG-001", "成品外殼", "finished", "pcs", 6800, 5200, SoldBought, 5),
        new("FG-101", "經典款置物盒（霧黑）", "finished", "個", 360, 230, Sold, Classic: true),
        new("FG-102", "經典款置物盒（銀灰）", "finished", "個", 380, 240, Sold, Classic: true),
        new("P-2001", "工業感測器", "finished", "個", 1200, 780, Sold), new("P-2002", "可程式控制器", "finished", "台", 8600, 5600, Sold),
        new("P-2003", "伺服馬達", "finished", "具", 5400, 3500, Sold), new("P-2004", "電源供應器", "finished", "個", 950, 620, Sold),
        new("P-2005", "人機介面面板", "finished", "台", 12800, 8300, Sold), new("P-2006", "安裝支架組", "finished", "組", 480, 310, Sold),
        new("P-2007", "訊號線材", "finished", "條", 160, 100, Sold),
        new("SH-01", "傳動軸", "finished", "pcs", 180, 117, Made), new("BS-02", "軸承座", "finished", "pcs", 150, 98, Made),
        new("PN-03", "定位銷", "finished", "pcs", 60, 39, Made), new("BP-04", "底板", "finished", "pcs", 2400, 1560, Made),
        new("HS-05", "鋁合金外殼", "finished", "pcs", 5200, 3380, Made), new("GR-06", "齒輪", "finished", "pcs", 860, 560, Made),
        new("FL-07", "法蘭", "finished", "pcs", 320, 210, Made), new("HP-08", "散熱板", "finished", "pcs", 450, 290, Made),
        new("BR-09", "固定支架", "finished", "pcs", 90, 58, Made),
        new("SV-001", "安裝服務", "", "式", 3000, 1800, SoldBought, Service: true), new("SV-002", "運費", "", "式", 500, 350, Sold, Service: true),
        new("SV-003", "保固延長", "", "年", 2400, 1200, Sold, Service: true),
        new(ShowcaseItemNo, "六角螺絲", "part", "盒", 120, 80, Traded),
        new(ShortageItemNo, "法蘭墊片", "part", "片", 45, 30, Traded)
    ];

    /// <summary>某個應用程式用的品項（依 <see cref="Items"/> 的順序）；那個應用程式沒開時是空的。</summary>
    public static List<DemoRecord> ItemsForApp(DemoPlan plan, string appId) =>
        plan.Records.GetValueOrDefault(ItemModule, [])
            .Where(i => i.Facts.GetValueOrDefault("apps") is string[] apps && apps.Contains(appId)).ToList();

    /// <summary>用品項的單位文字（pcs、set、kg…）取單位主檔的那一筆。</summary>
    public static DemoRecord UnitOf(DemoPlan plan, string text) =>
        plan.Records[UnitModule].Single(u => (string?)u.Facts["code"] == Units[text].Code);

    /// <summary>用品號取品項；沒建立那一項時丟例外。</summary>
    public static DemoRecord ItemByNo(DemoPlan plan, string no) =>
        plan.Records[ItemModule].Single(i => (string?)i.Facts["no"] == no);

    /// <summary>某個應用程式的往來對象（依 <see cref="Companies"/> 的順序，橫跨多個應用程式的公司每個都會列到）；那個應用程式沒開時是空的。</summary>
    public static List<DemoRecord> ForApp(DemoPlan plan, string appId) =>
        plan.Records.GetValueOrDefault(PartnerModule, [])
            .Where(p => p.Facts.GetValueOrDefault("apps") is string[] apps && apps.Contains(appId)).ToList();

    public void Plan(DemoPlan plan)
    {
        var apps = openApps.Where(Needs.ContainsKey).ToHashSet();
        if (apps.Count == 0) return;
        var today = plan.Today;

        // ---- 往來對象 ----
        // 一家公司只建一次：建立者與時間照它開啟中的應用程式裡最早開始用主檔的那一個（單據才不會早於公司）
        var partners = new Dictionary<int, DemoRecord>();
        var perApp = new Dictionary<string, int>();
        var salesOwned = 0;
        for (var i = 0; i < Companies.Length; i++)
        {
            var (name, role, companyApps, _) = Companies[i];
            var active = companyApps.Where(apps.Contains).ToArray();
            if (!active.Any(PartnerApps.Contains)) continue;
            var primary = active.MinBy(a => Needs[a].FromDay)!;
            var k = perApp[primary] = perApp.GetValueOrDefault(primary) + 1;
            var (_, creators, fromDay) = Needs[primary];
            var n = i;
            var owner = active.Any(a => a is DemoCatalog.CrmAppId or DemoCatalog.SalesAppId or DemoCatalog.ProductionAppId) ? SalesOwners[salesOwned++ % SalesOwners.Length]
                : role == "supplier" ? InventorySupplierOwner : InventoryCustomerOwner;
            var record = plan.Create(PartnerModule, plan.At(today.AddDays(fromDay + k - 1)), creators[(k - 1) % creators.Length], $"往來對象 {name} 建立", ctx =>
            {
                var m = ctx.Masters!;
                var values = m.Values(PartnerSymbol,
                    ("name", name), ("role", m.Opt(PartnerSymbol, role)), ("taxId", $"{90000000 + n * 1371:00000000}"),
                    ("phone", $"02-5550-{1000 + n * 37:0000}"), ("email", $"service{n + 1}@example.com"), ("website", $"https://p{n + 1:000}.example.com"),
                    ("address", $"示範市中山路 {100 + n * 8} 號"), ("owner", owner), ("active", true));
                if (role != "supplier") values[m.Key($"{PartnerSymbol}.salesPaymentTerms")] = Json(n % 2 == 0 ? "月結 30 天" : "月結 60 天");
                if (role != "customer") values[m.Key($"{PartnerSymbol}.purchasePaymentTerms")] = Json(n % 2 == 0 ? "月結 30 天" : "月結 60 天");
                // 超收容許 %（s2f §8）：示範供應商 3%（採購人員建立、有採購貢獻欄位的寫入權）；超交 % 見 PlanTolerances
                if (name == ToleranceSupplier && ctx.Purchase is { } purchase)
                    values[purchase.Key($"{PartnerSymbol}.overReceiptPercent")] = System.Text.Json.JsonSerializer.SerializeToElement(ToleranceSupplierOverReceipt);
                return new CreateRecordRequest(m.Ids.ModuleKeys[PartnerSymbol], values);
            });
            record.Facts["name"] = name;
            record.Facts["role"] = role;
            record.Facts["owner"] = owner;
            record.Facts["apps"] = active;
            record.Facts["primary"] = primary;
            partners[i] = record;
        }

        // ---- 帶聯絡人的公司（採購開啟時）：一家一位，任職經歷只有目前這一家；橫跨客戶開發的公司另有客戶開發的聯絡人 ----
        var stock = Needs[DemoCatalog.PurchaseAppId];
        foreach (var (i, partner) in partners.Where(p => Companies[p.Key].Contact is not null && apps.Contains(DemoCatalog.PurchaseAppId) && stock.Contacts))
        {
            var name = Companies[i].Contact!;
            var record = plan.Create(ContactModule, plan.At(today.AddDays(stock.FromDay + 10)), stock.Creators[0],
                $"聯絡人 {Companies[i].Name} {name} 建立", ctx =>
                {
                    var m = ctx.Masters!;
                    return new CreateRecordRequest(m.Ids.ModuleKeys[ContactSymbol], m.Values(ContactSymbol, ("name", name), ("partner", partner.Id)),
                        Details: new Dictionary<string, List<DetailRowInput>>
                        {
                            [m.Ids.ModuleKeys[EmploymentSymbol]] = [new DetailRowInput(null, m.Values(EmploymentSymbol, ("partner", partner.Id)), null)]
                        });
                });
            record.Facts["name"] = name;
            record.Facts["partner"] = partner;
            record.Facts["employment"] = 1;
        }

        if (apps.Contains(DemoCatalog.CrmAppId) && Needs[DemoCatalog.CrmAppId].Contacts) PlanCrmContacts(plan, partners);
        PlanItems(plan, apps, partners.Values);
        if (apps.Contains(DemoCatalog.SalesAppId)) PlanTolerances(plan, partners.Values);
        if (apps.Contains(DemoCatalog.SalesAppId)) PlanShowcaseContacts(plan, partners.Values);
        if (AddressCreators.FirstOrDefault(c => apps.Contains(c.App)).Creator is { } addressCreator)
            PlanAddresses(plan, partners.Values, addressCreator);
    }

    /// <summary>
    /// 超交容許 %（s2f §8）：是銷售貢獻的欄位，建立者（常是採購、庫存人員）沒有寫入權，改由銷售主管在第一張訂單前補設：
    /// 示範客戶 5%、軸承座（BS-02）10%，其他留空（退回品項或轉換設定）。時間固定，不多抽亂數。
    /// </summary>
    private static void PlanTolerances(DemoPlan plan, IEnumerable<DemoRecord> partners)
    {
        var at = plan.Today.AddDays(-82).ToDateTime(new TimeOnly(9, 0));
        if (partners.FirstOrDefault(p => (string?)p.Facts["name"] == ShowcaseCompany) is { } showcase)
            plan.Update(showcase, at, "manager01", $"往來對象 {ShowcaseCompany} 設定超交容許 %", (ctx, r) =>
                new UpdateRecordRequest(r.Id, ctx.Sales!.Values(PartnerSymbol, ("overDeliveryPercent", ShowcaseOverDelivery)), r.RowVersion));
        // 品項是本劇本建的：在 plan.Created，不在 plan.Records（那只有前面劇本的記錄）
        if (plan.Created.FirstOrDefault(i => i.ModuleCode == ItemModule && (string?)i.Facts["no"] == ToleranceItemNo) is { } item)
            plan.Update(item, at.AddMinutes(1), "manager01", $"品項 {ToleranceItemNo} 設定超交容許 %", (ctx, r) =>
                new UpdateRecordRequest(r.Id, ctx.Sales!.Values(ItemSymbol, ("overDeliveryPercent", ToleranceItemOverDelivery)), r.RowVersion));
    }

    /// <summary>
    /// 送貨地址（pb3 D-09、D-15）：送貨地址主檔隨銷售或庫存開啟；晨曦機械三個（中部廠、南部倉、東部倉）、遠見電子一個（北部倉），其他客戶不建。東部倉由 <see cref="ShipmentScenario"/> 在訂單選了之後停用（#178）。
    /// 建立者見 <see cref="AddressCreators"/>，排在公司建立之後、訂單之前。
    /// </summary>
    private static void PlanAddresses(DemoPlan plan, IEnumerable<DemoRecord> partners, string creator)
    {
        var today = plan.Today;
        var byName = partners.ToDictionary(p => (string)p.Facts["name"]!);
        foreach (var (company, name, recipient, phone, address) in new[]
        {
            (ShowcaseCompany, "中部廠", "林志明", "02-5550-0101", "示範市工業一路 10 號"),
            (ShowcaseCompany, "南部倉", "陳美玲", "02-5550-0202", "示範市倉儲路 5 號"),
            (ShowcaseCompany, "東部倉", "王建宏", "02-5550-0404", "示範市港口路 7 號"),
            (ShowcaseNewCompany, "北部倉", "黃俊傑", "02-5550-0303", "示範市科學路 3 號")
        })
        {
            if (!byName.TryGetValue(company, out var partner)) continue;
            var record = plan.Create(AddressModule, plan.At(today.AddDays(-70)), creator, $"送貨地址 {company} {name} 建立", ctx =>
            {
                var m = ctx.Masters!;
                return new CreateRecordRequest(m.Ids.ModuleKeys[AddressSymbol], m.Values(AddressSymbol,
                    ("name", name), ("partner", partner.Id), ("recipient", recipient), ("phone", phone), ("address", address),
                    ("status", m.Opt(AddressSymbol, "active"))));
            });
            record.Facts["name"] = name;
            record.Facts["partner"] = partner;
            record.Facts["address"] = address;
        }
    }

    /// <summary>銷售示範分支的聯絡人：一位掛在報價客戶底下（之後換公司），一位本來就在另一家公司；各一筆任職經歷。</summary>
    private static void PlanShowcaseContacts(DemoPlan plan, IEnumerable<DemoRecord> partners)
    {
        var today = plan.Today;
        var byName = partners.ToDictionary(p => (string)p.Facts["name"]!);
        var no = 20;
        foreach (var (name, companyName) in new[] { (ShowcaseMover, ShowcaseCompany), (ShowcaseColleague, ShowcaseNewCompany) })
        {
            if (!byName.TryGetValue(companyName, out var company)) continue;
            var n = no++;
            var record = plan.Create(ShowcaseContactModule, plan.At(today.AddDays(-60)), "sales01", $"聯絡人 {companyName} {name} 建立", ctx =>
            {
                var m = ctx.Masters!;
                return new CreateRecordRequest(m.Ids.ModuleKeys[ContactSymbol], m.Values(ContactSymbol,
                        ("name", name), ("partner", company.Id), ("title", "採購經理"),
                        ("phone", $"0912-555-{100 + n * 7:000}"), ("email", $"contact{n}@example.com")),
                    Details: new Dictionary<string, List<DetailRowInput>>
                    {
                        [m.Ids.ModuleKeys[EmploymentSymbol]] = [new DetailRowInput(null, m.Values(EmploymentSymbol,
                            ("partner", company.Id), ("title", "採購經理"), ("startDate", Iso(today.AddYears(-3)))), null)]
                    });
            });
            record.Facts["name"] = name;
            record.Facts["partner"] = company;
        }
    }

    /// <summary>客戶開發的聯絡人：掛在客戶開發的客戶公司下；幾位換過公司，任職經歷有兩筆以上。</summary>
    private static void PlanCrmContacts(DemoPlan plan, IReadOnlyDictionary<int, DemoRecord> partners)
    {
        var today = plan.Today;
        var users = Needs[DemoCatalog.CrmAppId].Creators;
        var companies = partners.Keys.Where(k => Companies[k].Apps.Contains(DemoCatalog.CrmAppId)).Take(Surnames.Length).ToList();
        for (var c = 0; c < companies.Count; c++)
        {
            var n = c;
            var current = partners[companies[c]];
            var former = (FormerCompanies.GetValueOrDefault(c) ?? []).Where(k => partners.ContainsKey(k)).Select(k => partners[k]).ToList();
            var at = plan.At(today.AddDays(-66 + c));
            var name = $"{Surnames[c]}{GivenNames[c]}";
            var record = plan.Create(ContactModule, at, users[c % users.Length], $"聯絡人 {name} 建立", ctx =>
            {
                var m = ctx.Masters!;
                var rows = new List<DetailRowInput>();
                var start = today.AddYears(-2 - former.Count);
                foreach (var previous in former)
                {
                    rows.Add(new DetailRowInput(null, m.Values(EmploymentSymbol, ("partner", previous.Id), ("title", "業務專員"),
                        ("startDate", Iso(start)), ("endDate", Iso(start.AddYears(1).AddDays(-1)))), null));
                    start = start.AddYears(1);
                }
                rows.Add(new DetailRowInput(null, m.Values(EmploymentSymbol, ("partner", current.Id), ("title", Titles[n % Titles.Length]),
                    ("startDate", Iso(start))), null));
                return new CreateRecordRequest(m.Ids.ModuleKeys[ContactSymbol], m.Values(ContactSymbol,
                        ("name", name), ("partner", current.Id), ("title", Titles[n % Titles.Length]),
                        ("phone", $"0912-555-{100 + n * 7:000}"), ("email", $"contact{n + 1}@example.com")),
                    Details: new Dictionary<string, List<DetailRowInput>> { [m.Ids.ModuleKeys[EmploymentSymbol]] = rows });
            });
            record.Facts["name"] = name;
            record.Facts["partner"] = current;
            record.Facts["employment"] = former.Count + 1;
        }
    }

    private const string UnitModule = "item/unit";

    // 品項的單位文字 → 單位主檔代碼；出廠沒有的單位（Name 非 null）由劇本先建，小數位 0
    private static readonly Dictionary<string, (string Code, string? Name)> Units = new()
    {
        ["pcs"] = ("PC", null), ["個"] = ("EA", null), ["kg"] = ("KG", null), ["L"] = ("L", null), ["pack"] = ("PK", null), ["式"] = ("LOT", null),
        ["set"] = ("SET", "組"), ["組"] = ("SET", "組"), ["台"] = ("UNIT", "台"), ["具"] = ("SETS", "具"), ["年"] = ("YR", "年"),
        ["條"] = ("STRIP", "條"), ["盒"] = ("CTN", "盒"), ["片"] = ("SHT", "片"),
        ["瓶"] = ("BTL", null), ["箱"] = ("BOX", null), ["打"] = ("DZ", null), ["棧板"] = ("PLT", "棧板")
    };

    internal const string WaterItemNo = "BV-001", CleanerItemNo = "CL-001";

    /// <summary>有換算單位的示範品項（s2g1）：庫存單位瓶；<c>Price</c>、<c>Cost</c> 以預設銷售、採購單位計。</summary>
    private sealed record PackSpec(string No, string Name, int Price, int Cost, string[] Apps,
        string? SalesUnit, string? PurchaseUnit, (string Unit, int Ratio)[] Conversions);

    private static readonly PackSpec[] Packs =
    [
        new(WaterItemNo, "氣泡水 330ml", 480, 25920, SoldBought, "箱", "棧板", [("箱", 24), ("打", 12), ("棧板", 1440)]),
        new(CleanerItemNo, "清潔劑 4L", 520, 90, Traded, null, null, [("箱", 4)])
    ];

    /// <summary>
    /// 物料表示範的品項（s4p2，設計 §16）：只在生產開著時建。和 <see cref="Packs"/> 一樣 <c>apps</c> 事實留空，
    /// 其他劇本照比例或亂數挑品項時挑不到它們（既有示範資料不變），生產劇本照品號取。Category 決定供應方式以外的分類；Make 是自製。
    /// </summary>
    internal sealed record BomItemSpec(string No, string Name, string Category, string Unit, int Price, int Cost, bool Make);

    internal const string TableItemNo = "TB-01", TopItemNo = "TB-02", LegItemNo = "TB-03", StrongLegItemNo = "TB-04", BracketItemNo = "TB-05",
        BoardItemNo = "TB-06", PaintItemNo = "TB-07", DrawerItemNo = "TB-08", FrameItemNo = "TB-09";

    private static readonly BomItemSpec[] BomItems =
    [
        new(TableItemNo, "木作餐桌", "finished", "個", 12000, 7800, true), new(TopItemNo, "桌面板", "part", "片", 3000, 1900, true),
        new(LegItemNo, "桌腳", "part", "pcs", 400, 260, false), new(StrongLegItemNo, "加固桌腳", "part", "pcs", 520, 340, false),
        new(BracketItemNo, "角鐵", "part", "pcs", 60, 35, false), new(BoardItemNo, "實木板材", "raw", "kg", 120, 80, false),
        new(PaintItemNo, "塗料", "consumable", "L", 450, 300, false),
        // 展開的失敗標記（修正第一輪）：抽屜只有草稿物料表（沒有生效版本）、桌框是自製卻沒有物料表
        new(DrawerItemNo, "抽屜", "part", "個", 900, 600, true), new(FrameItemNo, "桌框", "part", "個", 1500, 1000, true)
    ];

    /// <summary>單位記錄：出廠的接手、其餘建立。時間固定（不抽亂數，後面劇本的日期不受影響），早於第一個品項。</summary>
    private static Dictionary<string, DemoRecord> PlanUnits(DemoPlan plan, IReadOnlyCollection<string> apps)
    {
        var result = new Dictionary<string, DemoRecord>();
        // 銷售的訂單劇本另有手打品名的列，單位用 pcs、set、kg
        var texts = Items.Where(i => i.Apps.Any(apps.Contains)).Select(i => i.Unit);
        texts = texts.Concat(Packs.Where(p => p.Apps.Any(apps.Contains)).SelectMany(p => p.Conversions.Select(c => c.Unit).Prepend("瓶")));
        if (apps.Contains(DemoCatalog.SalesAppId)) texts = texts.Concat(["pcs", "set", "kg"]);
        if (apps.Contains(DemoCatalog.ProductionAppId)) texts = texts.Concat(BomItems.Select(i => i.Unit));
        var specs = texts.Select(t => Units[t]).Distinct().ToList();
        if (specs.Count == 0) return result;
        var creator = ItemCreators.First(c => apps.Contains(c.App)).Creator;
        var at = plan.Today.AddDays(ItemCreators.Min(c => c.FromDay) - 2).ToDateTime(new TimeOnly(8, 0));
        foreach (var (code, name) in specs)
        {
            result[code] = name is null
                ? plan.Adopt(UnitModule, at, creator, $"單位 {code} 接手", (ctx, ct) => FindUnitAsync(ctx.Masters!, code, ct))
                : plan.Create(UnitModule, at, creator, $"單位 {code} 建立", ctx =>
                {
                    var m = ctx.Masters!;
                    return new CreateRecordRequest(m.Ids.ModuleKeys[UnitModule],
                        m.Values(UnitModule, ("code", code), ("name", name), ("decimals", 0), ("active", true)));
                });
            result[code].Facts["code"] = code;
        }
        return result;
    }

    private static async Task<ServiceResult> FindUnitAsync(DemoContext masters, string code, CancellationToken ct)
    {
        var page = await masters.Sender.Send(new GetPagedRecordsRequest(masters.Ids.ModuleKeys[UnitModule], 1, PagedRequest.MaxPagesSize, null, [], [], null), ct);
        if (!page.IsSuccess) return page;
        var key = masters.Key($"{UnitModule}.code");
        var found = ((PagedResponse<DynamicRecordResponse>)page.Data!).Items
            .FirstOrDefault(r => r.Values.TryGetValue(key, out var v) && v?.GetString() == code);
        return found is null ? ServiceResult.NotFound(MessageRef.Literal($"找不到單位 {code}")) : ServiceResult.Success(found);
    }

    private static void PlanItems(DemoPlan plan, IReadOnlyCollection<string> apps, IEnumerable<DemoRecord> partners)
    {
        var today = plan.Today;
        var units = PlanUnits(plan, apps);
        DemoRecord? classic = null;
        foreach (var spec in Items)
        {
            var active = spec.Apps.Where(apps.Contains).ToArray();
            if (active.Length == 0) continue;
            var (_, creator, fromDay) = ItemCreators.First(c => active.Contains(c.App));
            if (spec.Classic && classic is null)
            {
                classic = plan.Create(StyleModule, plan.At(today.AddDays(fromDay - 1)), creator, $"款式 {ClassicStyleName} 建立", ctx =>
                {
                    var m = ctx.Masters!;
                    return new CreateRecordRequest(m.Ids.ModuleKeys[StyleSymbol],
                        m.Values(StyleSymbol, ("no", ClassicStyleNo), ("name", ClassicStyleName), ("active", true)));
                });
            }
            var type = spec.Service ? "service" : "goods";
            var style = spec.Classic ? classic : null;
            var bought = active.Contains(DemoCatalog.PurchaseAppId);
            var mainSupplier = spec.Supplier is { } supplierName
                ? partners.FirstOrDefault(p => (string?)p.Facts["name"] == supplierName) : null;
            var record = plan.Create(ItemModule, plan.At(today.AddDays(fromDay)), creator, $"品項 {spec.No} 建立", ctx =>
            {
                var m = ctx.Masters!;
                var values = m.Values(ItemSymbol, ("no", spec.No), ("name", spec.Name), ("itemType", m.Opt(ItemSymbol, type)),
                    ("stockUnit", units[Units[spec.Unit].Code].Id), ("price", (decimal)spec.Price), ("cost", (decimal)spec.Cost), ("active", true));
                if (!spec.Service)
                {
                    values[m.Key($"{ItemSymbol}.category")] = m.Opt(ItemSymbol, spec.Category);
                    values[m.Key($"{ItemSymbol}.supplyType")] = m.Opt(ItemSymbol, spec.Category == "finished" ? "make" : "buy");
                }
                if (style is not null) values[m.Key($"{ItemSymbol}.style")] = System.Text.Json.JsonSerializer.SerializeToElement(style.Id);
                // 最低量與主要供應商是採購貢獻的欄位，在它的對照裡
                if (bought && ctx.Purchase is { } purchase)
                {
                    if (spec.ReorderMin is { } min)
                        values[purchase.Key($"{ItemSymbol}.reorderMin")] = System.Text.Json.JsonSerializer.SerializeToElement((decimal)min);
                    if (mainSupplier is not null)
                        values[purchase.Key($"{ItemSymbol}.mainSupplier")] = System.Text.Json.JsonSerializer.SerializeToElement(mainSupplier.Id);
                }
                return new CreateRecordRequest(m.Ids.ModuleKeys[ItemSymbol], values);
            });
            record.Facts["no"] = spec.No;
            record.Facts["name"] = spec.Name;
            record.Facts["apps"] = active;
            record.Facts["itemType"] = type;
            record.Facts["category"] = spec.Category;
        }
        PlanPacks(plan, apps, units);
        PlanBomItems(plan, apps, units);
    }

    /// <summary>物料表示範品項：時間固定、不抽亂數，生產開著才建。</summary>
    private static void PlanBomItems(DemoPlan plan, IReadOnlyCollection<string> apps, Dictionary<string, DemoRecord> units)
    {
        if (!apps.Contains(DemoCatalog.ProductionAppId)) return;
        var (_, creator, fromDay) = ItemCreators.First(c => c.App == DemoCatalog.ProductionAppId);
        for (var i = 0; i < BomItems.Length; i++)
        {
            var spec = BomItems[i];
            var at = plan.Today.AddDays(fromDay).ToDateTime(new TimeOnly(16, i));
            var record = plan.Create(ItemModule, at, creator, $"品項 {spec.No} 建立", ctx =>
            {
                var m = ctx.Masters!;
                var values = m.Values(ItemSymbol, ("no", spec.No), ("name", spec.Name), ("itemType", m.Opt(ItemSymbol, "goods")),
                    ("category", m.Opt(ItemSymbol, spec.Category)), ("supplyType", m.Opt(ItemSymbol, spec.Make ? "make" : "buy")),
                    ("stockUnit", units[Units[spec.Unit].Code].Id), ("price", (decimal)spec.Price), ("cost", (decimal)spec.Cost), ("active", true));
                return new CreateRecordRequest(m.Ids.ModuleKeys[ItemSymbol], values);
            });
            record.Facts["no"] = spec.No;
            record.Facts["name"] = spec.Name;
            record.Facts["apps"] = Array.Empty<string>();
            record.Facts["itemType"] = "goods";
            record.Facts["category"] = spec.Category;
        }
    }

    /// <summary>
    /// 時間固定、不抽亂數；<c>apps</c> 事實留空，其他劇本照比例或亂數挑品項時挑不到它們（既有示範資料不變），要用的劇本照品號取。
    /// </summary>
    private static void PlanPacks(DemoPlan plan, IReadOnlyCollection<string> apps, Dictionary<string, DemoRecord> units)
    {
        const string lineSymbol = "item/item-uom";
        var at = plan.Today.AddDays(ItemCreators.Min(c => c.FromDay) - 1).ToDateTime(new TimeOnly(9, 0));
        foreach (var spec in Packs)
        {
            var active = spec.Apps.Where(apps.Contains).ToArray();
            if (active.Length == 0) continue;
            var creator = ItemCreators.First(c => active.Contains(c.App)).Creator;
            long UnitId(string text) => units[Units[text].Code].Id;
            var record = plan.Create(ItemModule, at, creator, $"品項 {spec.No} 建立", ctx =>
            {
                var m = ctx.Masters!;
                var values = m.Values(ItemSymbol, ("no", spec.No), ("name", spec.Name), ("itemType", m.Opt(ItemSymbol, "goods")),
                    ("category", m.Opt(ItemSymbol, "consumable")), ("supplyType", m.Opt(ItemSymbol, "buy")),
                    ("stockUnit", UnitId("瓶")), ("price", (decimal)spec.Price), ("cost", (decimal)spec.Cost), ("active", true));
                if (spec.SalesUnit is { } sales) values[m.Key($"{ItemSymbol}.salesUnit")] = System.Text.Json.JsonSerializer.SerializeToElement(UnitId(sales));
                if (spec.PurchaseUnit is { } buy) values[m.Key($"{ItemSymbol}.purchaseUnit")] = System.Text.Json.JsonSerializer.SerializeToElement(UnitId(buy));
                return new CreateRecordRequest(m.Ids.ModuleKeys[ItemSymbol], values, Details: new()
                {
                    [m.Ids.ModuleKeys[lineSymbol]] = spec.Conversions.Select(c => new RecordService.Commands.UpdateRecord.DetailRowInput(null,
                        m.Values(lineSymbol, ("unit", UnitId(c.Unit)), ("ratio", (decimal)c.Ratio), ("active", true)), null)).ToList()
                });
            });
            record.Facts["no"] = spec.No;
            record.Facts["name"] = spec.Name;
            record.Facts["apps"] = Array.Empty<string>();
            record.Facts["itemType"] = "goods";
            record.Facts["category"] = "consumable";
        }
    }

    private static System.Text.Json.JsonElement? Json(string value) => System.Text.Json.JsonSerializer.SerializeToElement(value);
}
