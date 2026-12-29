namespace DynamicModules.Application.Dynamic.DeleteService.Data;

public enum DeleteTarget { Module, Field, Block }

/// <summary>
/// 擋下刪除的原因或引用來源。Kind 見 safe-delete 設計文件；Count 只用於 liveRecords 與 fieldData，以及把呼叫者看不到的來源
/// 合併成一條時的筆數（<see cref="DeleteSourceMask"/>：Hidden 為 true，Id 與 ModuleKey 為 null，Name 是「看不到的引用來源 N 個」說明句）。
/// ModuleName 是 ModuleKey 對應模組的顯示名稱（依請求語系，欄位類原因才帶）；ReportName 只在應用程式的報表還在儀表板上時帶。
/// 兩者是選用欄位，舊呼叫端可忽略。Hidden 只在遮罩合併的那一條帶 true，其餘為 null（序列化時省略）。
/// </summary>
public record DeleteBlocker(string Kind, string? ModuleKey, long? Id, string Name, int? Count = null,
    string? ModuleName = null, string? ReportName = null, bool? Hidden = null)
{
    /// <summary>
    /// 內部用、不序列化（非公開屬性，回應形狀不變）：「報表還在儀表板上」那張報表的 id（刪除積木包，#285 審查 P1）。
    /// 遮罩以它逐筆確認呼叫者自己的個人版是否放了這一張，不用報表名稱比對。
    /// </summary>
    internal long? SourceReportId { get; init; }
}

/// <summary>刪除會永久清除的軟刪除記錄與其索引、歷程筆數。</summary>
public record PurgeCounts(int Records, int IndexRows, int HistoryRows);

public record DeleteCheckResponse(bool CanDelete, IReadOnlyList<DeleteBlocker> Blockers, PurgeCounts Purge);

public static class DeleteBlockerKind
{
    public const string ModuleActive = "moduleActive";
    public const string LiveRecords = "liveRecords";
    public const string FieldActive = "fieldActive";
    public const string FieldData = "fieldData";
    public const string TitleField = "titleField";
    /// <summary>模組的資料範圍依據（記錄主體）引用的欄位（HRM 設計 §8.4）。</summary>
    public const string Subject = "subject";
    public const string LastBlock = "lastBlock";
    public const string ReferenceField = "referenceField";
    public const string Rollup = "rollup";
    public const string Formula = "formula";
    public const string ParentDefault = "parentDefault";
    public const string Fill = "fill";
    public const string ParentFilter = "parentFilter";
    public const string Workflow = "workflow";
    public const string Conversion = "conversion";
    public const string Event = "event";
    public const string Check = "check";
    public const string Ledger = "ledger";
    public const string Rule = "rule";
    public const string View = "view";
    public const string Report = "report";
    public const string Dashboard = "dashboard";
    public const string PersonalDashboard = "personalDashboard";
    public const string ApprovalFlow = "approvalFlow";
    public const string TaskRule = "taskRule";
    public const string TraceTotalSource = "traceTotalSource";
    public const string LineTraceDerive = "lineTraceDerive";
    /// <summary>被自動轉移引用的明細模組或欄位（s2e §4.9「依賴保護」）。</summary>
    public const string AutoTransition = "autoTransition";
    public const string ToleranceField = "toleranceField";
    public const string DefaultChain = "defaultChain";
    /// <summary>計畫引用的欄位或模組（s4p4）。</summary>
    public const string Plan = "plan";
    /// <summary>別的積木包掛在被刪積木包上的整合已有資料（s2e §4.15）：Name 是完整說明句。</summary>
    public const string IntegrationHistory = "integrationHistory";
}
