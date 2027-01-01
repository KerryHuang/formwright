using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.AppService.SharedMasters;
using DynamicModules.Application.Dynamic.PermissionService.Data;
using DynamicModules.Application.Dynamic.RuleService.Commands.SaveRules;
using DynamicModules.Application.Dynamic.TemplateService;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Approvals;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Formulas;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.AppService.Upgrade;

/// <summary>
/// 一個比對項目（套件更新設計 §6.2）。Props 的鍵是屬性名，多語屬性每個語系一個鍵（<c>name|en-US</c>），值已正規化。
/// Parent 是它所屬的上層項目（欄位屬於區塊、區塊屬於模組）；上層在現況不存在時，這一項隨上層一起處理、不另外列。
/// Refs 是項目內容裡出現的代號（給相依判斷用，§6.5）。
/// </summary>
public sealed record UpgradeItem(string Id, string Section, string? Module, I18nText? Label, IReadOnlyDictionary<string, JsonNode?> Props)
{
    public string? Parent { get; init; }
    public IReadOnlySet<string> Refs { get; init; } = new HashSet<string>();
    /// <summary>權限類項目（模組權限、欄位例外、選項範圍）：既有物件上的只列出（Q5），新物件的算附帶權限（Q12）。</summary>
    public bool IsPermission { get; init; }

    /// <summary>共用主檔的權限項目：每個動作實際會寫的範圍（#598）。只給附帶權限顯示用，比對仍看 Props 的 scope。</summary>
    public IReadOnlyDictionary<string, string>? ActionScopes { get; init; }
    /// <summary>附帶權限掛在哪個項目上（權限類才有）。</summary>
    public string? Owner { get; init; }
    public long? GroupId { get; init; }
    /// <summary>貢獻對主檔基本欄位的收緊（pb0）：掛在貢獻上（現況沒有它自己的欄位物件），新增的可以勾選套用，既有的只列出。</summary>
    public bool BaseFieldRestriction { get; init; }
}

/// <summary>
/// 把一份 <see cref="AppPackageData"/> 換成比對項目（§6.2）。基準、新版、現況都走這一份，所以正規化只有一處。
/// 群組代號一律換成客戶群組 id（§6.2.1）：<paramref name="groupOf"/> 回 null 的（略過或沒對應）不列入；
/// 多個代號對到同一個客戶群組時照開啟的合併規則合成一筆。<paramref name="bound"/> 判斷欄位、區塊、選項有沒有對照列，
/// 沒有的是客戶新增（§6.3），不進項目、只算數量。
/// </summary>
public static class UpgradeItems
{
    /// <summary>
    /// 明文「不比對」的屬性與理由（§13、§18 覆蓋率測試）：record 其他的公開屬性一律自動進比對，新屬性不會被漏掉。
    /// 鍵是 record 名稱，值是屬性名（C# 名稱）。
    /// </summary>
    public static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> NotCompared =
        new Dictionary<string, IReadOnlyDictionary<string, string>>
        {
            [nameof(AppPackageData)] = Reasons(
                ("Format", "格式名稱固定"), ("FormatVersion", "讀成同一份物件後才比，格式版號不是內容（§13）"),
                ("Manifest", "名稱、圖示另成應用程式資訊項目；版號、依賴、vendor 另外檢查（§7、§8.2）"),
                ("Groups", "群組另成群組段，只看新代號（§6.2）"), ("Modules", "逐模組展開"), ("FieldAccess", "展開成欄位例外項目"),
                ("OptionScopes", "展開成選項範圍項目"), ("Reports", "逐份展開"), ("Dashboards", "保留 section，只能是空陣列"),
                ("Workflows", "展開成狀態機、狀態、轉移"), ("Conversions", "逐個展開"), ("Events", "逐個展開"), ("PrintTemplates", "逐個展開"),
                ("Checks", "逐個展開"), ("Ledgers", "逐個展開"), ("Integrations", "逐個展開"), ("Contributions", "展開成貢獻、區塊、欄位、權限"),
                ("TaskRules", "逐個展開"), ("ApprovalFlows", "逐個展開"), ("SeedRecords", "只在主檔第一次開啟時建立，升版不比對（s2g1 C-17）"),
                ("Feeds", "外部資料來源不逐項比對：升版時整份換成新版的宣告，執行狀態依來源代號保留（s2ha，tx1a §8.8 實作補充）"),
                ("PeriodLocks", "展開成鎖定組、成員、授權項目（s3b1 審查必修 2）"),
                ("Structures", "結構不逐項比對：是平台推導的設定、不是客戶資料，升版時整份依新版宣告同步（AppUpgrader 改寫 StructuresJson，s4p2 K-02）"),
                ("Plans", "計畫不逐項比對：是平台推導的設定、不是客戶資料，升版時整份依新版宣告同步（AppUpgrader 呼叫 PlanInstaller，s4p4 K-06）；客戶的排程設定另存、升版保留"),
                ("TraceTotals", "同積木包的履約來源不逐項比對：是平台推導的設定、不是客戶資料，升版時整份依新版宣告同步（AppUpgrader 呼叫 SyncPackageTraceTotalsAsync，s3c K-04）"),
                ("UpgradeTogether", "不是內容：只決定新版哪些項目要一起套用（AppUpgradePreviewer 併進項目的相依，ac2r R-03）")),
            [nameof(AppUpgradeTogether)] = Reasons(("Items", "一起套用的項目識別，不是內容（ac2r R-03）")),
            [nameof(AppPeriodLock)] = Reasons(("Code", "識別"), ("Members", "逐成員展開"), ("LockGroups", "展開成授權項目"), ("UnlockGroups", "展開成授權項目")),
            [nameof(AppPeriodLockMember)] = Reasons(("Module", "識別")),
            [nameof(AppSeedRecord)] = Reasons(("Module", "不比對（s2g1 C-17）"), ("Values", "不比對（s2g1 C-17）")),
            [nameof(AppTraceTotal)] = Reasons(("Target", "整份依新版宣告同步，不逐項比對（s3c K-04）"), ("Module", "整份依新版宣告同步，不逐項比對（s3c K-04）"),
                ("Trace", "整份依新版宣告同步，不逐項比對（s3c K-04）"), ("Sum", "整份依新版宣告同步，不逐項比對（s3c K-04）"),
                ("States", "整份依新版宣告同步，不逐項比對（s3c K-04）"), ("Where", "整份依新版宣告同步，不逐項比對（s3c K-04）")),
            // 走到這裡只經頂層 traceTotals[].where；轉換與整合裡的 where 隨 AppConversion、AppIntegrationDecl 整份序列化比對
            [nameof(AppConversionWhere)] = Reasons(("Via", "隨頂層 traceTotals 整份同步（s3c K-04）"), ("Field", "隨頂層 traceTotals 整份同步（s3c K-04）"),
                ("In", "隨頂層 traceTotals 整份同步（s3c K-04）"), ("OnEmpty", "隨頂層 traceTotals 整份同步（s3c K-04）")),
            [nameof(AppFeed)] = Reasons(("Code", "整份換成新版宣告，不逐項比對（s2ha）"), ("Provider", "整份換成新版宣告，不逐項比對（s2ha）"), ("Module", "整份換成新版宣告，不逐項比對（s2ha）"), ("Key", "整份換成新版宣告，不逐項比對（s2ha）"), ("Map", "整份換成新版宣告，不逐項比對（s2ha）"), ("Base", "整份換成新版宣告，不逐項比對（s2ha）")),
            [nameof(AppFeedBase)] = Reasons(("Flagged", "整份換成新版宣告，不逐項比對（s2ha）"), ("Value", "整份換成新版宣告，不逐項比對（s2ha）")),
            [nameof(AppStructure)] = Reasons(("Code", "整份依新版宣告同步，不逐項比對（s4p2 K-02）"), ("Module", "整份依新版宣告同步，不逐項比對（s4p2 K-02）"), ("Output", "整份依新版宣告同步，不逐項比對（s4p2 K-02）"), ("Base", "整份依新版宣告同步，不逐項比對（s4p2 K-02）"), ("Date", "整份依新版宣告同步，不逐項比對（s4p2 K-02）"), ("Status", "整份依新版宣告同步，不逐項比對（s4p2 K-02）"), ("Lines", "整份依新版宣告同步，不逐項比對（s4p2 K-02）"), ("Component", "整份依新版宣告同步，不逐項比對（s4p2 K-02）"), ("Qty", "整份依新版宣告同步，不逐項比對（s4p2 K-02）"), ("Label", "整份依新版宣告同步，不逐項比對（s4p2 K-02）"), ("Scrap", "整份依新版宣告同步，不逐項比對（s4p2 K-02）"), ("Unit", "整份依新版宣告同步，不逐項比對（s4p2 K-02）")),
            [nameof(AppStructureStatus)] = Reasons(("Field", "整份依新版宣告同步，不逐項比對（s4p2 K-02）"), ("Active", "整份依新版宣告同步，不逐項比對（s4p2 K-02）")),
            [nameof(AppPlan)] = Plan("Code", "Name", "Action", "Hint", "Guide", "Kind", "Subject", "Threshold", "Supply", "Outputs", "RunLog", "Lot", "Otherwise", "Schedule", "Demand", "Explode", "Recycle"),
            [nameof(AppPlanExplode)] = Plan("Structure", "When"),
            [nameof(AppPlanOrigin)] = Plan("Field", "Integration"),
            [nameof(AppPlanSubject)] = Plan("Module", "Where"),
            [nameof(AppPlanSource)] = Plan("Code", "Module", "Subject", "Qty", "HeaderStates", "Balance", "Measure", "Integration", "Required", "Date", "Origin"),
            [nameof(AppPlanRunLog)] = Plan("Module", "Lines", "Note", "Rows", "Header", "Columns", "Results"),
            [nameof(AppPlanRunHeader)] = Plan("Status", "Reason", "Trigger", "Date", "StartedAt", "FinishedAt", "Checked", "Below", "Suggested", "OutputCount", "Outputs", "Counts", "Recycled"),
            [nameof(AppPlanRunStatus)] = Plan("Field", "Succeeded", "Failed"),
            [nameof(AppPlanRunTrigger)] = Plan("Field", "Manual", "Scheduled"),
            [nameof(AppPlanRunColumns)] = Plan("Subject", "Threshold", "Supply", "Total", "Qty", "Result", "Notes", "Output", "Lot", "Unit", "UnitQty", "Level", "Demand", "Net", "Date", "Copy"),
            [nameof(AppPlanOutput)] = Plan("Code", "Target", "Lines", "Per", "LineSet", "When", "Set", "Unit", "OrderBy", "Overflow", "StructureField", "Plan"),
            [nameof(AppPlanSet)] = Plan("To", "From", "Integration"),
            [nameof(AppPlanUnit)] = Plan("Field", "Fallback", "Decimals", "Active", "Ratio"),
            [nameof(AppPlanRatio)] = Plan("Module", "Match", "Value", "Active"),
            [nameof(AppPlanMatch)] = Plan("Field", "Eq"),
            [nameof(AppPlanOtherwise)] = Plan("Result", "When"),
            [nameof(AppPlanSchedule)] = Plan("Time", "Active", "RunAs"),
            [nameof(AppManifest)] = Reasons(
                ("Id", "識別"), ("Version", "版號判斷（§7.2）"), ("Description", "只在開啟前的清單顯示，開啟後不存"),
                ("Vendor", "只顯示，不同時預覽提醒（§7.1）"), ("Requires", "前置條件，在 §8.2 檢查"), ("Kind", "開啟後不能改"),
                ("IsMaster", "由 Kind 推導的計算屬性"), ("IsTemplate", "由 Kind 推導的計算屬性")),
            [nameof(AppManifestRequires)] = Reasons(("Apps", "前置條件，在 §8.2 檢查"), ("Entities", "前置條件，在 §8.2 檢查"), ("Masters", "前置條件，在 §8.2 檢查")),
            [nameof(AppRequirementData)] = Reasons(("Id", "前置條件，在 §8.2 檢查"), ("Modules", "前置條件，在 §8.2 檢查")),
            [nameof(AppGroup)] = Reasons(("Code", "群組段的識別（§6.2.1）"), ("Name", "只在群組段顯示；開啟後是客戶群組，名稱由客戶管")),
            [nameof(TemplateModule)] = Reasons(
                ("Code", "識別"), ("Key", "模組 key 開啟時可改，之後不能改"), ("Blocks", "逐區塊展開"), ("Rules", "另成規則組項目（Q7）"),
                ("Views", "逐檢視展開"), ("Permissions", "展開成模組權限項目"),
                ("Extensible", "不存資料庫，執行期直接讀目前套件；現況匯出也取自候選新版，比了永遠一致（審查 S3）")),
            [nameof(TemplateBlock)] = Reasons(("Code", "識別"), ("Fields", "逐欄位展開；欄位所在區塊與排序不比（T7）")),
            [nameof(TemplateField)] = Reasons(("Code", "識別"), ("Options", "逐選項展開；選項排序不比（T7）"),
                ("ExcludeFromAi", "只在開啟與從範本建立時寫入、只加不減（名稱多語設計 §8.1）；升級不比、不改客戶現值，新增的欄位照套件寫入")),
            [nameof(TemplateOption)] = Reasons(("Code", "識別")),
            [nameof(TemplateView)] = Reasons(),
            [nameof(TemplatePermission)] = Reasons(("Group", "換成客戶群組 id 當識別（§6.2.1）")),
            [nameof(AppFieldAccess)] = Reasons(("Field", "識別"), ("Group", "換成客戶群組 id 當識別（§6.2.1）")),
            [nameof(AppOptionScope)] = Reasons(("Option", "識別")),
            [nameof(AppPackageReport)] = Reasons(("Code", "識別")),
            [nameof(AppWorkflow)] = Reasons(("Module", "識別"), ("States", "逐狀態展開"), ("Transitions", "逐轉移展開")),
            [nameof(AppWorkflowState)] = Reasons(("Option", "識別")),
            [nameof(AppWorkflowTransition)] = Reasons(("From", "識別"), ("To", "識別")),
            [nameof(AppConversion)] = Reasons(("Code", "識別")),
            [nameof(AppEvent)] = Reasons(("Code", "識別")),
            [nameof(AppCheck)] = Reasons(("Code", "識別")),
            [nameof(AppPrintTemplate)] = Reasons(("Code", "識別")),
            [nameof(AppTaskRule)] = Reasons(("Code", "識別")),
            [nameof(AppApprovalFlow)] = Reasons(("Code", "識別")),
            [nameof(AppLedger)] = Reasons(("Module", "識別")),
            [nameof(AppIntegrationDecl)] = Reasons(("Code", "識別")),
            [nameof(AppContribution)] = Reasons(
                ("Master", "識別"), ("Module", "識別"), ("Fields", "逐欄位展開"), ("Permissions", "展開成權限項目"), ("FieldAccess", "展開成欄位例外項目")),
        };

    /// <summary>
    /// 手工挑屬性比對的 record（覆蓋率測試用，審查 M2）：這些 record 不走 <see cref="Generic"/>，比哪些屬性寫在 <see cref="Extract"/>，
    /// 每個公開屬性都必須在這裡或 <see cref="NotCompared"/>，新增屬性沒歸類測試就失敗。
    /// </summary>
    public static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> HandCompared = new Dictionary<string, IReadOnlySet<string>>
    {
        [nameof(AppPackageData)] = new HashSet<string>(),
        [nameof(AppManifest)] = new HashSet<string> { "Name", "Icon" },
        [nameof(AppManifestRequires)] = new HashSet<string>(),
        [nameof(AppRequirementData)] = new HashSet<string>(),
        [nameof(AppSeedRecord)] = new HashSet<string>(),
        [nameof(AppFeed)] = new HashSet<string>(),
        [nameof(AppFeedBase)] = new HashSet<string>(),
        [nameof(AppStructure)] = new HashSet<string>(),
        [nameof(AppStructureStatus)] = new HashSet<string>(),
        [nameof(AppPlan)] = new HashSet<string>(),
        [nameof(AppUpgradeTogether)] = new HashSet<string>(),
        [nameof(AppPlanExplode)] = new HashSet<string>(),
        [nameof(AppPlanOrigin)] = new HashSet<string>(),
        [nameof(AppPlanSubject)] = new HashSet<string>(),
        [nameof(AppPlanSource)] = new HashSet<string>(),
        [nameof(AppPlanRunLog)] = new HashSet<string>(),
        [nameof(AppPlanRunHeader)] = new HashSet<string>(),
        [nameof(AppPlanRunStatus)] = new HashSet<string>(),
        [nameof(AppPlanRunTrigger)] = new HashSet<string>(),
        [nameof(AppPlanRunColumns)] = new HashSet<string>(),
        [nameof(AppPlanOutput)] = new HashSet<string>(),
        [nameof(AppPlanSet)] = new HashSet<string>(),
        [nameof(AppPlanUnit)] = new HashSet<string>(),
        [nameof(AppPlanRatio)] = new HashSet<string>(),
        [nameof(AppPlanMatch)] = new HashSet<string>(),
        [nameof(AppPlanOtherwise)] = new HashSet<string>(),
        [nameof(AppPlanSchedule)] = new HashSet<string>(),
        [nameof(AppTraceTotal)] = new HashSet<string>(),
        [nameof(AppConversionWhere)] = new HashSet<string>(),
        [nameof(AppPeriodLock)] = new HashSet<string> { "Name", "AllowOpenRecords" },
        [nameof(AppPeriodLockMember)] = new HashSet<string> { "DateField", "OpenStates" },
        [nameof(AppGroup)] = new HashSet<string>(),
        [nameof(TemplateField)] = new HashSet<string> { "Type", "Label", "Config", "Active" },
        [nameof(TemplatePermission)] = new HashSet<string> { "Privileges", "Scope" },
        [nameof(AppFieldAccess)] = new HashSet<string> { "Access" },
        [nameof(AppOptionScope)] = new HashSet<string> { "Groups" },
    };

    /// <summary>
    /// 整份序列化比對的 record（走 <see cref="Generic"/> 或整個值當一個屬性）：扣掉 <see cref="NotCompared"/> 的屬性一律自動比，
    /// 新屬性不會被漏掉；它們底下的 record 隨序列化一起比。
    /// </summary>
    public static readonly IReadOnlySet<string> AutoCompared = new HashSet<string>
    {
        nameof(TemplateModule), nameof(TemplateBlock), nameof(TemplateOption), nameof(TemplateView), nameof(TemplateRule),
        nameof(AppPackageReport), nameof(AppWorkflow), nameof(AppWorkflowState), nameof(AppWorkflowTransition), nameof(AppConversion),
        nameof(AppEvent), nameof(AppCheck), nameof(AppPrintTemplate), nameof(AppTaskRule), nameof(AppApprovalFlow), nameof(AppLedger),
        nameof(AppIntegrationDecl), nameof(AppContribution),
    };

    /// <summary>只在套件有寫時才比的屬性：省略代表「用建立當時的系統預設」（例如區塊欄數取政策預設），現況一定有值，不算客戶改。</summary>
    public static readonly IReadOnlySet<string> DeclaredOnly = new HashSet<string> { "columns" };

    private static IReadOnlyDictionary<string, string> Reasons(params (string Name, string Why)[] items) =>
        items.ToDictionary(x => x.Name, x => x.Why);

    private static IReadOnlyDictionary<string, string> Plan(params string[] names) =>
        names.ToDictionary(x => x, _ => "整份依新版宣告同步，不逐項比對（s4p4 K-06）");

    /// <summary>
    /// 新增的履約欄位 <paramref name="field"/>（<c>模組.欄位</c>）和哪些履約欄位加總同一批單據（ac2r 設計 §18）：
    /// 目標在同一個模組、有一條來源的（來源模組、追溯欄位）相同。看得到其中一個就推得回另一個，所以欄位例外要一起繼承。
    /// </summary>
    public static IEnumerable<string> SameSourceTotals(AppPackageData n, string field)
    {
        var totals = (n.TraceTotals ?? []).Concat(n.Integrations.SelectMany(i => i.TraceTotals ?? [])).ToList();
        var sources = totals.Where(t => t.Target == field).Select(t => (t.Module, t.Trace)).ToHashSet();
        return totals.Where(t => t.Target != field && ModuleOf(t.Target) == ModuleOf(field) && sources.Contains((t.Module, t.Trace)))
            .Select(t => t.Target).Distinct(StringComparer.Ordinal);
    }

    /// <summary>
    /// upgradeTogether 宣告的識別對到哪個項目（ac2r R-03）：帶群組的項目在宣告裡寫套件的群組代號（<c>fieldAccess:order.memo:viewer</c>），
    /// 項目 id 帶的是 <paramref name="groupOf"/> 對到的群組 id。直接寫編號、群組沒有對應、項目不存在都回 null，由呼叫端說明，不默默略過。
    /// </summary>
    public static string? ResolveDeclared(string id, IReadOnlyDictionary<string, UpgradeItem> items, Func<string, long?> groupOf)
    {
        if (items.TryGetValue(id, out var item)) return item.GroupId is null ? id : null;
        return id.LastIndexOf(':') is var at and > 0 && groupOf(id[(at + 1)..]) is { } group
            && items.TryGetValue($"{id[..at]}:{group}", out var grouped) && grouped.GroupId == group ? grouped.Id : null;
    }

    /// <param name="moduleKind">模組代號 → 種類；主檔的模組權限是範圍，一般模組是七軸（兩者都照同樣規則合併）。</param>
    /// <param name="fallbacksFor">語系 → 它的退回鏈，組狀態機項目的多語標題用；只比對、不顯示標題的呼叫端可省略。</param>
    public static Dictionary<string, UpgradeItem> Extract(AppPackageData p, Func<string, long?> groupOf, Func<string, bool> bound,
        Func<string, IReadOnlyList<string>>? fallbacksFor = null)
    {
        var items = new Dictionary<string, UpgradeItem>(StringComparer.Ordinal);
        void Add(UpgradeItem item) => items[item.Id] = item;

        Add(new UpgradeItem("app", "app", null, p.Manifest.Name, Merge(
            I18n("name", p.Manifest.Name), Single("icon", p.Manifest.Icon))));

        // 跨記錄檢查用到的欄位，建檢查時系統自動開「可篩選」（CheckIndexer）：分組、彙總、上限欄位沒有可排序的索引就開，where 的一定開
        var indexed = new HashSet<string>(StringComparer.Ordinal);
        var filtered = new HashSet<string>(StringComparer.Ordinal);
        foreach (var check in p.Checks.Concat(p.Integrations.SelectMany(i => i.Checks)))
        {
            indexed.UnionWith(check.GroupBy);
            if (check.Field is { } cf) indexed.Add(cf);
            if (check.Assert.Limit.Field is { } lf && check.Assert.Limit.Via is null) indexed.Add(lf);
            if (check.Where is { } where) filtered.UnionWith(RefsOf(where));
        }

        foreach (var m in p.Modules)
        {
            var moduleId = $"module:{m.Code}";
            // 標題欄位與標題樣板裡的 {代號}、資料範圍依據的欄位：新版改成引用新欄位時，模組項目依賴那個欄位（審查 M2）
            Add(new UpgradeItem(moduleId, "modules", m.Code, m.Name, Generic(m))
                { Refs = RefsOf(m.TitleField, m.TitleTemplate, m.Subject?.Person, m.Subject?.Department) });
            AddBlocks(m.Code, m.Blocks, moduleId);
            if (m.Rules.Count > 0)
                Add(new UpgradeItem($"rules:{m.Code}", "rules", m.Code, m.Name, Single("rules", m.Rules.Select(r => r with { Message = SaveRulesHandler.StoredMessage(r.Kind, r.Message) }).ToList())) { Parent = moduleId, Refs = RefsOf(m.Rules) });
            foreach (var v in m.Views.GroupBy(v => v.Name.Resolve(I18nText.FallbackLocale)).Select(g => g.First()))
            {
                var name = v.Name.Resolve(I18nText.FallbackLocale);
                var props = Generic(v);
                props.Remove($"name|{I18nText.FallbackLocale}");
                Add(new UpgradeItem($"view:{m.Code}:{name}", "views", m.Code, v.Name, props) { Parent = moduleId, Refs = RefsOf(v) });
            }
            AddPermissions(m.Code, moduleId, m.Permissions);
        }

        foreach (var g in p.FieldAccess.Select(a => (a, Group: groupOf(a.Group))).Where(x => x.Group is not null)
                     .GroupBy(x => (x.a.Field, x.Group!.Value)))
        {
            // 多個套件群組對到同一個客戶群組：取最嚴，隱藏優先於唯讀（同 AppOpener.RecordGrantsAsync）
            var access = g.Any(x => x.a.Access == FieldAccess.Hidden) ? FieldAccess.Hidden : FieldAccess.ReadOnly;
            Add(FieldAccessItem(g.Key.Field, g.Key.Value, access));
        }
        foreach (var s in p.OptionScopes)
        {
            var groups = GroupSet(s.Groups, groupOf);
            var module = ModuleOf(s.Option);
            Add(new UpgradeItem($"optionScope:{s.Option}", "optionScopes", module, null, Single("groups", groups))
                { IsPermission = true, Owner = $"option:{s.Option}" });
        }

        foreach (var r in p.Reports)
        {
            var props = Generic(r with { ShareWith = [] });
            props["shareWith"] = Normalize(JsonSerializer.SerializeToNode(GroupSet(r.ShareWith, groupOf)));
            Add(new UpgradeItem($"report:{r.Code}", "reports", r.Definition.MainModule, r.Name, props)
                { Refs = RefsOf(r.Definition) });
        }

        // 狀態機項目的顯示名稱（走查 W1）：「模組：狀態」「模組：甲 → 乙」，逐語系組字；找不到的模組或選項用代碼
        var moduleNames = p.Modules.ToDictionary(m => m.Code, m => m.Name, StringComparer.Ordinal);
        var optionNames = p.Modules.SelectMany(m => m.Blocks.SelectMany(b => b.Fields).SelectMany(f => f.Options)
                .Select(o => (Key: $"{m.Code}.{o.Code}", o.Label)))
            .GroupBy(x => x.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Label, StringComparer.Ordinal);
        I18nText FlowLabel(string module, params string[] options) => UpgradeLabels.Compose(
            options.Select(o => new UpgradeLabels.Part(optionNames.GetValueOrDefault($"{module}.{o}"), o))
                .Prepend(new UpgradeLabels.Part(moduleNames.GetValueOrDefault(module), module)).ToList(),
            (t, l) => UpgradeLabels.Colon(t[0], string.Join(" → ", t.Skip(1)), l), fallbacksFor: fallbacksFor);
        foreach (var w in p.Workflows)
        {
            var workflowId = $"workflow:{w.Module}";
            // 初始狀態要已在狀態機裡（SaveWorkflow 驗證）：限定名讓它依賴得到新狀態（T43 第 6 點）
            Add(new UpgradeItem(workflowId, "workflows", w.Module, moduleNames.GetValueOrDefault(w.Module), Generic(w))
                { Parent = $"module:{w.Module}", Refs = RefsOf(w.Module, w.StatusField, w.Initial, $"{w.Module}.{w.Initial}") });
            // 重開轉移因群組全略過而不建時，開啟會拿掉鎖定下游旗標（同 AppFlowInstaller），這裡照同一規則
            var code = w.States.Select((s, i) => (s.Option, Id: (long)i)).ToDictionary(x => x.Option, x => x.Id);
            var kept = w.Transitions.Where(t => t.Groups.Count == 0 || GroupSet(t.Groups, groupOf).Count > 0)
                .Where(t => code.ContainsKey(t.From) && code.ContainsKey(t.To)).Select(t => (code[t.From], code[t.To])).ToList();
            var dropped = WorkflowService.StateLockRules.Invalid(
                w.States.Select(s => new WorkflowService.StateLockRules.StateShape(code[s.Option], s.ReadOnly, s.Cancelled == true, s.LocksDownstream == true)).ToList(),
                kept, false).ToHashSet();
            // 進出變更狀態的轉移略過時，開啟會拿掉變更旗標（同 AppFlowInstaller，同一份 AmendingWithoutPath）
            var keptTransitions = w.Transitions.Where(t => t.Groups.Count == 0 || GroupSet(t.Groups, groupOf).Count > 0)
                .Where(t => code.ContainsKey(t.From) && code.ContainsKey(t.To))
                .Select(t => new WorkflowTransition(code[t.From], code[t.To], [], null, t.Auto is null ? null : AppPackageValidator.AutoPlaceholder)).ToList();
            var amendingDropped = WorkflowService.WorkflowSaveValidator.AmendingWithoutPath(
                w.States.Select(s => new WorkflowState(code[s.Option], s.ReadOnly, s.Editable ?? false, s.Cancelled ?? false, s.LocksDownstream ?? false,
                    s.AmendingFlagOf().Flag)).ToList(),
                keptTransitions, code.GetValueOrDefault(w.Initial, -1));
            // editable、cancelled 只有 true 有意義（匯出把 false 寫成省略）
            foreach (var s in w.States)
            {
                var props = Generic(s with { Editable = s.Editable == true ? true : null, Cancelled = s.Cancelled == true ? true : null,
                    LocksDownstream = s.LocksDownstream == true && !dropped.Contains(code[s.Option]) ? true : null,
                    Amending = amendingDropped.Contains(code[s.Option]) ? null : AppWorkflowState.AmendingJson(s.AmendingFlagOf().Flag), EditGroups = null });
                // 可修改的群組（gr1 §5.6）換成客戶群組 id 比對（同轉移的 groups）；全部沒對應是空清單（只有系統管理員能改），和開啟的結果一致。
                // 正規化會把空陣列當成沒寫（不限），所以空清單另記成 "none"，兩者才分得開
                if (s.EditGroupIdsOf(groupOf) is { } editGroups)
                    props["editGroups"] = editGroups.Count == 0 ? JsonValue.Create(EditGroupsNone) : Normalize(JsonSerializer.SerializeToNode(editGroups.Order().ToList()));
                Add(new UpgradeItem($"state:{w.Module}.{s.Option}", "workflows", w.Module, FlowLabel(w.Module, s.Option), props)
                    { Parent = workflowId, Refs = RefsOf(w.Module, s.Option) });
            }
            foreach (var t in w.Transitions)
            {
                // 群組全部略過的轉移，開啟時不會建立（同 AppFlowInstaller），所以也不列
                var transitionGroups = GroupSet(t.Groups, groupOf);
                if (t.Groups.Count > 0 && transitionGroups.Count == 0) continue;
                // 不需簽核等於沒有 approval；noMatch 只有 direct 有意義，block 是預設
                var approval = t.Approval is { Required: true } a ? new AppTransitionApproval(true, a.NoMatch == "direct" ? "direct" : null) : null;
                var props = Generic(t with { Groups = [], Approval = approval });
                props["groups"] = Normalize(JsonSerializer.SerializeToNode(transitionGroups));
                Add(new UpgradeItem($"transition:{w.Module}:{t.From}>{t.To}", "workflows", w.Module, FlowLabel(w.Module, t.From, t.To), props)
                    // 自動轉移的明細模組、條件與比較欄位也是依賴（審查 5）：新版新增的欄位要一起勾，否則解析不到
                    { Parent = workflowId, Refs = RefsOf(w.Module, t.From, t.To, $"{w.Module}.{t.From}", $"{w.Module}.{t.To}", t.Auto?.Lines, t.Auto?.Field, t.Auto?.CompareTo?.Field) });
            }
        }

        // 可轉狀態、事件的觸發狀態要已在狀態機裡：記成限定名，依賴得到狀態項目（T43 第 6 點）
        foreach (var c in p.Conversions)
        {
            // 明細條件的選項也是依賴（<條件欄位所屬模組>.<選項代號>），新版新增的選項要先建才能被轉換引用
            var whereOptions = (c.Lines?.AnyOf ?? []).Prepend(c.Lines?.Where).OfType<AppConversionWhere>()   // s3c K-11：anyOf 同 where
                .Where(w => w.Field is { } wf && wf.LastIndexOf('.') > 0).SelectMany(w => w.In.Select(code => $"{w.Field[..w.Field.LastIndexOf('.')]}.{code}"));
            Add(Coded("conversions", "conversion", c.Code, c.Source, c.Name, WithoutTolerance(c),
                c.SourceStates.Select(x => $"{c.Source}.{x}").Concat(whereOptions)));
        }
        // amend 的通知群組（s2f §6.3）同轉移群組換成客戶群組 id 再比；整合裡的事件現況存的是宣告原文（群組代號），三邊本來一致，不換
        AppEvent WithNotifyGroups(AppEvent e) => e.Amend is { Notify: { } n } amend
            ? e with { Amend = amend with { Notify = new AppAmendNotify(GroupSet(n.Groups, groupOf)
                .Select(id => id.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToList()) } }
            : e;
        foreach (var e in p.Events.Select(WithNotifyGroups))
            Add(Coded("events", "event", e.Code, e.Source, e.Name, e,
                (e.Trigger.From ?? []).Append(e.Trigger.To).OfType<string>().Select(x => $"{e.Source}.{x}")));
        foreach (var c in p.Checks) Add(Coded("checks", "check", c.Code, c.Module, c.Name, c));
        foreach (var t in p.PrintTemplates) Add(Coded("printTemplates", "printTemplate", t.Code, t.Module, t.Name, t, EachRefs(t.Body)));
        // 任務規則的 repeat 省略等於 once（匯出寫出 null）
        foreach (var t in p.TaskRules) Add(Coded("taskRules", "taskRule", t.Code, t.Module, t.Name, t with { Repeat = t.Repeat ?? AppTaskRule.Once }));
        foreach (var raw in p.ApprovalFlows)
        {
            // 兩邊都先轉成流程圖（格式 8 的 stages 用 §7.8，與資料庫批次轉換的結果逐一對得上），比的是 nodes、edges
            var f = Substituted(AppApprovalFlowCodec.AsGraph(raw), groupOf);
            // 簽核人拆成獨立的 approvers 屬性（Q27、T59）：nodes 是每個節點去掉簽核人後的內容，approvers 以簽核節點代號為鍵
            // 簽核節點的 onEmpty 省略等於 fallback（開啟時寫入，匯出寫出 fallback）
            var nodes = f.Nodes?.OfType<AppApprovalNode>().Select(n => n with
            {
                Approvers = null,
                OnEmpty = n.Kind == Domain.Approvals.ApprovalNodeKinds.Approval ? n.OnEmpty ?? Domain.Approvals.ApprovalOnEmpty.Fallback : n.OnEmpty
            }).ToList();
            var props = Generic(f with { FallbackApprovers = null, Nodes = nodes });
            var approvers = new JsonObject();
            foreach (var n in (f.Nodes ?? []).Where(n => n?.Approvers is not null))
                approvers[n.Id] = JsonSerializer.SerializeToNode(n.Approvers, TemplateJson.Options);
            if (f.FallbackApprovers is { } fb) approvers["$fallback"] = JsonSerializer.SerializeToNode(fb, TemplateJson.Options);
            if (Normalize(approvers) is { } a) props["approvers"] = a;
            // 目標與退回狀態要已在狀態機裡：限定名讓它依賴得到新狀態（T43 第 3 點）
            var refs = RefsOf(f);
            // 通知範本的 {f:限定欄位名} 不是一般的 {代號} 佔位符：另外記進依賴，新欄位被範本引用時才連得上
            refs.UnionWith(AppApprovalFlowCodec.ReferencedFields(f));
            refs.Add($"{f.Module}.{f.To}");
            if (f.RejectTo is { } rt) refs.Add($"{f.Module}.{rt}");
            // 關卡與備援的群組代號換成客戶群組 id（§6.2.1 第 4 點）
            Add(new UpgradeItem($"approvalFlow:{f.Code}", "approvalFlows", f.Module, f.Name, props.ToDictionary(x => x.Key, x => Normalize(MapGroups(x.Value, groupOf))))
                { Refs = refs });
        }
        foreach (var l in p.Ledgers)
            Add(new UpgradeItem($"ledger:{l.Module}", "ledgers", l.Module, null, Generic(l)) { Parent = $"module:{l.Module}", Refs = RefsOf(l) });
        foreach (var i in p.Integrations)
            Add(new UpgradeItem($"integration:{i.Code}", "integrations", null, i.Name,
                    WithEmptyNotify(i, Generic(i with { Conversions = i.Conversions?.Select(WithoutTolerance).ToList() }))) { Refs = RefsOf(i) });

        // 期間鎖定組（格式 25，s3b1 審查必修 2）：鎖定組、成員、授權各成一項，升級預覽才列得出新增的鎖定組、成員與授權。
        // 既有鎖定組與成員的內容不覆蓋（s3b 設計 §4.8），預覽端只列新增；授權是權限類，新鎖定組的算附帶權限、既有鎖定組上的只列出（Q5）。
        // 成員的模組不放 Module：新模組上的成員才依賴得到那個模組（References 對同模組的模組項目不算依賴）
        foreach (var pl in p.PeriodLocks ?? [])
        {
            var lockId = $"periodLock:{pl.Code}";
            Add(new UpgradeItem(lockId, "periodLocks", null, pl.Name,
                Merge(I18n("name", pl.Name), Single("allowOpenRecords", pl.AllowOpenRecords))));
            foreach (var m in pl.Members)
                Add(new UpgradeItem($"periodLockMember:{pl.Code}:{m.Module}", "periodLockMembers", null,
                        UpgradeLabels.Compose([new(pl.Name, pl.Code), new(moduleNames.GetValueOrDefault(m.Module), m.Module)],
                            (t, l) => UpgradeLabels.Colon(t[0], t[1], l), fallbacksFor: fallbacksFor),
                        Merge(Single("dateField", m.DateField), Single("openStates", m.OpenStates.Order(StringComparer.Ordinal).ToList())))
                    { Parent = lockId, Refs = RefsOf(m.Module, $"{m.Module}.{m.DateField}", m.OpenStates.Select(s => $"{m.Module}.{s}").ToList()) });
            // 多個套件群組對到同一個客戶群組：可鎖定、可解鎖取聯集（同 AppPeriodLockInstaller 逐代號補上的結果）
            foreach (var g in pl.LockGroups.Concat(pl.UnlockGroups).Select(c => (Code: c, Id: groupOf(c))).Where(x => x.Id is not null).GroupBy(x => x.Id!.Value))
            {
                var codes = g.Select(x => x.Code).ToHashSet(StringComparer.Ordinal);
                Add(new UpgradeItem($"periodLockGrant:{pl.Code}:{g.Key}", "periodLockGrants", null, pl.Name,
                        Merge(Single("canLock", pl.LockGroups.Any(codes.Contains)), Single("canUnlock", pl.UnlockGroups.Any(codes.Contains))))
                    { IsPermission = true, Owner = lockId, GroupId = g.Key });
            }
        }

        foreach (var c in p.Contributions)
        {
            var symbol = $"{c.Master}/{c.Module}";
            var contributionId = $"contribution:{symbol}";
            var contributionProps = Generic(c);
            // 只授予權限、沒有欄位的貢獻：區塊只是佔位（匯出時寫 main 與應用程式名稱），不比
            if (c.Fields.Count == 0) contributionProps.Remove("block");
            Add(new UpgradeItem(contributionId, "contributions", symbol, c.Block.Name, contributionProps));
            AddBlocks(symbol, [new TemplateBlock(c.Block.Code, c.Block.Name, false, c.Fields)], contributionId, contribution: true);
            AddPermissions(symbol, contributionId, c.Permissions);
            var ownFields = c.Fields.Select(f => $"{symbol}.{f.Code}").ToHashSet(StringComparer.Ordinal);
            foreach (var g in c.FieldAccess.Select(a => (a, Group: groupOf(a.Group))).Where(x => x.Group is not null)
                         .GroupBy(x => (x.a.Field, x.Group!.Value)))
            {
                var item = FieldAccessItem(g.Key.Field, g.Key.Value, g.Any(x => x.a.Access == FieldAccess.Hidden) ? FieldAccess.Hidden : FieldAccess.ReadOnly);
                // 基本欄位的收緊歸屬這筆貢獻（現況沒有本貢獻的欄位物件可掛）
                Add(ownFields.Contains(g.Key.Field) ? item : item with { Owner = contributionId, BaseFieldRestriction = true });
            }
        }
        return items;

        void AddBlocks(string module, List<TemplateBlock> blocks, string moduleId, bool contribution = false)
        {
            foreach (var b in blocks)
            {
                var blockName = $"{module}.{b.Code}";
                var blockId = $"block:{blockName}";
                // 貢獻的區塊本身就是貢獻項目（名稱在貢獻上比），不另列
                if (!contribution && bound(blockName)) Add(new UpgradeItem(blockId, "blocks", module, b.Label, Generic(b)) { Parent = moduleId });
                foreach (var f in b.Fields)
                {
                    var fieldName = $"{module}.{f.Code}";
                    if (!bound(fieldName)) continue;
                    var fieldId = $"field:{fieldName}";
                    var props = Merge(I18n("label", f.Label), Single("type", f.Type), Single("active", f.Active ?? true), ConfigProps(f.Config, f.Type));
                    if (filtered.Contains(fieldName) || (indexed.Contains(fieldName) && !props.ContainsKey("config.isSortable")))
                        props["config.isFilterable"] = JsonValue.Create(true);
                    Add(new UpgradeItem(fieldId, "fields", module, f.Label, props)
                        { Parent = contribution ? moduleId : blockId, Refs = RefsOf(f.Config) });
                    foreach (var o in f.Options.Where(o => bound($"{module}.{o.Code}")))
                        Add(new UpgradeItem($"option:{module}.{o.Code}", "options", module, o.Label, Generic(o)) { Parent = fieldId });
                }
            }
        }

        void AddPermissions(string module, string ownerId, List<TemplatePermission> permissions)
        {
            foreach (var g in permissions.Select(x => (x, Group: groupOf(x.Group))).Where(x => x.Group is not null).GroupBy(x => x.Group!.Value))
            {
                // 同一個客戶群組：動作取聯集、範圍取最寬（同 MasterGrants.GrantAsync）
                var privileges = g.Select(x => x.x.Privileges).Aggregate((a, b) => new PrivilegesDto(
                    a.Read || b.Read, a.Add || b.Add, a.Edit || b.Edit, a.Delete || b.Delete,
                    a.PrintExport || b.PrintExport, a.Pricing || b.Pricing, a.Approve || b.Approve));
                var scope = DataScopeOrder.Widest(g.Select(x => x.x.Scope ?? DataScope.All), DataScope.All);
                Add(new UpgradeItem($"permission:{module}:{g.Key}", "permissions", module, null,
                    Merge(Single("privileges", privileges), Single("scope", scope)))
                {
                    IsPermission = true, Owner = ownerId, GroupId = g.Key,
                    // 主檔的授權逐動作記範圍，不是動作聯集配一個最寬的範圍：用寫入的同一份合併算
                    ActionScopes = !ownerId.StartsWith("contribution:", StringComparison.Ordinal) ? null
                        : MasterGrants.Merge([], GrantSource.App, null, 0, g.Select(x => (g.Key, x.x.Privileges, x.x.Scope ?? DataScope.All)))
                            .ToDictionary(a => JsonNamingPolicy.CamelCase.ConvertName(a.Action.ToString()), a => Single("scope", a.Scope)["scope"]!.ToString(), StringComparer.Ordinal)
                });
            }
        }

        static UpgradeItem FieldAccessItem(string field, long group, FieldAccess access) =>
            new($"fieldAccess:{field}:{group}", "fieldAccess", ModuleOf(field), null, Single("access", access))
                { IsPermission = true, Owner = $"field:{field}", GroupId = group };
    }

    /// <summary>
    /// 允許超轉比例屬於客戶（超轉容許設計 D-08、TD-02）：三方比對前把基準、新版、現況的比例都清掉。
    /// 套用端一定要把現值補回去（<see cref="AppFlowUpgrader"/>、整合調和器），否則勾了別的明細修改會把比例洗成 0。
    /// </summary>
    private static AppConversion WithoutTolerance(AppConversion c) =>
        c?.Lines is { } l ? c with { Lines = l with { TolerancePercent = null } } : c!;

    private static UpgradeItem Coded(string section, string prefix, string code, string module, I18nText? name, object value, IEnumerable<string>? extra = null)
    {
        var refs = RefsOf(value);
        refs.UnionWith(extra ?? []);
        return new($"{prefix}:{code}", section, module, name, Generic(value)) { Refs = refs };
    }

    private static readonly System.Text.RegularExpressions.Regex Each = new(@"\{\{#each\s+([A-Za-z0-9_./-]+)\s*\}\}(.*?)\{\{/each\}\}",
        System.Text.RegularExpressions.RegexOptions.Singleline);
    private static readonly System.Text.RegularExpressions.Regex Slot = new(@"\{\{\s*([A-Za-z0-9_]+)\s*\}\}");

    /// <summary>列印範本的 {{#each 明細模組}}：依賴明細模組，迴圈裡的 {{欄位}} 以明細模組為限定名（T43 第 4 點）。</summary>
    private static IEnumerable<string> EachRefs(string body)
    {
        foreach (System.Text.RegularExpressions.Match m in Each.Matches(body ?? ""))
        {
            var detail = m.Groups[1].Value;
            yield return detail;
            foreach (System.Text.RegularExpressions.Match slot in Slot.Matches(m.Groups[2].Value)) yield return $"{detail}.{slot.Groups[1].Value}";
        }
    }

    /// <summary>依賴自己所在模組的種類（T43 第 1 點）：新模組上的這些項目不隨模組一起列，取消勾模組時要連帶取消。</summary>
    public static readonly IReadOnlySet<string> OwnModuleSections = new HashSet<string>
        { "reports", "conversions", "events", "checks", "printTemplates", "taskRules", "approvalFlows" };

    private static string ModuleOf(string qualified) => qualified[..Math.Max(0, qualified.LastIndexOf('.'))];

    /// <summary>狀態的可修改群組是空清單（只有系統管理員能改）時的比對值。</summary>
    public const string EditGroupsNone = "none";

    private static List<long> GroupSet(IEnumerable<string> codes, Func<string, long?> groupOf) =>
        codes.Select(groupOf).Where(g => g is not null).Select(g => g!.Value).Distinct().Order().ToList();

    /// <summary>
    /// 開啟時略過的群組由備援頂替（§6.2.1 第 4 點、T42）：照開啟的同一份規則（<see cref="AppApprovalFlowCodec.ToInput"/>）先換，
    /// 基準與新版才和現況一致——簽核節點有略過的群組時「找不到人就略過」改成交給備援，備援群組有略過的整份改用政策預設，
    /// 通知收件人略過的群組拿掉（<see cref="AppApprovalFlowCodec.WithoutSkippedRecipients"/>）。現況匯出的群組都對得到，套這一步不會變。
    /// </summary>
    private static AppApprovalFlow Substituted(AppApprovalFlow graph, Func<string, long?> groupOf)
    {
        bool Skipped(IEnumerable<string>? codes) => (codes ?? []).Any(c => groupOf(c) is null);
        bool Unmatched(AppApproverSource? a) => a is not null
            && (a.Source == ApprovalSources.Group && Skipped(a.Groups)
                || a.Source is ApprovalSources.UserField or ApprovalSources.InitiatorPick && Skipped(a.CandidateGroups));
        var f = AppApprovalFlowCodec.WithoutSkippedRecipients(graph, c => groupOf(c) is not null);
        var nodes = f.Nodes?.Select(n => n is { OnEmpty: ApprovalOnEmpty.Skip } && Unmatched(n.Approvers) ? n with { OnEmpty = ApprovalOnEmpty.Fallback } : n).ToList();
        return f with { Nodes = nodes, FallbackApprovers = f.FallbackApprovers is { } fb && Skipped(fb.Groups) ? null : f.FallbackApprovers };
    }

    /// <summary>
    /// 屬性值裡引用的群組 id：只看 groups、candidateGroups、shareWith 底下的陣列（含巢狀在簽核節點裡的）。
    /// 事件的通知群組型別是代號（字串），換成 id 之後存的是數字字串（見 WithNotifyGroups），也算（#585）；群組代號不會是純數字。
    /// </summary>
    public static IEnumerable<long> GroupRefs(string name, JsonNode? node)
    {
        if (name is "groups" or "candidateGroups" or "shareWith" && node is JsonArray ids)
            return ids.Where(x => x?.GetValueKind() is JsonValueKind.Number or JsonValueKind.String)
                .Select(x => long.TryParse(x!.ToString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var id) ? id : (long?)null).OfType<long>();
        return node switch
        {
            JsonObject o => o.SelectMany(p => GroupRefs(p.Key, p.Value)),
            JsonArray a => a.SelectMany(x => GroupRefs("", x)),
            _ => []
        };
    }

    /// <summary>簽核流程裡 groups、candidateGroups 的代號換成客戶群組 id；對不上的拿掉。</summary>
    private static JsonNode? MapGroups(JsonNode? node, Func<string, long?> groupOf)
    {
        switch (node)
        {
            case JsonObject o:
                var result = new JsonObject();
                foreach (var (k, v) in o)
                    result[k] = k is "groups" or "candidateGroups" && v is JsonArray a
                        ? Normalize(JsonSerializer.SerializeToNode(GroupSet(a.Select(x => x?.GetValue<string>() ?? ""), groupOf)))
                        : MapGroups(v, groupOf);
                // 群組全部略過的群組來源等於沒有（開啟時不寫，匯出也不帶）
                return result["source"]?.ToString() == "group" && Normalize(result["groups"]) is null ? null : result;
            case JsonArray arr:
                return new JsonArray(arr.Select(x => MapGroups(x, groupOf)).ToArray());
            default:
                return node?.DeepClone();
        }
    }

    /// <summary>
    /// FieldConfig 裡不可為 null、預設 false 的旗標：匯出會寫出 false、原文多半省略，所以這幾個的 false 當成缺漏。
    /// 其他鍵的 false 照比（例如布林欄位的 defaultValue）；fullWidth 是 bool?，另外解析成有效值再比（審查 M1）。
    /// </summary>
    public static readonly IReadOnlySet<string> FalseIsDefault = new HashSet<string>(StringComparer.Ordinal)
        { "required", "readOnly", "defaultToday", "showInList", "isFilterable", "isSortable", "editableAfterBooking" };

    /// <summary>
    /// 欄位設定的每個鍵是一個屬性（§6.2「config 的每個鍵」），值正規化；缺漏與 null、空陣列視為相同。
    /// 去掉預設值：<see cref="FalseIsDefault"/> 的 false；fullWidth 省略時依型別（多行文字預設佔滿，同前端 form-layout），
    /// 有效值等於型別預設就當缺漏，所以多行文字改成不佔滿、單行文字改成佔滿都會比出來。
    /// </summary>
    private static Dictionary<string, JsonNode?> ConfigProps(JsonElement config, FieldType type)
    {
        var result = new Dictionary<string, JsonNode?>();
        if (config.ValueKind != JsonValueKind.Object) return result;
        foreach (var p in config.EnumerateObject())
            if (!(p.Value.ValueKind == JsonValueKind.False && FalseIsDefault.Contains(p.Name)) && p.Name != "fullWidth"
                && Normalize(JsonNode.Parse(p.Value.GetRawText())) is { } v) result[$"config.{p.Name}"] = v;
        var typeDefault = type == FieldType.Textarea;
        var fullWidth = config.TryGetProperty("fullWidth", out var fw) && fw.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? fw.GetBoolean() : typeDefault;
        if (fullWidth != typeDefault) result["config.fullWidth"] = JsonValue.Create(fullWidth);
        // 彙總的結果型別與小數位由來源欄位推導，存檔時系統補上（來源欄位本身的設定照比）
        if (type == FieldType.Rollup) { result.Remove("config.resultType"); result.Remove("config.scale"); }
        // 明細關聯（relation: detail）一定必填、刪單頭連帶刪除，存檔時系統補上；原文多半不寫，這兩個值不算差異
        if (IsDetail(result.GetValueOrDefault("config.relation")))
        {
            if (result.GetValueOrDefault("config.required")?.ToString() == "true") result.Remove("config.required");
            if (result.GetValueOrDefault("config.onDelete")?.ToString() == "cascade") result.Remove("config.onDelete");
        }
        return result;
    }

    /// <summary>record 的公開屬性逐一成為比對屬性（扣掉 <see cref="NotCompared"/>）；多語屬性每個語系一個屬性。</summary>
    /// <summary>
    /// 欄位設定的 relation 是明細關聯（照列舉解析，不分大小寫，同反序列化；審查 T6 建議 8）。
    /// 升級比對略過隱含的必填與連帶刪除、升級加欄位時「有記錄改成非必填」都用這一個判斷。
    /// </summary>
    public static bool IsDetail(JsonNode? relation) =>
        relation is JsonValue v && v.TryGetValue<string>(out var text)
        && ReferenceRelationConverter.TryParse(text, out var parsed) && parsed == ReferenceRelation.Detail;

    internal static Dictionary<string, JsonNode?> Generic(object value)
    {
        var skip = NotCompared.GetValueOrDefault(value.GetType().Name) ?? new Dictionary<string, string>();
        var result = new Dictionary<string, JsonNode?>();
        foreach (var prop in ComparedProperties(value.GetType()).Where(p => !skip.ContainsKey(p.Name)))
        {
            var name = JsonNamingPolicy.CamelCase.ConvertName(prop.Name);
            var v = prop.GetValue(value);
            if (v is I18nText text) foreach (var (k, x) in I18n(name, text)) result[k] = x;
            else if (Normalize(JsonSerializer.SerializeToNode(v, prop.PropertyType, TemplateJson.Options)) is { } node) result[name] = node;
        }
        return result;
    }

    /// <summary>
    /// 整合事件宣告了通知、但沒有群組，和沒有宣告是兩回事（#586）：<see cref="Normalize"/> 會把兩者變成一樣，這裡補回來，
    /// 新版只拿掉（或只加上）空的通知宣告時才列得出來、套得下去。三邊存的都是宣告原文，不會因為現況被清空而多出差異。
    /// </summary>
    private static Dictionary<string, JsonNode?> WithEmptyNotify(AppIntegrationDecl integration, Dictionary<string, JsonNode?> props)
    {
        if (props.GetValueOrDefault("events") is JsonArray events)
            for (var k = 0; k < integration.Events.Count; k++)
                if (integration.Events[k].Amend?.Notify is { Groups.Count: 0 } && events[k]?["amend"] is JsonObject amend) amend["notify"] = new JsonObject();
        return props;
    }

    /// <summary>覆蓋率測試也用這一份：record 的公開實例屬性（不含編譯器產生的 EqualityContract）。</summary>
    public static IEnumerable<PropertyInfo> ComparedProperties(Type type) =>
        type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.Name != "EqualityContract" && p.GetIndexParameters().Length == 0)
            .GroupBy(p => p.Name).Select(g => g.First());

    private static Dictionary<string, JsonNode?> I18n(string name, I18nText? text)
    {
        var result = new Dictionary<string, JsonNode?>();
        if (text is null) return result;
        foreach (var (locale, value) in text.Values.Where(v => !string.IsNullOrEmpty(v.Value))) result[$"{name}|{locale}"] = JsonValue.Create(value);
        return result;
    }

    private static Dictionary<string, JsonNode?> Single(string name, object? value)
    {
        var node = value is null ? null : Normalize(JsonSerializer.SerializeToNode(value, value.GetType(), TemplateJson.Options));
        return node is null ? [] : new Dictionary<string, JsonNode?> { [name] = node };
    }

    private static Dictionary<string, JsonNode?> Merge(params Dictionary<string, JsonNode?>[] parts)
    {
        var result = new Dictionary<string, JsonNode?>();
        foreach (var part in parts) foreach (var (k, v) in part) result[k] = v;
        return result;
    }

    /// <summary>null、缺漏、空陣列、空物件視為相同（一律變 null）；物件的鍵排序，比較時不受寫法順序影響。</summary>
    public static JsonNode? Normalize(JsonNode? node)
    {
        switch (node)
        {
            case null: return null;
            case JsonObject o:
                var result = new JsonObject();
                foreach (var (k, v) in o.OrderBy(x => x.Key, StringComparer.Ordinal))
                    if (Normalize(v) is { } n) result[k] = n;
                return result.Count == 0 ? null : result;
            case JsonArray a:
                if (a.Count == 0) return null;
                return new JsonArray(a.Select(x => Normalize(x) ?? JsonValue.Create((string?)null)).ToArray());
            case JsonValue v when v.GetValueKind() == JsonValueKind.Null: return null;
            default: return node.DeepClone();
        }
    }

    public static bool Same(JsonNode? a, JsonNode? b) => JsonNode.DeepEquals(a, b);

    /// <summary>相依（§6.5）：item 的內容有沒有引用 target。限定名（m.x）或同模組裡的裸代號都算。</summary>
    /// <summary>
    /// 事件與報表的原子套用（fl1 審查 P1-05）：新舊兩版都有、這次都列出來的事件，若改了寫進某個欄位的方式（set 的 to 相同、內容不同或增減），
    /// 讀那個欄位、這次也列出來的報表與它互為相依——只套新事件留舊報表（或反過來）會讓報表照舊語意加總新語意的資料。
    /// 只看定義結構，不認任何模組或報表代號。回傳 項目 Id → 要一起套的項目 Id。
    /// 報表現況匯出不了（<paramref name="installedReports"/> 有這個代號、現況 <paramref name="c"/> 沒有，預覽列為無法比對）時保守視為相依（審查 N4，fail closed）：
    /// 引用以新版與基準版 <paramref name="baseline"/> 判斷；那份報表不能套，相依的事件跟著不能單獨套。
    /// </summary>
    public static Dictionary<string, List<string>> CoupledWriters(
        IReadOnlyDictionary<string, UpgradeItem> n, IReadOnlyDictionary<string, UpgradeItem> c, IReadOnlySet<string> listed,
        IReadOnlyDictionary<string, UpgradeItem>? baseline = null, IReadOnlySet<string>? installedReports = null)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        bool Both(string id) => listed.Contains(id) && n.ContainsKey(id) && c.ContainsKey(id);
        bool Unexportable(UpgradeItem r) => !c.ContainsKey(r.Id) && installedReports?.Contains(r.Id[(r.Id.IndexOf(':') + 1)..]) == true;
        var reports = n.Values.Where(i => i.Section == "reports" && listed.Contains(i.Id) && (c.ContainsKey(i.Id) || Unexportable(i))).ToList();
        foreach (var e in n.Values.Where(i => i.Section == "events" && Both(i.Id)))
        {
            var (now, before) = (WritesOf(e), WritesOf(c[e.Id]));
            var changed = now.Keys.Union(before.Keys).Where(k => now.GetValueOrDefault(k) != before.GetValueOrDefault(k)).ToHashSet();
            if (changed.Count == 0) continue;
            foreach (var r in reports.Where(r => r.Refs.Overlaps(changed) || c.GetValueOrDefault(r.Id)?.Refs.Overlaps(changed) == true
                         || Unexportable(r) && baseline?.GetValueOrDefault(r.Id)?.Refs.Overlaps(changed) != false))
            {
                (result.TryGetValue(e.Id, out var a) ? a : result[e.Id] = []).Add(r.Id);
                (result.TryGetValue(r.Id, out var b) ? b : result[r.Id] = []).Add(e.Id);
            }
        }
        return result;
    }

    /// <summary>事件各 set 項寫進的欄位（限定名）→ 該項定義原文；同一欄位多處寫入時串起來比。</summary>
    private static Dictionary<string, string> WritesOf(UpgradeItem e)
    {
        var writes = new Dictionary<string, string>(StringComparer.Ordinal);
        void Walk(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject o:
                    if (o["set"] is JsonArray set)
                        foreach (var entry in set.OfType<JsonObject>())
                            if (entry["to"] is JsonValue v && v.TryGetValue<string>(out var to) && to.Contains('.'))
                                writes[to] = writes.TryGetValue(to, out var prior) ? prior + "|" + entry.ToJsonString() : entry.ToJsonString();
                    foreach (var (_, child) in o) Walk(child);
                    break;
                case JsonArray a:
                    foreach (var child in a) Walk(child);
                    break;
            }
        }
        foreach (var (_, value) in e.Props) Walk(value);
        return writes;
    }

    public static bool References(UpgradeItem item, UpgradeItem target)
    {
        var colon = target.Id.IndexOf(':');
        var name = target.Id[(colon + 1)..];
        if (target.Section is "modules") return item.Refs.Contains(target.Module!) && (item.Module != target.Module || OwnModuleSections.Contains(item.Section));
        if (target.Section is not ("fields" or "options" or "blocks")) return item.Refs.Contains(name);
        var code = name[(name.LastIndexOf('.') + 1)..];
        return item.Refs.Contains(name) || (item.Module == target.Module && item.Refs.Contains(code));
    }

    private static readonly string[] RefPrefixes = ["field:", "block:", "opt_"];

    /// <summary>標題樣板、編號格式、訊息這類非公式文字的 {代號}；公式另走 <see cref="FormulaReferences"/>。</summary>
    private static readonly System.Text.RegularExpressions.Regex Placeholder = new(@"\{\s*([A-Za-z0-9_./-]+)\s*\}");

    /// <summary>值是公式運算式的屬性：欄位設定的 formula、事件的 expr（文字常值裡的大括號不算引用）。</summary>
    private static readonly HashSet<string> FormulaKeys = new(StringComparer.Ordinal) { "formula", "expr" };

    /// <summary>內容裡出現的所有字串（含物件鍵值）與字串裡的 {代號}，給相依判斷比對新項目的代號用。</summary>
    private static HashSet<string> RefsOf(params object?[] values)
    {
        var refs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var v in values) Collect(v is JsonElement e ? JsonNode.Parse(e.GetRawText()) : JsonSerializer.SerializeToNode(v, TemplateJson.Options), refs, null);
        return refs;

        static void Collect(JsonNode? node, HashSet<string> refs, string? key)
        {
            switch (node)
            {
                case JsonObject o:
                    // { source／module／mainModule: m, field: f } 這類成對的寫法也記成限定名 m.f
                    var module = (o["source"] ?? o["module"] ?? o["mainModule"]) is JsonValue mv && mv.GetValueKind() == JsonValueKind.String ? mv.GetValue<string>() : null;
                    if (module is not null && o["field"] is JsonValue fv && fv.GetValueKind() == JsonValueKind.String) refs.Add($"{module}.{fv.GetValue<string>()}");
                    foreach (var (k, v) in o) Collect(v, refs, k);
                    break;
                case JsonArray a: foreach (var x in a) Collect(x, refs, key); break;
                case JsonValue v when v.GetValueKind() == JsonValueKind.String:
                    var text = v.GetValue<string>();
                    refs.Add(text);
                    // 規則 target 的 field:代號、block:代號，條件值的 opt_代號：另記去掉前綴的代號（審查 M2）
                    foreach (var prefix in RefPrefixes)
                        if (text.StartsWith(prefix, StringComparison.Ordinal) && text.Length > prefix.Length) refs.Add(text[prefix.Length..]);
                    // 公式與樣板裡的 {代號}（例如 {subtotal} * {taxRate}）：逐個記下，新欄位被公式引用時才連得上（審查 S1）；
                    // 公式略過文字常值裡的大括號（hr0 複審 r3），樣板沒有文字常值、照原本語法
                    if (key is not null && FormulaKeys.Contains(key))
                        foreach (var token in FormulaReferences.Tokens(text)) refs.Add(token.Trim());
                    else
                        foreach (System.Text.RegularExpressions.Match match in Placeholder.Matches(text)) refs.Add(match.Groups[1].Value);
                    break;
            }
        }
    }
}
