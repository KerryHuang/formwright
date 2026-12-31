using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Common.Audit;

/// <summary>
/// 稽核動作目錄（維運設計 §17.2.1、B13）：每個動作代碼一列，含分組、風險級別、四語標籤鍵。代碼一律 <c>&lt;分組或對象&gt;.&lt;動詞&gt;</c>、camelCase。
/// mcp1 把 <c>mcp.&lt;工具&gt;</c> 加進同一份目錄。畫面操作標高風險的至少是 C7 地板那幾類：改權限、套用或刪除應用程式套件、刪模組或欄位，
/// 另加授予或拿掉系統管理員（使用者的建立與修改可能帶這個旗標，所以整個標高風險）。
/// </summary>
public static class AuditActions
{
    public sealed record Entry(string Code, string Group, AuditRiskLevel Risk)
    {
        /// <summary>
        /// 前端四語標籤鍵（o2e 稽核頁）。代碼是別的代碼的前綴時（app.upgrade 與 app.upgrade.items），巢狀的 ui.json 裡同一個鍵
        /// 不能既是文字又是物件，標籤改放 <c>&lt;代碼&gt;.self</c>（#281）；前端 <c>auditActionLabel</c> 同一個規則。
        /// </summary>
        public string LabelKey => Parents.Value.Contains(Code) ? $"audit.actions.{Code}.self" : $"audit.actions.{Code}";
    }

    public const string Auth = "auth", User = "user", Group = "group", Permission = "permission", Policy = "policy", Org = "org",
        Design = "design", App = "app", Ops = "ops", Mcp = "mcp", Locale = "locale", Record = "record";

    public static readonly IReadOnlyList<string> Groups = [Auth, User, Group, Permission, Policy, Org, Design, App, Ops, Mcp, Locale, Record];

    private const AuditRiskLevel R = AuditRiskLevel.Read, W = AuditRiskLevel.Write, H = AuditRiskLevel.HighRisk;

    public static IReadOnlyList<Entry> All { get; } =
    [
        // 登入（不經 AuditBehavior；§17.2.1）
        new("login.succeeded", Auth, W),
        new("login.failed", Auth, W),
        // 帳號安全（帳號安全設計 T16）：一般寫入，高風險只留權限類；涉及管理員帳號的另開安全事件（§8.10）
        new("account.setEmail", Auth, W),
        new("account.resendEmailVerify", Auth, W),
        new("account.emailVerified", Auth, W),
        new("account.reauthFailed", Auth, W),
        // 寄信重設密碼（帳號安全設計 §7.2、§7.5）
        new("account.passwordResetRequested", Auth, W),
        new("account.passwordResetByMail", Auth, W),
        // 雙因素（帳號安全設計 §8.2、§8.4、§8.6、§8.8）
        new("account.twoFactorEnable", Auth, W),
        new("account.twoFactorDisable", Auth, W),
        new("account.recoveryCodesRegenerate", Auth, W),
        // 記住的裝置（帳號安全設計 §8.5）
        new("account.trustedDevicesClear", Auth, W),
        // 使用者與群組
        new("user.create", User, H),
        new("user.update", User, H),
        new("user.setActive", User, W),
        new("user.resetPassword", User, W),
        new("user.setEmail", User, W),
        new("user.resendEmailVerify", User, W),
        new("user.sendResetLink", User, W),
        new("user.resetTwoFactor", User, W),
        // 授予或收回設計器與權限設定（權限軸設計 §9）：等同改權限，標高風險
        new("user.systemPrivileges", User, H),
        new("group.create", Group, W),
        new("group.rename", Group, W),
        new("group.delete", Group, W),
        new("group.setMembers", Group, W),
        new("group.systemPrivileges", Group, H),
        // 權限
        new("permission.update", Permission, H),
        new("permission.subject", Permission, H),
        // 政策
        new("policy.set", Policy, W),
        new("policy.moduleSet", Policy, W),
        // 組織
        new("department.create", Org, W),
        new("department.update", Org, W),
        new("department.delete", Org, W),
        new("department.setUser", Org, W),
        // 核心工作日曆（HRM 設計 §6.2）：一般寫入
        new("workCalendar.scheduleCreate", Org, W),
        new("workCalendar.scheduleUpdate", Org, W),
        new("workCalendar.scheduleDelete", Org, W),
        new("workCalendar.daySet", Org, W),
        new("workCalendar.import", Org, W),
        // 設計：模組、欄位、區塊、選項
        new("module.create", Design, W),
        new("module.update", Design, W),
        new("module.activate", Design, W),
        new("module.deactivate", Design, W),
        new("module.delete", Design, H),
        new("block.add", Design, W),
        new("block.update", Design, W),
        new("block.delete", Design, W),
        new("field.add", Design, W),
        new("field.update", Design, W),
        new("field.reorder", Design, W),
        new("field.setStatus", Design, W),
        new("field.delete", Design, H),
        new("option.add", Design, W),
        new("option.update", Design, W),
        // 語系包 designData 段逐物件的翻譯（語系包設計 §23.2）：一般寫入
        new("design.translate", Design, W),
        // 設計：規則、流程、事件、檢查、分錄、任務規則、簽核、列印、轉單、範本
        new("rule.save", Design, W),
        new("workflow.save", Design, W),
        new("workflow.delete", Design, W),
        new("event.create", Design, W),
        new("event.update", Design, W),
        new("event.delete", Design, W),
        new("check.create", Design, W),
        new("check.update", Design, W),
        new("check.delete", Design, W),
        new("ledger.save", Design, W),
        new("ledger.policies", Design, W),   // s2g4：餘額與佔用的政策值（排除條件開關、守衛等級）
        new("ledger.delete", Design, W),
        // s3b1 期間鎖定：定義（含可鎖定、可解鎖的群組名單）只有系統管理員改，改的是誰有權 → 高風險；鎖定是一般寫入，解鎖打開已結期間 → 高風險
        new("periodLock.create", Design, H),
        new("periodLock.update", Design, H),
        new("periodLock.delete", Design, H),
        new("periodLock.lock", Ops, W),
        new("periodLock.unlock", Ops, H),
        new("taskRule.create", Design, W),
        new("taskRule.update", Design, W),
        new("taskRule.delete", Design, W),
        // 規則自動暫停與恢復（維運設計 §17.2.7）：暫停由系統寫在補記失敗的交易裡，恢復經 AuditBehavior
        new("taskRule.autoPause", Design, W),
        new("taskRule.resume", Design, W),
        new("approvalFlow.create", Design, W),
        new("approvalFlow.update", Design, W),
        new("approvalFlow.delete", Design, W),
        new("approvalFlow.reorder", Design, W),
        new("approvalFlow.createDraft", Design, W),
        new("approvalFlow.saveDraft", Design, W),
        new("approvalFlow.discardDraft", Design, W),
        new("approvalFlow.publish", Design, W),
        new("printTemplate.create", Design, W),
        new("printTemplate.update", Design, W),
        new("printTemplate.delete", Design, W),
        new("conversion.create", Design, W),
        new("conversion.update", Design, W),
        new("conversion.delete", Design, W),
        new("template.import", Design, W),
        new("template.instantiate", Design, W),
        new("dashboard.create", Design, W),
        new("dashboard.update", Design, W),
        new("dashboard.delete", Design, W),
        new("dashboard.reorder", Design, W),
        new("dashboard.setAssignments", Design, W),
        new("theme.update", Design, W),
        // 應用程式套件
        new("app.open", App, H),
        new("app.upgrade", App, H),
        new("app.upgrade.items", App, H),
        new("app.import", App, H),
        new("app.delete", App, H),
        new("app.close", App, W),
        new("app.reopen", App, W),
        new("app.integrationEnable", App, W),
        new("app.integrationDisable", App, W),
        new("app.integrationRetry", App, W),
        new("app.integrationNotify", App, W),
        new("app.groupMap", App, H),
        // 計畫排程（s4p4 K-07）：開關、時間與執行身分
        new("plan.schedule", App, W),
        // 記錄的刪除與還原（階段 5 設計 D-24、U-19）：目標只記模組代號與記錄編號，不記標題；MCP 刪除另記 mcp.deleteRecord
        new("record.delete", Record, W),
        new("record.restore", Record, W),
        // 維運
        new("ops.retention.purge", Ops, W),
        new("healthCheck.update", Ops, W),
        new("incident.acknowledge", Ops, W),
        new("incident.resolve", Ops, W),
        new("ops.channel.update", Ops, W),
        new("ops.channel.test", Ops, W),
        new("mailSettings.update", Ops, W),
        new("mailSettings.test", Ops, W),
        // 產品內備份（備份設計 §12）：立即備份（含被拒）、保留清理刪掉一份；排程備份本身記在歷程表
        new("backup.request", Ops, W),
        new("backup.prune", Ops, W),
        // 廠商維運中心（O3 設計 §12.6）：管理員按「立即檢查」新版本
        new("opsCenter.checkUpdate", Ops, W),
        // AI 連線（MCP 設計 §8.1；mcp1a 判斷 17）：被政策擋下的連線、權杖管理是一般寫入；工具呼叫與不存在的工具是唯讀
        new("mcp.access", Mcp, W),
        new("mcp.token.create", Mcp, W),
        new("mcp.token.revoke", Mcp, W),
        new("mcp.token.revokeAll", Mcp, W),
        // AI 服務連接器（mcp4 設計 §9）：同意頁允許、拒絕與授權碼換發（含重用偵測）都是一般寫入
        new("mcp.oauth.approve", Mcp, W),
        new("mcp.oauth.deny", Mcp, W),
        new("mcp.oauth.exchange", Mcp, W),
        new("mcp.whoami", Mcp, R),
        new("mcp.listModules", Mcp, R),
        new("mcp.describeModule", Mcp, R),
        new("mcp.queryRecords", Mcp, R),
        new("mcp.getRecord", Mcp, R),
        new("mcp.getRecordHistory", Mcp, R),
        new("mcp.listReports", Mcp, R),
        new("mcp.runReport", Mcp, R),
        new("mcp.listMyTasks", Mcp, R),
        new("mcp.getTask", Mcp, R),
        new("mcp.listApprovalTasks", Mcp, R),
        new("mcp.getRecordApproval", Mcp, R),
        new("mcp.listNotifications", Mcp, R),
        // mcp3a：設計讀取（範圍 design.read）
        new("mcp.listDesignModules", Mcp, R),
        new("mcp.describeModuleDesign", Mcp, R),
        new("mcp.describeReport", Mcp, R),
        new("mcp.listGroups", Mcp, R),
        new("mcp.listApps", Mcp, R),
        // mcp3c：整份定義的預覽（唯讀，範圍 design.write）
        new("mcp.previewModuleDefinition", Mcp, R),
        new("mcp.createRecord", Mcp, W),
        new("mcp.updateRecord", Mcp, W),
        new("mcp.createTask", Mcp, W),
        new("mcp.updateTask", Mcp, W),
        new("mcp.addTaskComment", Mcp, W),
        new("mcp.submitApproval", Mcp, W),
        new("mcp.withdrawApproval", Mcp, W),
        new("mcp.markNotificationsRead", Mcp, W),
        // mcp3b：逐項設計寫入（範圍 design.write）；每個巢狀設計器指令另有自己的子紀錄（field.add、rule.save…）
        new("mcp.updateModule", Mcp, W),
        new("mcp.addBlock", Mcp, W),
        new("mcp.updateBlock", Mcp, W),
        new("mcp.addField", Mcp, W),
        new("mcp.updateField", Mcp, W),
        new("mcp.setFieldStatus", Mcp, W),
        new("mcp.reorderFields", Mcp, W),
        new("mcp.addOption", Mcp, W),
        new("mcp.updateOption", Mcp, W),
        new("mcp.saveRules", Mcp, W),
        new("mcp.saveView", Mcp, W),
        new("mcp.saveReport", Mcp, W),
        // mcp3c：整份定義建成草稿；每個巢狀設計器指令另有自己的子紀錄（module.create、field.add、rule.save…）
        new("mcp.createModulesFromDefinition", Mcp, W),
        // mcp3d：刪欄位、刪模組在地板，一律高風險；每次確認另有巢狀的 field.delete、module.delete 子紀錄
        new("mcp.deleteField", Mcp, H),
        new("mcp.deleteModule", Mcp, H),
        // mcp2b：出廠高風險；移出政策 mcp.highRiskTools 後由呼叫端傳一般寫入（AuditEntry.Risk）
        new("mcp.deleteRecord", Mcp, H),
        new("mcp.approve", Mcp, H),
        new("mcp.reject", Mcp, H),
        new("mcp.unknownTool", Mcp, R),
        // 語系與語系包（語系包設計 §11；i4d1 計畫判斷 17）：一般寫入，高風險只留權限類
        new("locale.install", Locale, W),
        new("locale.pack.import", Locale, W),
        new("locale.pack.rollback", Locale, W),
        new("locale.pack.clear", Locale, W),
        new("locale.remove", Locale, W),
    ];

    private static readonly Dictionary<string, Entry> ByCode = All.ToDictionary(e => e.Code, StringComparer.Ordinal);

    /// <summary>被別的代碼當前綴的代碼（標籤鍵改放 .self，見 <see cref="Entry.LabelKey"/>）。</summary>
    private static readonly Lazy<HashSet<string>> Parents = new(() =>
        All.Where(e => All.Any(o => o.Code.StartsWith(e.Code + ".", StringComparison.Ordinal))).Select(e => e.Code).ToHashSet(StringComparer.Ordinal));

    public static Entry? Find(string code) => ByCode.GetValueOrDefault(code);

    /// <summary>動作分組展開成代碼清單（查詢用 IN，不用 LIKE 前綴；O2-T18）。不存在的分組回空清單。</summary>
    public static IReadOnlyList<string> CodesOf(string group) => [.. All.Where(e => e.Group == group).Select(e => e.Code)];
}
