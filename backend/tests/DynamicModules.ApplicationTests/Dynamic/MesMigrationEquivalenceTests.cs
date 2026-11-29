using System.Text.Json.Nodes;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// 四個舊範本（tests/Fixtures/templates）併入「生產」套件（apps/production.app.json）時沒有丟東西：
/// 每個模組、區塊、欄位（型別與設定）、選項、規則、檢視、權限逐項等價，只允許設計文件 §4.2 列出的改動（白名單）。
/// pb2 起訂單與明細搬到銷售積木包（以客戶開發的報價、訂單為準重組，不再逐項等價），品質異常的訂單改成整合欄位，客戶的貢獻欄位改由銷售貢獻；
/// 品質異常的異常類型、不良原因改成跨產業的選項，依異常類型篩不良原因的規則拿掉（設計 D-12）。
/// </summary>
public class MesMigrationEquivalenceTests
{
    private static JsonNode Load(string path) => JsonNode.Parse(File.ReadAllText(path))!;

    // 白名單：舊範本只有 zh-TW、en-US，套件另外補了 th、vi（機器翻譯），這裡去掉再比
    private static readonly JsonNode Mes = StripAddedLocales(Load(Path.Combine(AppContext.BaseDirectory, "apps", "production.app.json")));
    private static readonly JsonNode Sales = StripAddedLocales(Load(Path.Combine(AppContext.BaseDirectory, "apps", "sales.app.json")));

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

    private static JsonObject MesModule(string code) =>
        Mes["modules"]!.AsArray().Select(m => m!.AsObject()).Single(m => (string)m["code"]! == code);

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
    // 只改參照目標（s2d-0 設備參照改指 MES 自己的模組 equipment）：型別、其他設定、選項照比，refTarget 斷言等於預期值
    private static readonly Dictionary<string, (string Kind, string Key)> RetargetedRefs =
        new() { ["repair.equipment"] = ("module", "equipment"), ["care.equipment"] = ("module", "equipment") };
    // 改指共用主檔的參照（s2d-1f）：目標帶主檔 id，另加角色守衛（只收客戶或兩者）
    private static readonly Dictionary<string, string> MasterRefs = [];
    // pb2：訂單與明細搬到銷售積木包（模組代號 order、order-line）
    private static readonly Dictionary<string, string> MovedToSales = new() { ["order"] = "order", ["line"] = "order-line" };
    // pb2：參照訂單的欄位改成生產 fromSales 整合的欄位（標籤、型別不變，參照目標改指銷售訂單）
    private static readonly HashSet<string> MovedToIntegration = ["quality.order"];
    // 客戶擴充模組移除（s2d-1f，共用主檔設計 §11.2）：欄位變 MES 在往來對象上的貢獻欄位，或併入往來對象的基本欄位（舊代號 → 基本欄位代號）
    private const string MovedToMaster = "customer";
    private static readonly Dictionary<string, string> MergedIntoBaseFields =
        new() { ["paymentTerms"] = "salesPaymentTerms", ["accountRep"] = "owner", ["email"] = "email", ["phone"] = "phone" };
    // 設備從核心實體的擴充模組改為 MES 自己的模組（s2d-0）：代碼、型態、宿主、標題欄位與區塊都不同，欄位逐一比對
    private static readonly HashSet<string> RehomedModules = ["equipment"];
    // 舊範本沒有分區、選單歸到「自訂功能」的模組，套件補上分區：只比對期望的新值
    private static readonly Dictionary<string, string> AddedSections = new() { ["part"] = "設備" };
    // 選單分組併入通用名稱（導覽首頁設計 §3）：只比對期望的新繁中分組
    private static readonly Dictionary<string, string> RenamedSections = new() { ["quality"] = "品管" };
    private static readonly HashSet<string> AddedFields =
        ["quality.workOrder",                                                                    // 掛工令
         "equipment.no", "equipment.name"];                                                      // 設備自己的編號與名稱（s2d-0）
    private static readonly Dictionary<string, string[]> AddedPermissionGroups =
        new() { ["quality"] = ["planner"] };                                                     // 生管可讀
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
            if (MovedToSales.TryGetValue(code, out var salesCode))
            {
                Mes["modules"]!.AsArray().Should().NotContain(m => (string)m!["code"]! == code, $"{code} 搬到銷售");
                Sales["modules"]!.AsArray().Should().Contain(m => (string)m!["code"]! == salesCode, $"{code} 在銷售叫 {salesCode}");
                continue;
            }
            var now = MesModule(code);

            var rehomed = RehomedModules.Contains(code);
            if (!rehomed) ((string)now["key"]!).Should().Be("mes-" + (string)old["key"]!, code);
            foreach (var prop in rehomed ? new[] { "name", "icon", "section" } : new[] { "name", "icon", "section", "kind", "hostEntityKey", "titleField" })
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
                var nowFields = rehomed
                    ? now["blocks"]!.AsArray().SelectMany(b => b!["fields"]!.AsArray()).ToDictionary(f => (string)f!["code"]!)
                    : nowBlocks[(string)oldBlock["code"]!]!["fields"]!.AsArray().ToDictionary(f => (string)f!["code"]!);
                if (!rehomed)
                {
                    var nowBlock = nowBlocks[(string)oldBlock["code"]!];
                    Same(oldBlock["label"], nowBlock!["label"]).Should().BeTrue($"{code} 區塊 {oldBlock["code"]} 標籤");
                    ((int?)oldBlock["columns"]).Should().Be((int?)nowBlock!["columns"], $"{code} 區塊欄數");
                }
                foreach (var oldField in oldBlock["fields"]!.AsArray())
                {
                    var fieldCode = (string)oldField!["code"]!;
                    if (MovedToIntegration.Contains($"{code}.{fieldCode}"))
                    {
                        var integrated = Mes["integrations"]!.AsArray().SelectMany(i => i!["fields"]!.AsArray())
                            .Single(f => (string)f!["module"]! == code && (string)f["code"]! == fieldCode)!;
                        Same(oldField["label"], integrated["label"]).Should().BeTrue($"{code}.{fieldCode} 標籤");
                        Same(oldField["type"], integrated["type"]).Should().BeTrue($"{code}.{fieldCode} 型別");
                        ((string?)integrated["config"]?["refTarget"]?["app"]).Should().Be("sales", $"{code}.{fieldCode} 參照銷售訂單");
                        nowFields.Should().NotContainKey(fieldCode, $"{code}.{fieldCode} 不再是生產自己的欄位");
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
            Same(oldViews, now["views"]).Should().BeTrue($"{code} 檢視");

            // 權限：舊的每一筆都在，多出來的只能是白名單的群組
            var nowPerms = now["permissions"]!.AsArray();
            foreach (var p in old["permissions"]!.AsArray())
                nowPerms.Any(x => Same(p, x)).Should().BeTrue($"{code} 權限 {p!["group"]}");
            var oldGroups = old["permissions"]!.AsArray().Select(p => (string)p!["group"]!).ToHashSet();
            nowPerms.Select(p => (string)p!["group"]!).Where(g => !oldGroups.Contains(g))
                .Should().BeSubsetOf(AddedPermissionGroups.GetValueOrDefault(code, []), $"{code} 多出的權限群組");
        }
    }

    private static void CustomerFields_AreContributedOrMergedIntoThePartner(JsonObject old)
    {
        Mes["modules"]!.AsArray().Should().NotContain(m => (string)m!["code"]! == MovedToMaster, "客戶擴充模組已移除");
        // pb2：信用等級、網站改由銷售貢獻，生產的往來對象貢獻沒有欄位
        Mes["contributions"]!.AsArray().Single(c => (string)c!["master"]! == "partner")!["fields"]!.AsArray().Should().BeEmpty();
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
        contributed.Keys.Should().BeEquivalentTo(["creditLevel", "website"]);
    }

    [Fact]
    public void LineUnit_IsNowFreeText_BecauseConversionsCannotCopyDropdowns()
    {
        // pb2：訂單明細在銷售積木包，單位仍是文字
        var unit = Sales["modules"]!.AsArray().Single(m => (string)m!["code"]! == "order-line")!["blocks"]!.AsArray()
            .SelectMany(b => b!["fields"]!.AsArray()).Single(f => (string)f!["code"]! == "unit")!;
        ((string)unit["type"]!).Should().Be("text");
    }

    [Fact]
    public void QualityOnlyRules_AndFieldAccess_FromTheOldDemoSetup_AreNowPartOfThePackage()
    {
        // 原本 Demo 在套用範本後用指令補的：責任單位對業務唯讀、不良率對現場隱藏、重大嚴重度選項只開給品保
        Mes["fieldAccess"]!.AsArray().Any(a => (string)a!["field"]! == "quality.responsibleUnit" && (string)a["group"]! == "sales" && (string)a["access"]! == "readOnly")
            .Should().BeTrue();
        Mes["fieldAccess"]!.AsArray().Any(a => (string)a!["field"]! == "quality.defectRate" && (string)a["group"]! == "floor" && (string)a["access"]! == "hidden")
            .Should().BeTrue();
        Mes["optionScopes"]!.AsArray().Any(o => (string)o!["option"]! == "quality.critical" && o["groups"]!.AsArray().Select(g => (string)g!).SequenceEqual(["qa"]))
            .Should().BeTrue();
    }
}
