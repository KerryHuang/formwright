namespace DynamicModules.Application.Common.Audit;

/// <summary>
/// 一個請求（scope）的稽核補充資料（維運設計 §17.2.1）：handler 補目標的顯示名、新舊值與其他摘要項目，
/// <see cref="Behaviors.AuditBehavior{TReq,TRes}"/> 在請求成功時寫進稽核。
/// 只有最外層的稽核請求寫一列：巢狀的稽核請求（例如開應用程式時內部建群組、建事件）由外層那一列涵蓋，它們的補充資料被忽略。
/// </summary>
public sealed class AuditContext
{
    internal int Depth { get; set; }

    /// <summary>handler 換掉的動作代碼（例：套用語系包時新安裝換成 <c>locale.install</c>）；null＝用請求宣告的。</summary>
    public string? ActionCode { get; private set; }

    public string? TargetId { get; private set; }
    public string? TargetLabel { get; private set; }
    public AuditSummary? Summary { get; private set; }

    /// <summary>這次變更授予（true）或拿掉（false）系統管理員；非 null 時開安全事件（維運設計 §17.2.2、O2-U11）。</summary>
    public bool? AdminChanged { get; private set; }

    /// <summary>這次變更讓有人取得（true）或只有收回（false）設計器或權限設定；非 null 時開 privilege.changed（權限軸設計 §9）。</summary>
    public bool? PrivilegeChanged { get; private set; }

    /// <summary>
    /// 這次實際改變了某人的系統權限（含經群組成員、刪群組間接取得或失去）：稽核列提升為 HighRisk，不看動作登記的級別
    /// （後端規範「授予或收回高權限的稽核標 HighRisk」，hr1a 審查必修 4）。
    /// </summary>
    public bool HighRisk { get; private set; }

    /// <summary>這次變更要開的帳號安全事件代碼（登記在 <c>SecurityIncidents.AccountEventTitles</c>，帳號安全設計 §8.10）。</summary>
    public IReadOnlyList<string> SecurityEvents => _securityEvents;

    private readonly List<string> _securityEvents = [];

    /// <summary>請求成功但沒有任何變更（例如空的部分更新）：這次不寫稽核。</summary>
    public bool Skipped { get; private set; }

    private bool Outermost => Depth <= 1;

    /// <summary>標記這次沒有變更、不寫稽核（只在最外層生效）。</summary>
    public void Skip()
    {
        if (Outermost) Skipped = true;
    }

    /// <summary>換掉這次的動作代碼（只在最外層生效）；代碼要登記在 <see cref="AuditActions"/>，沒登記的由 <see cref="Behaviors.AuditBehavior{TReq,TRes}"/> 丟例外。</summary>
    public void Action(string code)
    {
        if (Outermost) ActionCode = code;
    }

    /// <summary>補目標：建立後才知道 id 的、或要記顯示名快照的。</summary>
    public void Target(string? id = null, string? label = null)
    {
        if (!Outermost) return;
        if (id is not null) TargetId = id;
        if (label is not null) TargetLabel = label;
    }

    /// <summary>新舊值；一定要補的見 §17.2.1（權限、群組成員、使用者、政策…）。</summary>
    public void Describe(object? before, object? after)
    {
        if (Outermost) (Summary ??= new AuditSummary()).Diff(before, after);
    }

    /// <summary>其他摘要項目（變更種類、變動的格子…）。</summary>
    public void Detail(string key, object? value)
    {
        if (Outermost) (Summary ??= new AuditSummary()).Add(key, value);
    }

    /// <summary>handler 標記系統管理員旗標有變；<see cref="Behaviors.AuditBehavior{TReq,TRes}"/> 寫完稽核列後在同一交易開安全事件。</summary>
    public void MarkAdminChanged(bool granted)
    {
        if (Outermost) AdminChanged = granted;
    }

    /// <summary>handler 比對持有者快照後標記；<see cref="Behaviors.AuditBehavior{TReq,TRes}"/> 寫完稽核列後在同一交易開安全事件。</summary>
    public void MarkPrivilegeChanged(bool granted)
    {
        if (Outermost) PrivilegeChanged = granted;
    }

    /// <summary>handler 比對持有者快照後發現有人的系統權限改變時標記；稽核列寫 HighRisk。</summary>
    public void MarkHighRisk()
    {
        if (Outermost) HighRisk = true;
    }

    /// <summary>handler 標記要開的帳號安全事件；<see cref="Behaviors.AuditBehavior{TReq,TRes}"/> 寫完稽核列後在同一交易開事件。</summary>
    public void MarkSecurityEvent(string code)
    {
        if (Outermost && !_securityEvents.Contains(code)) _securityEvents.Add(code);
    }

    internal void Reset()
    {
        _securityEvents.Clear();
        ActionCode = null;
        Skipped = false;
        AdminChanged = null;
        PrivilegeChanged = null;
        HighRisk = false;
        TargetId = null;
        TargetLabel = null;
        Summary = null;
    }
}
