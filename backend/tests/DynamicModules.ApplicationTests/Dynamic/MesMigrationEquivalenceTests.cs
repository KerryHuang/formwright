using System.Text.Json.Nodes;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// 四個舊範本（tests/Fixtures/templates）併入「生產」套件（apps/production.app.json）時沒有丟東西：
/// 每個模組、區塊、欄位（型別與設定）、選項、規則、檢視、權限逐項等價，只允許設計文件 §4.2 列出的改動（白名單）。
/// pb2 起訂單與明細搬到銷售積木包（以客戶開發的報價、訂單為準重組，不再逐項等價），品質異常的訂單改成整合欄位，客戶的貢獻欄位改由銷售貢獻；
/// 品質異常的異常類型、不良原因改成跨產業的選項，依異常類型篩不良原因的規則拿掉（設計 D-12）。
/// pb4 起報修、保養紀錄、更換零件搬到設備保養積木包（apps/maintenance.app.json，模組 key 換成 maint-*、分區「設備保養」，設備參照改指設備主檔），
/// 設備的保養欄位改成設備保養對設備主檔的貢獻（保養週期依 pb4 D-04 改選填）；
/// 品質異常搬到品質管理積木包（apps/quality.app.json，模組 key 換成 quality-issue），訂單、工令改成品質管理對銷售、生產的整合欄位，
/// 加品項、往來對象，群組換成品質管理三群組（pb4 D-07、D-08、D-10）。
/// </summary>
public class MesMigrationEquivalenceTests
{
    private static JsonNode Load(string path) => JsonNode.Parse(File.ReadAllText(path))!;

    // 白名單：舊範本只有 zh-TW、en-US，套件另外補了 th、vi（機器翻譯），這裡去掉再比
    private static readonly JsonNode Mes = StripAddedLocales(Load(Path.Combine(AppContext.BaseDirectory, "apps", "production.app.json")));
    private static readonly JsonNode Sales = StripAddedLocales(Load(Path.Combine(AppContext.BaseDirectory, "apps", "sales.app.json")));
    private static readonly JsonNode Maintenance = StripAddedLocales(Load(Path.Combine(AppContext.BaseDirectory, "apps", "maintenance.app.json")));
    private static readonly JsonNode Quality = StripAddedLocales(Load(Path.Combine(AppContext.BaseDirectory, "apps", "quality.app.json")));

    private static JsonNode StripAddedLocales(JsonNode node)
    {
        switch (node)
        {
            case JsonObject o:
                if (o.ContainsKey("zh-TW")) { o.Remove("th"); o.Remove("vi"); }
                foreach (var child in o.Select(kv => kv.Value).ToList()) if (child is not null) StripAddedLocales(child);
                break;
            case JsonArray a:
                foreach (var child in a) if (child is not null) StripAddedLocales(child);
                break;
        }
        return node;
    }

    public static IEnumerable<object[]> Templates => new[] { "order", "repair", "equipment-care", "quality" }.Select(t => new object[] { t });

    // pb4：搬到設備保養的模組（代號 → 新的模組 key）
    private static readonly Dictionary<string, string> MovedToMaintenance =
        new() { ["repair"] = "maint-repair", ["care"] = "maint-care", ["part"] = "maint-care-part" };
    // pb4：搬到品質管理的模組
    private static readonly Dictionary<string, string> MovedToQuality = new() { ["quality"] = "quality-issue" };

    /// <summary>模組現在所在的積木包（生產、設備保養或品質管理）。</summary>
    private static JsonNode PackageOf(string code) =>
        MovedToMaintenance.ContainsKey(code) ? Maintenance : MovedToQuality.ContainsKey(code) ? Quality : Mes;

    private static JsonObject MesModule(string code) =>
        PackageOf(code)["modules"]!.AsArray().Select(m => m!.AsObject()).Single(m => (string)m["code"]! == code);

    private static bool Same(JsonNode? a, JsonNode? b) => JsonNode.DeepEquals(a, b);

    private static JsonNode? WithoutRefTarget(JsonNode? config)
    {
        var copy = config?.DeepClone().AsObject();
        copy?.Remove("refTarget");
        copy?.Remove("refGuard");
        return copy;
    }

    // 白名單（設計 §4.2）：這些欄位的型別／設定允許不同，或套件多出來的欄位／規則／權限
    private static readonly HashSet<string> ChangedFields = [];
    // 只改參照目標（s2d-0 設備參照改指 MES 自己的模組 equipment，pb4 再改指設備主檔）：型別、其他設定、選項照比，refTarget 斷言等於預期值
    private static readonly Dictionary<string, (string Kind, string Key)> RetargetedRefs =
        new() { ["repair.equipment"] = ("module", "equipment"), ["care.equipment"] = ("module", "equipment") };
    // pb4：參照設備主檔（refTarget.app 是 equipment，沒有角色守衛）
    private static readonly HashSet<string> EquipmentMasterRefs = ["repair.equipment", "care.equipment"];
    // 改指共用主檔的參照（s2d-1f）：目標帶主檔 id，另加角色守衛（只收客戶或兩者）
    private static readonly Dictionary<string, string> MasterRefs = [];
    // pb2：訂單與明細搬到銷售積木包（模組代號 order、order-line）
    private static readonly Dictionary<string, string> MovedToSales = new() { ["order"] = "order", ["line"] = "order-line" };
    // pb2：參照訂單的欄位改成 fromSales 整合的欄位（標籤、型別不變，參照目標改指銷售訂單）；pb4 起由品質管理宣告
    private static readonly HashSet<string> MovedToIntegration = ["quality.order"];
    // 客戶擴充模組移除（s2d-1f，共用主檔設計 §11.2）：欄位變 MES 在往來對象上的貢獻欄位，或併入往來對象的基本欄位（舊代號 → 基本欄位代號）
    private const string MovedToMaster = "customer";
    private static readonly Dictionary<string, string> MergedIntoBaseFields =
        new() { ["paymentTerms"] = "salesPaymentTerms", ["accountRep"] = "owner", ["email"] = "email", ["phone"] = "phone", ["website"] = "website" };
    // 設備從核心實體的擴充模組改為共用主檔設備（pb4 D-03、D-04）：保養欄位是設備保養的貢獻，逐一比對
    private const string MovedToEquipmentMaster = "equipment";
    // 舊範本沒有分區、選單歸到「自訂功能」的模組，套件補上分區：只比對期望的新值
    private static readonly Dictionary<string, string> AddedSections = new() { ["part"] = "設備保養" };
    // 選單分組併入通用名稱（導覽首頁設計 §3）、pb4 搬到設備保養：只比對期望的新繁中分組
    private static readonly Dictionary<string, string> RenamedSections = new() { ["quality"] = "品管", ["repair"] = "設備保養", ["care"] = "設備保養" };
    // 掛工令（s2d-0 加的基本欄位）pb4 改成品質管理 fromProduction 的整合欄位，不再是模組欄位；pb4 D-10 加品項、往來對象
    // hr1a：維修申請加報修部門（HRM 設計 §18.2，fromUser snapshot）
    private static readonly HashSet<string> AddedFields = ["quality.item", "quality.partner", "repair.requesterDept"];
    private static readonly Dictionary<string, string[]> AddedPermissionGroups =
        new() { ["quality"] = ["viewer"] };                                                      // pb4 D-08：品質管理查詢（原生管、業務、業務主管）唯讀
    // pb4 D-08：群組換成品質管理的群組（舊代號 → 新代號，權限內容不變）；業務、業務主管不保留（改當 viewer）
    private static readonly Dictionary<string, Dictionary<string, string>> RenamedPermissionGroups =
        new() { ["quality"] = new() { ["floor"] = "reporter" } };
    private static readonly Dictionary<string, string[]> DroppedPermissionGroups =
        new() { ["quality"] = ["sales", "salesManager"] };
    // pb2 D-12：選項換成通用用語（內容由 ProductionPackageTests.Options_AreGeneric 斷言），型別與設定照比
    private static readonly HashSet<string> ChangedOptions = ["quality.kind", "quality.cause"];
    // pb2 D-12：依異常類型篩不良原因的三條選項篩選規則引用舊代號，整批拿掉
    private static readonly HashSet<string> DroppedRules = ["quality:optionFilter:field:cause"];

    private static string RuleId(string module, JsonNode r) =>
        $"{module}:{(string)r["kind"]!}:{string.Join(',', r["targets"]!.AsArray().Select(t => (string)t!))}";

    [Theory]
    [MemberData(nameof(Templates))]
    public void EveryModuleOfTheTemplate_IsInTheMesPackage_Equivalently(string template)
    {
        // 白名單：套件群組代號不收連字號，sales-manager 在套件裡叫 salesManager（開啟時對應到同一個群組）
        var fixture = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "templates", $"{template}.json"))
            .Replace("\"sales-manager\"", "\"salesManager\""))!;
        foreach (var old in fixture["modules"]!.AsArray().Select(m => m!.AsObject()))
        {
            var code = (string)old["code"]!;
            if (code == MovedToMaster)
            {
                CustomerFields_AreContributedOrMergedIntoThePartner(old);
                continue;
            }
            if (code == MovedToEquipmentMaster)
            {
                CareFields_AreContributedToTheEquipmentMaster(old);
                continue;
            }
            if (MovedToSales.TryGetValue(code, out var salesCode))
            {
                Mes["modules"]!.AsArray().Should().NotContain(m => (string)m!["code"]! == code, $"{code} 搬到銷售");
                Sales["modules"]!.AsArray().Should().Contain(m => (string)m!["code"]! == salesCode, $"{code} 在銷售叫 {salesCode}");
                continue;
            }
            var now = MesModule(code);

            ((string)now["key"]!).Should().Be(MovedToMaintenance.GetValueOrDefault(code) ?? MovedToQuality.GetValueOrDefault(code, "mes-" + (string)old["key"]!), code);
            if (MovedToQuality.ContainsKey(code))
                Mes["modules"]!.AsArray().Should().NotContain(m => (string)m!["code"]! == code, $"{code} 搬到品質管理");
            foreach (var prop in new[] { "name", "icon", "section", "kind", "hostEntityKey", "titleField" })
                if (prop == "section" && AddedSections.TryGetValue(code, out var section))
                {
                    old[prop].Should().BeNull($"{code} 舊範本沒有分區");
                    ((string?)now[prop]?["zh-TW"]).Should().Be(section, $"{code}.{prop}");
                }
                else if (prop == "section" && RenamedSections.TryGetValue(code, out var renamedSection))
                    ((string?)now[prop]?["zh-TW"]).Should().Be(renamedSection, $"{code}.{prop}");
                else if (prop == "section")
                    // 套件的分區補成四語系物件；舊範本是繁中字串，比對繁中值
                    ((string?)now[prop]?["zh-TW"]).Should().Be((string?)old[prop], $"{code}.{prop}");
                else
                    Same(old[prop], now[prop]).Should().BeTrue($"{code}.{prop}");

            // 區塊與欄位
            var nowBlocks = now["blocks"]!.AsArray().ToDictionary(b => (string)b!["code"]!);
            foreach (var oldBlock in old["blocks"]!.AsArray().Select(b => b!))
            {
                var nowFields = nowBlocks[(string)oldBlock["code"]!]!["fields"]!.AsArray().ToDictionary(f => (string)f!["code"]!);
                var nowBlock = nowBlocks[(string)oldBlock["code"]!];
                Same(oldBlock["label"], nowBlock!["label"]).Should().BeTrue($"{code} 區塊 {oldBlock["code"]} 標籤");
                ((int?)oldBlock["columns"]).Should().Be((int?)nowBlock!["columns"], $"{code} 區塊欄數");
                foreach (var oldField in oldBlock["fields"]!.AsArray())
                {
                    var fieldCode = (string)oldField!["code"]!;
                    if (MovedToIntegration.Contains($"{code}.{fieldCode}"))
                    {
                        var integrated = PackageOf(code)["integrations"]!.AsArray().SelectMany(i => i!["fields"]!.AsArray())
                            .Single(f => (string)f!["module"]! == code && (string)f["code"]! == fieldCode)!;
                        Same(oldField["label"], integrated["label"]).Should().BeTrue($"{code}.{fieldCode} 標籤");
                        Same(oldField["type"], integrated["type"]).Should().BeTrue($"{code}.{fieldCode} 型別");
                        ((string?)integrated["config"]?["refTarget"]?["app"]).Should().Be("sales", $"{code}.{fieldCode} 參照銷售訂單");
                        nowFields.Should().NotContainKey(fieldCode, $"{code}.{fieldCode} 不再是模組自己的欄位");
                        continue;
                    }
                    var nowField = nowFields[fieldCode]!;
                    Same(oldField!["label"], nowField["label"]).Should().BeTrue($"{code}.{fieldCode} 標籤");
                    if (ChangedFields.Contains($"{code}.{fieldCode}")) continue;
                    Same(oldField["type"], nowField["type"]).Should().BeTrue($"{code}.{fieldCode} 型別");
                    if (RetargetedRefs.TryGetValue($"{code}.{fieldCode}", out var target))
                    {
                        var nowTarget = nowField["config"]?["refTarget"];
                        ((string?)nowTarget?["kind"]).Should().Be(target.Kind, $"{code}.{fieldCode} 參照目標型態");
                        ((string?)nowTarget?["key"]).Should().Be(target.Key, $"{code}.{fieldCode} 參照目標");
                        if (MasterRefs.TryGetValue($"{code}.{fieldCode}", out var master))
                        {
                            ((string?)nowTarget?["app"]).Should().Be(master, $"{code}.{fieldCode} 參照的主檔");
                            ((string?)nowField["config"]?["refGuard"]?["field"]).Should().Be($"{master}/{master}.role", $"{code}.{fieldCode} 角色守衛");
                        }
                        else if (EquipmentMasterRefs.Contains($"{code}.{fieldCode}"))
                        {
                            ((string?)nowTarget?["app"]).Should().Be(MovedToEquipmentMaster, $"{code}.{fieldCode} 參照設備主檔");
                            nowField["config"]?["refGuard"].Should().BeNull($"{code}.{fieldCode}");
                        }
                        else nowTarget?["app"].Should().BeNull($"{code}.{fieldCode}");
                        Same(WithoutRefTarget(oldField["config"]), WithoutRefTarget(nowField["config"])).Should().BeTrue($"{code}.{fieldCode} 設定（refTarget 以外）");
                    }
                    else
                        Same(oldField["config"], nowField["config"]).Should().BeTrue($"{code}.{fieldCode} 設定");
                    if (!ChangedOptions.Contains($"{code}.{fieldCode}"))
                        Same(oldField["options"], nowField["options"]).Should().BeTrue($"{code}.{fieldCode} 選項");
                }
            }
            // 套件多出來的欄位只能是白名單
            var oldFieldCodes = old["blocks"]!.AsArray().SelectMany(b => b!["fields"]!.AsArray()).Select(f => (string)f!["code"]!).ToHashSet();
            var extra = now["blocks"]!.AsArray().SelectMany(b => b!["fields"]!.AsArray()).Select(f => (string)f!["code"]!)
                .Where(f => !oldFieldCodes.Contains(f)).Select(f => $"{code}.{f}");
            extra.Should().BeSubsetOf(AddedFields, $"{code} 多出的欄位");

            // 規則：除了白名單拿掉的，順序與內容都一樣
            var expectedRules = old["rules"]!.AsArray().Where(r => !DroppedRules.Contains(RuleId(code, r!))).ToList();
            var nowRules = now["rules"]!.AsArray().ToList();
            nowRules.Should().HaveCount(expectedRules.Count, $"{code} 規則數");
            for (var i = 0; i < expectedRules.Count; i++) Same(expectedRules[i], nowRules[i]).Should().BeTrue($"{code} 規則 {i}");

            // 檢視（搬成整合欄位的欄位不再是檢視的欄，pb2 設計：品質異常兩個檢視拿掉訂單）
            var oldViews = old["views"]?.DeepClone();
            foreach (var view in oldViews?.AsArray() ?? [])
                if (view?["columns"] is JsonArray columns)
                    foreach (var c in columns.Where(c => MovedToIntegration.Contains($"{code}.{(string?)c}")).ToList()) columns.Remove(c);
            // v1：設備保養報修加「報修看板」（看板檢視，階段 5 設計 §6.6），不在舊範本裡，比對前拿掉
            var nowViews = now["views"]?.DeepClone();
            if (nowViews is JsonArray nv)
                foreach (var v in nv.Where(v => (string?)v?["display"] == "board").ToList()) nv.Remove(v);
            Same(oldViews, nowViews).Should().BeTrue($"{code} 檢視");

            // 權限：舊的每一筆都在（群組換代號的比對新代號、拿掉的不比），多出來的只能是白名單的群組
            var nowPerms = now["permissions"]!.AsArray();
            var renamed = RenamedPermissionGroups.GetValueOrDefault(code) ?? new Dictionary<string, string>();
            var dropped = DroppedPermissionGroups.GetValueOrDefault(code, []);
            foreach (var p in old["permissions"]!.AsArray().Where(p => !dropped.Contains((string)p!["group"]!)))
            {
                var expected = p!.DeepClone();
                expected["group"] = renamed.GetValueOrDefault((string)p["group"]!, (string)p["group"]!);
                nowPerms.Any(x => Same(expected, x)).Should().BeTrue($"{code} 權限 {expected["group"]}");
            }
            foreach (var g in dropped)
                nowPerms.Should().NotContain(x => (string)x!["group"]! == g, $"{code} 不再有群組 {g}");
            var oldGroups = old["permissions"]!.AsArray().Select(p => renamed.GetValueOrDefault((string)p!["group"]!, (string)p["group"]!)).ToHashSet();
            nowPerms.Select(p => (string)p!["group"]!).Where(g => !oldGroups.Contains(g))
                .Should().BeSubsetOf(AddedPermissionGroups.GetValueOrDefault(code, []), $"{code} 多出的權限群組");
        }
    }

    private static void CustomerFields_AreContributedOrMergedIntoThePartner(JsonObject old)
    {
        Mes["modules"]!.AsArray().Should().NotContain(m => (string)m!["code"]! == MovedToMaster, "客戶擴充模組已移除");
        // pb2：信用等級改由銷售貢獻；網站 #161 起併入基本欄位；pb4 D-12b：生產只帶權限的往來對象貢獻也拿掉
        Mes["contributions"]!.AsArray().Should().NotContain(c => (string)c!["master"]! == "partner");
        var contribution = Sales["contributions"]!.AsArray().Select(c => c!).Single(c => (string)c["master"]! == "partner");
        var contributed = contribution["fields"]!.AsArray().ToDictionary(f => (string)f!["code"]!);
        var partner = StripAddedLocales(Load(Path.Combine(AppContext.BaseDirectory, "apps", "partner.app.json")));
        var baseFields = partner["modules"]![0]!["blocks"]!.AsArray().SelectMany(b => b!["fields"]!.AsArray()).ToDictionary(f => (string)f!["code"]!);
        foreach (var oldField in old["blocks"]!.AsArray().SelectMany(b => b!["fields"]!.AsArray()))
        {
            var fieldCode = (string)oldField!["code"]!;
            if (MergedIntoBaseFields.TryGetValue(fieldCode, out var baseCode))
            {
                contributed.Should().NotContainKey(fieldCode, $"{fieldCode} 併入基本欄位，不再貢獻");
                Same(oldField["type"], baseFields[baseCode]!["type"]).Should().BeTrue($"{fieldCode} → 基本欄位 {baseCode} 型別");
                continue;
            }
            var nowField = contributed[fieldCode]!;
            foreach (var prop in new[] { "type", "label", "config", "options" })
                Same(oldField[prop], nowField[prop]).Should().BeTrue($"貢獻欄位 {fieldCode}.{prop}");
        }
        // s2f §8：銷售另貢獻超交容許 %；txh 另貢獻銷項稅別、交易幣別（MES 範本都沒有，不在上面的逐欄比對）
        contributed.Keys.Should().BeEquivalentTo(["creditLevel", "overDeliveryPercent", "salesTax", "salesCurrency"]);
    }

    private static void CareFields_AreContributedToTheEquipmentMaster(JsonObject old)
    {
        Mes["modules"]!.AsArray().Should().NotContain(m => (string)m!["code"]! == MovedToEquipmentMaster, "設備改成共用主檔");
        var contribution = Maintenance["contributions"]!.AsArray().Select(c => c!).Single(c => (string)c["master"]! == MovedToEquipmentMaster);
        ((string)contribution["module"]!).Should().Be("equipment");
        var contributed = contribution["fields"]!.AsArray().ToDictionary(f => (string)f!["code"]!);
        var oldFields = old["blocks"]!.AsArray().SelectMany(b => b!["fields"]!.AsArray()).ToList();
        contributed.Keys.Should().Equal(oldFields.Select(f => (string)f!["code"]!), "保養欄位照原順序貢獻");
        foreach (var oldField in oldFields)
        {
            var fieldCode = (string)oldField!["code"]!;
            var nowField = contributed[fieldCode]!;
            foreach (var prop in new[] { "type", "label", "options" })
                Same(oldField[prop], nowField[prop]).Should().BeTrue($"貢獻欄位 {fieldCode}.{prop}");
            // 貢獻欄位不得必填（共用主檔 §4.3）：保養週期拿掉必填，其他設定照比
            var oldConfig = oldField["config"]?.DeepClone().AsObject();
            oldConfig?.Remove("required");
            Same(oldConfig, nowField["config"]).Should().BeTrue($"貢獻欄位 {fieldCode}.config");
        }
        foreach (var p in old["permissions"]!.AsArray())
            contribution["permissions"]!.AsArray().Any(x => Same(p, x)).Should().BeTrue($"設備權限 {p!["group"]} 改成貢獻權限");
    }

    [Fact]
    public void LineUnit_IsReferenceToUnitMaster()
    {
        // s2g1：單位改參照單位主檔（轉換可以照抄參照）
        var unit = Sales["modules"]!.AsArray().Single(m => (string)m!["code"]! == "order-line")!["blocks"]!.AsArray()
            .SelectMany(b => b!["fields"]!.AsArray()).Single(f => (string)f!["code"]! == "unit")!;
        ((string)unit["type"]!).Should().Be("reference");
        ((string)unit["config"]!["refTarget"]!["key"]!).Should().Be("unit");
    }

    [Fact]
    public void QualityOnlyRules_AndFieldAccess_FromTheOldDemoSetup_AreNowPartOfThePackage()
    {
        // 原本 Demo 在套用範本後用指令補的：不良率對現場隱藏、重大嚴重度選項只開給品保。
        // pb4 搬到品質管理（D-08）：現場換成回報 reporter；責任單位對業務唯讀那條刪除（業務群組不在品質管理）
        Quality["fieldAccess"]!.AsArray().Select(a => ((string)a!["field"]!, (string)a["group"]!, (string)a["access"]!))
            .Should().Equal(("quality.defectRate", "reporter", "hidden"));
        Quality["optionScopes"]!.AsArray().Select(o => ((string)o!["option"]!, string.Join(",", o["groups"]!.AsArray().Select(g => (string)g!))))
            .Should().Equal(("quality.critical", "qa"));
        Mes["fieldAccess"]!.AsArray().Should().BeEmpty("生產沒有品質異常了");
        Mes["optionScopes"]!.AsArray().Should().BeEmpty();
    }

    [Fact]
    public void WorkOrderAndOrder_AreQualityIntegrations_ProductionKeepsOnlyTheWorkorderOrder()
    {
        // pb4 D-07：品質管理宣告 fromProduction（工令）、fromSales（訂單）；生產的 fromSales 只留工令的來源訂單
        string Fields(JsonNode package, string code) => string.Join(",", package["integrations"]!.AsArray().Single(i => (string)i!["code"]! == code)!["fields"]!
            .AsArray().Select(f => $"{(string)f!["module"]!}.{(string)f["code"]!}->{(string?)f["config"]?["refTarget"]?["app"]}/{(string?)f["config"]?["refTarget"]?["key"]}"));
        Fields(Quality, "fromProduction").Should().Be("quality.workOrder->production/workorder");
        Fields(Quality, "fromSales").Should().Be("quality.order->sales/order");
        // s2e-a：工令多一個可手選的來源訂單明細（帶入來源訂單）；s4p5：MRP 開的工令註明為了哪些訂單（設計 §10「為訂單（參考）」），同樣只在銷售開著時存在
        Fields(Mes, "fromSales").Should().Be("workorder.order->sales/order,workorder.orderLine->sales/order-line,workorder.forOrder->sales/order");
        Quality["integrations"]!.AsArray().Select(i => (string)i!["onPartnerClosed"]!).Should().OnlyContain(x => x == "skip");
    }
}
