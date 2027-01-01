using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// 鐵則（設計 §14.5）：事件、檢查、分錄的核心程式不含任何業務名詞；情境只存在於測試與使用者的定義裡。
/// 詞表放在這裡，不放進被掃描的檔案。
/// </summary>
public class NoBusinessWordsTests
{
    private static readonly string[] ChineseWords =
        [
            "庫存", "工令", "傳票", "出貨", "報工", "請假", "倉庫", "訂單", "發票", "薪資", "進貨", "過帳", "借方", "貸方", "科目",
            "假別", "報支", "費用", "採購", "設計案"
        ];

    private static readonly string[] EnglishWords =
        ["stock", "inventory", "voucher", "shipment", "shipping", "payroll", "invoice", "warehouse", "salary", "debit", "credit"];

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "DynamicModules.Application"))) dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("找不到 backend");
    }

    private static IEnumerable<string> Files()
    {
        var src = Path.Combine(Root(), "src");
        var app = Path.Combine(src, "DynamicModules.Application");
        var domain = Path.Combine(src, "DynamicModules.Domain");
        foreach (var dir in new[] { "EventService", "CheckService", "LedgerService", "AllocationService", "ApprovalService", "OrganizationService", "TaskService", "TaskRuleService", "NotificationService" })
            foreach (var f in Directory.EnumerateFiles(Path.Combine(app, "Dynamic", dir), "*.cs", SearchOption.AllDirectories)) yield return f;
        foreach (var dir in new[] { "Approvals", "Organization" })
            foreach (var f in Directory.EnumerateFiles(Path.Combine(domain, dir), "*.cs", SearchOption.AllDirectories)) yield return f;
        foreach (var f in new[]
                 {
                     Path.Combine(domain, "Entities", "Dynamic", "ModuleEvent.cs"), Path.Combine(domain, "Entities", "Dynamic", "ModuleCheck.cs"),
                     Path.Combine(domain, "Entities", "Dynamic", "ModuleLedger.cs"), Path.Combine(app, "Common", "Behaviors", "RecordEffectsBehavior.cs"),
                     Path.Combine(app, "Common", "Security", "SystemIdentity.cs"), Path.Combine(app, "Dynamic", "Rollups", "FrozenRecords.cs"),
                     Path.Combine(app, "Dynamic", "AppService", "AppEffectsCodec.cs"), Path.Combine(app, "Dynamic", "AppService", "AppPackageValidator.V4.cs"),
                     Path.Combine(domain, "Entities", "Dynamic", "Approval.cs"), Path.Combine(domain, "Entities", "Dynamic", "Department.cs"),
                     // fl1：入帳後仍可補的守衛與格式 39（EventFactLock、AnnotationEligibility 在 EventService，已涵蓋）
                     Path.Combine(app, "Common", "Behaviors", "AnnotationGuardBehavior.cs"), Path.Combine(app, "Dynamic", "AppService", "AppPackageValidator.V39.cs"),
                     Path.Combine(app, "Dynamic", "FieldService", "Queries", "GetAnnotationEligibility", "GetAnnotationEligibilityHandler.cs"),
                     Path.Combine(app, "Dynamic", "PeriodLockService", "PeriodLockGuard.cs"), Path.Combine(app, "Dynamic", "PeriodLockService", "PeriodLockBackstopStage.cs"),
                     // s4p3：格式 40（AllocationSourceInUseStage 在 AllocationService，已涵蓋）
                     Path.Combine(app, "Dynamic", "AppService", "AppPackageValidator.V40.cs"),
                 })
            yield return f;
    }

    [Fact]
    public void Core_files_exist_so_the_scan_is_not_vacuous()
    {
        var files = Files().ToList();
        files.Should().OnlyContain(f => File.Exists(f));
        files.Count.Should().BeGreaterThan(20);
    }

    /// <summary>
    /// s4p T-P41：分組拆單（K-01、K-08）的核心程式不出現請購、物料表、BOM、MRP、工令、供應商這類詞（業務詞由模組名稱與欄位標籤提供）。
    /// </summary>
    [Fact]
    public void Grouping_core_contains_no_planning_words()
    {
        string[] words = ["請購", "採購", "物料表", "工令", "供應商", "廠商", "BOM", "MRP", "supplier", "vendor", "requisition", "purchase"];
        var src = Path.Combine(Root(), "src");
        var service = Path.Combine(src, "DynamicModules.Application", "Dynamic", "ConversionService");
        var files = new[]
        {
            Path.Combine(src, "DynamicModules.Domain", "Conversions", "ConversionGrouping.cs"),
            Path.Combine(src, "DynamicModules.Domain", "Entities", "Dynamic", "Conversion.cs"),
            Path.Combine(service, "ConversionGrouper.cs"),
            Path.Combine(service, "ConversionValidator.cs"),
            Path.Combine(service, "Commands", "ConvertRecord", "ConvertRecordHandler.cs"),
            Path.Combine(service, "Queries", "GetConversionGroupOptions", "GetConversionGroupOptions.cs"),
            Path.Combine(service, "Queries", "GetRecordConversions", "GetRecordConversions.cs"),
            Path.Combine(src, "DynamicModules.Application", "Dynamic", "AppService", "AppPackageValidator.V36.cs"),
        };
        files.Should().OnlyContain(f => File.Exists(f));
        var hits = files.SelectMany(f => words.Where(w => System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(f), $@"(?<![A-Za-z]){w}(?![A-Za-z])",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase)).Select(w => $"{Path.GetFileName(f)}: {w}")).ToList();
        hits.Should().BeEmpty();
    }

    /// <summary>
    /// s4p T-P41：s4p2 的核心能力（K-02 結構、K-03 被引用後鎖轉移、K-04 複製記錄、K-05 逐參照記錄的明細同步、C-01 查表擴充）不出現業務詞。
    /// </summary>
    [Fact]
    public void Structure_copy_sync_core_contains_no_planning_words()
    {
        string[] words = ["請購", "採購", "物料表", "工令", "製程", "工序", "供應商", "廠商", "報價", "BOM", "MRP", "supplier", "vendor", "requisition", "purchase", "workorder", "quote"];
        var src = Path.Combine(Root(), "src");
        var app = Path.Combine(src, "DynamicModules.Application", "Dynamic");
        var files = new[]
        {
            Path.Combine(src, "DynamicModules.Domain", "Structures", "StructureGraph.cs"),
            Path.Combine(app, "StructureService", "StructureCatalog.cs"),
            Path.Combine(app, "StructureService", "StructureStage.cs"),
            Path.Combine(app, "StructureService", "ExplodeStructure.cs"),
            Path.Combine(app, "References", "ReferenceLockStage.cs"),
            Path.Combine(app, "References", "LookupReader.cs"),
            Path.Combine(app, "RecordService", "Commands", "CopyRecord", "CopyRecordHandler.cs"),
            Path.Combine(app, "EventService", "EffectApplier.Sync.cs"),
            Path.Combine(app, "AppService", "AppPackageValidator.V37.cs"),
            Path.Combine(app, "AppService", "Data", "AppEffectJsonConverter.cs"),
            Path.Combine(src, "DynamicModules.WebAPI", "Controllers", "v3", "Dynamic", "StructuresController.cs"),
        };
        files.Should().OnlyContain(f => File.Exists(f));
        var hits = files.SelectMany(f => words.Where(w => System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(f), $@"(?<![A-Za-z]){w}(?![A-Za-z])",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase)).Select(w => $"{Path.GetFileName(f)}: {w}")).ToList();
        hits.Should().BeEmpty();
    }

    /// <summary>s4p3 T-P41：轉換上限時機（K-09）與佔用不鎖來源（K-10、AllocationSourceInUse）的核心程式不出現工令、物料表、領料、預留這類詞。</summary>
    [Fact]
    public void Limit_and_allocation_source_core_contains_no_planning_words()
    {
        string[] words = ["工令", "物料表", "領料", "退料", "用料", "預留", "超領", "BOM", "MRP", "workorder", "material", "reserve", "issue"];
        var src = Path.Combine(Root(), "src");
        var app = Path.Combine(src, "DynamicModules.Application", "Dynamic");
        var files = new[]
        {
            Path.Combine(app, "AllocationService", "AllocationSourceInUseStage.cs"),
            Path.Combine(app, "AppService", "AppPackageValidator.V40.cs"),
            Path.Combine(app, "ConversionService", "ConversionQuantityStage.cs"),
            Path.Combine(app, "EventService", "EventFactLock.cs"),
            Path.Combine(app, "EventService", "EventPackageKeys.cs"),
            Path.Combine(app, "Rollups", "RollupRecalc.cs"),
            Path.Combine(app, "RecordService", "Commands", "DeleteRecord", "DeleteRecordChecks.cs"),
            Path.Combine(src, "DynamicModules.Domain", "Entities", "Dynamic", "Conversion.cs"),
            Path.Combine(src, "DynamicModules.Persistence", "Repositories", "Dynamic", "EffectsRepositories.cs"),
        };
        files.Should().OnlyContain(f => File.Exists(f));
        var hits = files.SelectMany(f => words.Where(w => System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(f), $@"(?<![A-Za-z]){w}(?![A-Za-z])",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase)).Select(w => $"{Path.GetFileName(f)}: {w}")).ToList();
        hits.Should().BeEmpty();
    }

    /// <summary>
    /// s4p T-P41：計畫核心（補貨與淨需求、排程、回收、遮罩）與格式 41、43 的驗證不出現業務詞；整個資料夾都掃，之後加的檔案自動涵蓋。
    /// </summary>
    [Fact]
    public void Plan_core_contains_no_planning_words()
    {
        string[] words = ["請購", "採購", "補貨", "物料", "物料表", "工令", "製程", "供應商", "廠商", "訂單", "庫存", "BOM", "MRP", "supplier", "vendor", "requisition", "purchase", "workorder", "inventory"];
        var src = Path.Combine(Root(), "src");
        var app = Path.Combine(src, "DynamicModules.Application", "Dynamic");
        string[] dirs = [Path.Combine(app, "PlanService"), Path.Combine(src, "DynamicModules.Domain", "Plans")];
        var files = dirs.SelectMany(d => Directory.EnumerateFiles(d, "*.cs", SearchOption.AllDirectories)).Concat(
        [
            Path.Combine(app, "AppService", "AppPackageValidator.V41.cs"), Path.Combine(app, "AppService", "AppPackageValidator.V43.cs"),
            Path.Combine(src, "DynamicModules.Domain", "Repositories", "Dynamic", "IPlanRepository.cs"),
        ]).Concat(Directory.EnumerateFiles(Path.Combine(src, "DynamicModules.Persistence", "Repositories", "Dynamic"), "Plan*.cs")).ToList();
        files.Should().OnlyContain(f => File.Exists(f));
        files.Select(Path.GetFileName).Should().Contain(["PlanRunner.cs", "PlanRecycler.cs", "PlanCatalog.cs", "PlanReadMask.cs", "NetPlan.cs", "PlanMath.cs", "PlanRepository.cs", "PlanEvidence.cs"], "掃描不能落空");
        files.SelectMany(f => WordsIn(File.ReadAllText(f), words).Select(w => $"{Path.GetFileName(f)}: {w}")).Should().BeEmpty();
    }

    /// <summary>
    /// 中文直接找；英文要是完整的一個字，也認得識別字裡的字：前面是字母以外、或小寫接大寫的駝峰起頭，後面不是小寫字母（複數除外）。
    /// </summary>
    private static List<string> WordsIn(string text, IEnumerable<string> words) => [.. words.Where(w => w[0] > 127 ? text.Contains(w) : Forms(w).Any(f => System.Text.RegularExpressions.Regex.IsMatch(text, f)))];

    private static IEnumerable<string> Forms(string word)
    {
        var (lower, pascal) = (word.ToLowerInvariant(), char.ToUpperInvariant(word[0]) + word[1..].ToLowerInvariant());
        // 兩個字合成的（workorder）也認中間大寫的寫法
        string Loose(string w) => w.EndsWith("order", StringComparison.Ordinal) ? w[..^5] + "[oO]rder" : w;
        yield return $"(?<![A-Za-z]){Loose(lower)}s?(?![a-z])";
        yield return $"{Loose(pascal)}s?(?![a-z])";
        yield return $"(?<![A-Z]){word.ToUpperInvariant()}(?![a-z])";
    }

    /// <summary>掃描抓得到識別字裡的業務詞，也不誤抓只是字母相同的字。</summary>
    [Theory]
    [InlineData("var purchaseOrder = 1;", true)]
    [InlineData("class PurchaseOrder;", true)]
    [InlineData("int openPurchase;", true)]
    [InlineData("List<long> Suppliers", true)]
    [InlineData("var x = \"purchase/po\";", true)]
    [InlineData("int workOrderId;", true)]
    [InlineData("string BomCode; ", true)]
    [InlineData("string bomCode;", true)]
    [InlineData("const int MAX_MRP = 1;", true)]
    [InlineData("class MRPRunner;", true)]
    [InlineData("// 依物料表展開", true)]
    [InlineData("PURCHASE_LIMIT", true)]
    [InlineData("the bombastic repurchased embodiment", false)]
    [InlineData("var planOrder = orderBy;", false)]
    public void Word_scan_sees_identifiers(string text, bool hit) =>
        (WordsIn(text, ["物料", "BOM", "MRP", "supplier", "purchase", "workorder"]).Count > 0).Should().Be(hit);

    /// <summary>gr1：狀態的可修改群組（K-01）的核心程式不出現請購、採購這類詞（「哪個狀態、哪些群組」全是設計者設定的資料）。</summary>
    [Fact]
    public void State_edit_groups_core_contains_no_planning_words()
    {
        string[] words = ["請購", "採購", "報價", "報修", "供應商", "requisition", "purchase", "buyer", "requester", "quote"];
        var src = Path.Combine(Root(), "src");
        var app = Path.Combine(src, "DynamicModules.Application");
        var files = new[]
        {
            Path.Combine(src, "DynamicModules.Domain", "Entities", "Dynamic", "Workflow.cs"),
            Path.Combine(app, "Dynamic", "WorkflowService", "StateEditGate.cs"),
            Path.Combine(app, "Dynamic", "WorkflowService", "WorkflowSaveValidator.cs"),
            Path.Combine(app, "Common", "Security", "DynamicAccessGuard.cs"),
            Path.Combine(app, "Dynamic", "AppService", "AppPackageValidator.V38.cs"),
        };
        files.Should().OnlyContain(f => File.Exists(f));
        var hits = files.SelectMany(f => words.Where(w => System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(f), $@"(?<![A-Za-z]){w}(?![A-Za-z])",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase)).Select(w => $"{Path.GetFileName(f)}: {w}")).ToList();
        hits.Should().BeEmpty();
    }

    [Fact]
    public void NoBusinessWords_ApprovalServices()
    {
        var files = Files().Select(Path.GetFileName).ToList();
        files.Should().Contain(["ApprovalConstraints.cs", "ApprovalDefinition.cs", "Approval.cs", "OrganizationHandlers.cs", "ManagerChain.cs"]);
        ChineseWords.Should().Contain(["假別", "報支", "費用", "採購", "設計案"]);
    }

    [Fact]
    public void Core_code_contains_no_business_words()
    {
        var hits = new List<string>();
        foreach (var file in Files())
        {
            var text = File.ReadAllText(file);
            foreach (var w in ChineseWords.Where(text.Contains)) hits.Add($"{Path.GetFileName(file)}: {w}");
            foreach (var w in EnglishWords.Where(w => System.Text.RegularExpressions.Regex.IsMatch(text, $@"\b{w}\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)))
                hits.Add($"{Path.GetFileName(file)}: {w}");
        }
        hits.Should().BeEmpty();
    }
}
