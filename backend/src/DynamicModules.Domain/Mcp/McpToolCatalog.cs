namespace DynamicModules.Domain.Mcp;

/// <summary>工具級別（設計 §6.1）：唯讀、寫入、高風險（要確認碼）。</summary>
public enum McpRisk { Read, Write, HighRisk }

/// <summary>
/// 一個 MCP 工具的宣告。<paramref name="Name"/> 是 snake_case 的協定名稱；<paramref name="AuditCode"/> 是 camelCase 的稽核動作
/// （<c>mcp.queryRecords</c>）；<paramref name="Scope"/> 是 null 代表不需範圍（<c>whoami</c>）。<paramref name="HighRiskFloor"/> 給 mcp2b 用。
/// <paramref name="LoopTargetArg"/> 是寫入迴圈偵測的目標參數名（mcp2a 判斷 8）；null 代表不偵測。<paramref name="LoopTargetKind"/> 是目標種類
/// （出廠 <c>record</c>；mcp3 設計 §7.6 推廣到設計物件），種類決定參數是正整數 id 還是模組代碼字串（<see cref="McpLoopTargets.IsKeyed"/>）。
/// </summary>
public sealed record McpToolDescriptor(string Name, string AuditCode, string? Scope, McpRisk Risk, bool HighRiskFloor = false,
    string? LoopTargetArg = null, string LoopTargetKind = McpLoopTargets.Record);

/// <summary>
/// 寫入迴圈偵測的目標種類（mcp2a 判斷 8、mcp3 設計 §7.6；平台機制，寫死）：值同稽核列的目標種類。
/// <see cref="Module"/> 與 <see cref="Rule"/>（模組的規則組）以模組代碼識別，其餘以正整數 id 識別。
/// </summary>
public static class McpLoopTargets
{
    public const string Record = "record", Module = "module", Block = "block", Field = "field", Option = "option", Rule = "rule",
        View = "view", Report = "report";

    /// <summary>目標參數是模組代碼字串（不是數字 id）。</summary>
    public static bool IsKeyed(string kind) => kind is Module or Rule;
}

/// <summary>
/// 正式的工具清單（設計 §7.1、§7.2）：平台功能清單，寫在程式、不是政策（§5.2、§15）。mcp1a 12 個唯讀、mcp2a 7 個一般寫入、mcp2b 3 個出廠高風險；
/// 通知工具唯讀與一般寫入各 1 個（#82）；mcp3a 5 個設計讀取（範圍 <c>design.read</c>，mcp3 設計 §7.8）；mcp3b 12 個逐項設計寫入（範圍 <c>design.write</c>）；
/// mcp3c 整份定義的預覽（唯讀，範圍 <c>design.write</c>）與建立（一般寫入）；mcp3d 刪欄位、刪模組（地板，範圍 <c>design.write</c>）。
/// </summary>
public static class McpToolCatalog
{
    /// <summary>呼叫不存在的工具時的稽核動作。</summary>
    public const string UnknownToolAuditCode = "mcp.unknownTool";

    private static McpToolDescriptor Read(string name, string auditCode, string? scope = McpScopes.BusinessRead) =>
        new(name, auditCode, scope, McpRisk.Read);

    private static McpToolDescriptor Write(string name, string auditCode, string? loopTargetArg = null) =>
        new(name, auditCode, McpScopes.BusinessWrite, McpRisk.Write, LoopTargetArg: loopTargetArg);

    /// <summary>設計寫入（mcp3b，mcp3 設計 §7.8）：一般寫入；修改類以 <paramref name="loopTargetArg"/> 指的設計物件偵測迴圈（§7.6），新增類不偵測。</summary>
    private static McpToolDescriptor DesignWrite(string name, string auditCode, string? loopTargetArg = null, string loopTargetKind = McpLoopTargets.Record) =>
        new(name, auditCode, McpScopes.DesignWrite, McpRisk.Write, LoopTargetArg: loopTargetArg, LoopTargetKind: loopTargetKind);

    /// <summary>設計器的地板工具（mcp3d，mcp3 設計 §7.7）：範圍 <c>design.write</c>，一律高風險、管理員移不出清單（C7）；不偵測迴圈。</summary>
    private static McpToolDescriptor DesignFloor(string name, string auditCode) =>
        new(name, auditCode, McpScopes.DesignWrite, McpRisk.HighRisk, HighRiskFloor: true);

    /// <summary>出廠是高風險、管理員可移出清單的寫入工具（mcp2b，設計 §6.4）。</summary>
    private static McpToolDescriptor HighRisk(string name, string auditCode) =>
        new(name, auditCode, McpScopes.BusinessWrite, McpRisk.HighRisk);

    public static IReadOnlyList<McpToolDescriptor> Production { get; } =
    [
        Read("whoami", "mcp.whoami", scope: null),
        Read("list_modules", "mcp.listModules"),
        Read("describe_module", "mcp.describeModule"),
        Read("query_records", "mcp.queryRecords"),
        Read("get_record", "mcp.getRecord"),
        Read("get_record_history", "mcp.getRecordHistory"),
        Read("list_reports", "mcp.listReports"),
        Read("run_report", "mcp.runReport"),
        Read("list_my_tasks", "mcp.listMyTasks"),
        Read("get_task", "mcp.getTask"),
        Read("list_approval_tasks", "mcp.listApprovalTasks"),
        Read("get_record_approval", "mcp.getRecordApproval"),
        Read("list_notifications", "mcp.listNotifications"),
        Read("list_design_modules", "mcp.listDesignModules", McpScopes.DesignRead),
        Read("describe_module_design", "mcp.describeModuleDesign", McpScopes.DesignRead),
        Read("describe_report", "mcp.describeReport", McpScopes.DesignRead),
        Read("list_groups", "mcp.listGroups", McpScopes.DesignRead),
        Read("list_apps", "mcp.listApps", McpScopes.DesignRead),
        Write("create_record", "mcp.createRecord"),
        Write("update_record", "mcp.updateRecord", loopTargetArg: "recordId"),
        Write("create_task", "mcp.createTask"),
        Write("update_task", "mcp.updateTask"),
        Write("add_task_comment", "mcp.addTaskComment"),
        Write("submit_approval", "mcp.submitApproval", loopTargetArg: "recordId"),
        Write("withdraw_approval", "mcp.withdrawApproval"),
        Write("mark_notifications_read", "mcp.markNotificationsRead"),
        DesignWrite("update_module", "mcp.updateModule", "moduleKey", McpLoopTargets.Module),
        DesignWrite("add_block", "mcp.addBlock"),
        DesignWrite("update_block", "mcp.updateBlock", "blockId", McpLoopTargets.Block),
        DesignWrite("add_field", "mcp.addField"),
        DesignWrite("update_field", "mcp.updateField", "fieldId", McpLoopTargets.Field),
        DesignWrite("set_field_status", "mcp.setFieldStatus", "fieldId", McpLoopTargets.Field),
        DesignWrite("reorder_fields", "mcp.reorderFields", "blockId", McpLoopTargets.Block),
        DesignWrite("add_option", "mcp.addOption"),
        DesignWrite("update_option", "mcp.updateOption", "optionId", McpLoopTargets.Option),
        DesignWrite("save_rules", "mcp.saveRules", "moduleKey", McpLoopTargets.Rule),
        DesignWrite("save_view", "mcp.saveView", "viewId", McpLoopTargets.View),
        DesignWrite("save_report", "mcp.saveReport", "reportId", McpLoopTargets.Report),
        // mcp3c：整份定義。預覽唯讀但要 design.write（它是建立前的檢查，§6.2）；建立是新增類，不偵測迴圈（§7.6）
        Read("preview_module_definition", "mcp.previewModuleDefinition", McpScopes.DesignWrite),
        DesignWrite("create_modules_from_definition", "mcp.createModulesFromDefinition"),
        // mcp3d：刪欄位、刪模組在地板（C7）；預演是刪除前檢查，確認走寫入路徑（§7.7、T-03）
        DesignFloor("delete_field", "mcp.deleteField"),
        DesignFloor("delete_module", "mcp.deleteModule"),
        HighRisk("delete_record", "mcp.deleteRecord"),
        HighRisk("approve", "mcp.approve"),
        HighRisk("reject", "mcp.reject"),
    ];

    /// <summary>
    /// 政策 <c>mcp.highRiskTools</c> 能選的工具（設計 §6.4）：正式目錄裡的寫入類工具（一般寫入與高風險），依目錄順序。唯讀工具不能設成高風險。
    /// </summary>
    public static IReadOnlyList<string> HighRiskOptions { get; } =
        Production.Where(t => t.Risk != McpRisk.Read).Select(t => t.Name).ToList();

    /// <summary>
    /// 地板（依 C7 使用者裁決，寫死）：一律高風險、移不出清單。mcp3d 的 <c>delete_field</c>、<c>delete_module</c>；mcp2b 的正式工具都不在地板。
    /// 新加的地板項目不會讓之前存的政策值變成壞值：讀取時補上地板（<c>PolicyDefinition.NormalizeStored</c>，mcp3 設計 T-09）。
    /// </summary>
    public static IReadOnlyList<string> HighRiskFloor { get; } =
        Production.Where(t => t.HighRiskFloor).Select(t => t.Name).ToList();

    /// <summary>政策出廠值：目錄宣告為高風險的工具加上地板，依目錄順序、逗號分隔。</summary>
    public static string HighRiskFactory { get; } =
        string.Join(",", Production.Where(t => t.Risk == McpRisk.HighRisk || t.HighRiskFloor).Select(t => t.Name));

    /// <summary>
    /// 這次呼叫的實際級別（設計 §6.4）：唯讀一律唯讀；地板一律高風險；正式目錄的寫入類工具看政策清單 <paramref name="highRisk"/>
    /// （在清單是高風險、不在是一般寫入）；不在正式目錄的工具（測試工具）照自己的宣告。
    /// </summary>
    public static McpRisk EffectiveRisk(McpToolDescriptor tool, IReadOnlyCollection<string> highRisk)
    {
        if (tool.Risk == McpRisk.Read) return McpRisk.Read;
        if (tool.HighRiskFloor) return McpRisk.HighRisk;
        if (!HighRiskOptions.Contains(tool.Name, StringComparer.Ordinal)) return tool.Risk;
        return highRisk.Contains(tool.Name, StringComparer.Ordinal) ? McpRisk.HighRisk : McpRisk.Write;
    }

    /// <summary>設計器工具（mcp3）：範圍是 <c>design.*</c>，受政策 <c>mcp.designToolsEnabled</c> 管（設計 §7.5）。</summary>
    public static bool IsDesignTool(McpToolDescriptor tool) => tool.Scope is McpScopes.DesignRead or McpScopes.DesignWrite;

    /// <summary>依協定名稱找工具（區分大小寫）；找不到回 null。</summary>
    public static McpToolDescriptor? Find(string name) => Production.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.Ordinal));
}
