using System.Text.Json;
using System.Text.Json.Serialization;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.AppService.Data;

// 應用程式套件格式（formatVersion 2 到 11）。modules 直接重用範本的 TemplateModule；
// 保留的 section（dashboards）目前只能是空陣列，讀進來的值不解讀，非空一律整份拒絕（fail-closed，見 AppPackageValidator）。

public record AppPackageData(
    string Format, int FormatVersion, AppManifest Manifest, List<AppGroup>? Groups, List<TemplateModule> Modules,
    List<AppFieldAccess>? FieldAccess, List<AppOptionScope>? OptionScopes,
    List<AppPackageReport>? Reports, List<JsonElement>? Dashboards, List<AppWorkflow>? Workflows,
    List<AppConversion>? Conversions, List<AppEvent>? Events, List<AppPrintTemplate>? PrintTemplates,
    List<AppCheck>? Checks = null, List<AppLedger>? Ledgers = null, List<AppIntegrationDecl>? Integrations = null,
    List<AppContribution>? Contributions = null, List<AppTaskRule>? TaskRules = null, List<AppApprovalFlow>? ApprovalFlows = null)
{
    /// <summary>格式 19：主檔出廠記錄（C-17），只在主檔第一次開啟時建立；沒有時是 null。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<AppSeedRecord>? SeedRecords { get; init; }

    /// <summary>格式 23：外部資料來源（tx1a §8.8），只收本套件自己的模組；沒有時是 null。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<AppFeed>? Feeds { get; init; }

    /// <summary>格式 37：結構（s4p2 K-02），只收本套件自己的模組；沒有時是 null。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<AppStructure>? Structures { get; init; }

    /// <summary>格式 41：計畫（s4p4 K-06）：對象、門檻、供給、產出與執行紀錄；沒有時是 null。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<AppPlan>? Plans { get; init; }

    /// <summary>格式 25：期間鎖定組（s3b 設計 §9.1），成員只收本套件的非明細模組；沒有時是 null。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<AppPeriodLock>? PeriodLocks { get; init; }

    /// <summary>
    /// 格式 32：同積木包的履約來源（s3c 設計 §10.4 K-04），形狀同整合的 traceTotals，但 target、module 都在本積木包；
    /// 開啟與升級時同步成來源列（應用程式開著就運作）。沒有時是 null。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<AppTraceTotal>? TraceTotals { get; init; }

    /// <summary>
    /// 格式 42：升級時要一起套用的項目（ac2r 設計 §9 R-03）。識別同升級預覽的項目 id；群組裡這次要寫入的項目互為相依。
    /// 只在升級時讀新版這一份，開啟不看、不存資料庫。沒有時是 null。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<AppUpgradeTogether>? UpgradeTogether { get; init; }

    public const string FormatName = "formwright-app";
    /// <summary>
    /// 3：workflows、conversions、reports、printTemplates 與 config.fill 可用（2 的檔案這些必須是空的）。
    /// 4：events、checks、ledgers 可用（3 以下的檔案這些必須是空的）。
    /// 5：integrations 與 config.refGuard 可用（4 以下的檔案這些必須是空的／不存在）。
    /// 6：共用主檔（manifest.kind、requires.masters、contributions、模組的 extensible、欄位的 active、轉換的 header.set）
    ///    與模組的標題樣板 titleTemplate 可用（5 以下的檔案這些必須是空的／不存在）。
    /// 7：taskRules 與模組的 tasksEnabled 可用（6 以下的檔案這些必須是空的／不存在）。
    /// 8：approvalFlows、轉移的 approval、狀態的 editable 可用（7 以下的檔案這些必須是空的／不存在）。
    /// 9：approvalFlows 改用流程圖（shape graph 加 nodes、edges）；stages 只在 8 出現，讀進來時轉成 graph（流程圖設計 §13 第 5 點）。
    /// 10：語系鍵改只驗語系代碼格式（i4f）、reports[].name 可寫多語物件、欄位可帶 excludeFromAi（名稱多語設計 §8；9 以下不放寬）。
    /// 11：報表量值可帶 label（量值名稱，看板設計 §8.3、kr3 審查 R1；10 以下帶了整份拒絕）。
    /// 12：參照欄位的 config.parentFilter（上層過濾，11 以下帶了整份拒絕）。
    /// 13：狀態的 cancelled（取消類狀態，pb1；之後同版再加 lineTrace、lines.where、整合轉換），12 以下帶了整份拒絕。
    /// 14：轉換明細的 lines.tolerancePercent（允許超轉比例，#184），13 以下帶了整份拒絕。
    /// 15：狀態的 locksDownstream、lineTrace 的 linePick／derive、欄位的 traceTotal、整合的 traceTotals、轉換明細的 fulfills（s2e-a），14 以下帶了整份拒絕。
    /// 16：轉移的 auto（自動轉移）、整合 traceTotals[].where（來源適用條件）（s2e-b1），15 以下帶了整份拒絕。
    /// 17：整合事件的夥伴來源、效果的 eachWhere、set[].from 的 $row 與 via、reverse 的 ofRecord、整合事件的 catchUp（s2e-b2），16 以下帶了整份拒絕。
    /// 18：狀態的 amending（變更狀態）、事件的 amend（變更調和）、欄位的 toleranceField 與 defaultChain（s2f），17 以下帶了整份拒絕。
    /// 19：s2g1 查表、位數來源、被引用鎖、每單位價格、主檔檢查與出廠記錄、唯讀追溯 derive，18 以下帶了整份拒絕。
    /// 20：s2g2 轉換的 header.same、套件明細追溯的 linePick、整合欄位的 derivedFrom；同一整合對同一履約欄位可宣告多個來源（C-11），19 以下帶了新鍵整份拒絕。
    /// 21：s2g4 分錄的 balance、allocation（C-06），效果 claim、release 與其 key、keyFrom、amount、altRatio、onShort，檢查的 severity（C-07），
    ///     整合事件的 activeIsPolicy；20 以下帶了新鍵整份拒絕。
    /// 22：s2g5 明細子表（明細的明細，最多兩層，C-05）、餘額的 suggest（C-06 依序建議）、create 效果的 match 與 as（C-08）；21 以下帶了整份拒絕。
    /// 23：tx1a 稅別與幣別核心：參照欄位的 defaultChain（flagged、onCreateOnly）、fill.map[].convert、refGuard 陣列與布林條件、公式的 ROUNDUP、ROUNDDOWN 與 ROUND 的欄位位數；s2ha 再加頂層 feeds（外部資料來源）；22 以下帶了新鍵整份拒絕。
    /// 24：查表 config.lookup 可以只寫 activeField（只做啟用過濾，#277）；23 以下照舊要求查表模組、條件與取值或候選。
    /// 25：s3b1 頂層 periodLocks（期間鎖定組）；24 以下帶了整份拒絕。
    /// 26：s3b3 報表定義的 subtotals（各層小計）與 topN（前 N 名）；25 以下帶了整份拒絕。
    /// 27：s3b4 報表量值的 window（期間基準）與報表定義的 layout（列結構）；26 以下帶了整份拒絕。
    /// 28：hr1a 欄位 config.fromUser（帶入使用者的部門，HRM 設計 §7.2）；27 以下帶了整份拒絕。
    /// 29：v1 檢視的 display 與 board（記錄看板，階段 5 設計 §6.6）；28 以下帶了整份拒絕。
    /// 30：s3c1 文字欄位 config.pattern（K-10）、事件 lines／chain／lookup（K-01、K-02）、明細公式 {$parent.x}（K-03）、應用程式積木包的 seedRecords（K-12）；29 以下帶了整份拒絕。
    /// 31：hr1b 模組的 subject（資料範圍依據）、權限 scope 的 department／departmentTree、檢視的 mineOnly、
    ///     條件運算子 isMe／userActive（HRM 設計 §8）；30 以下帶了整份拒絕。
    /// 32：s3c3 頂層 traceTotals 與 relation headerTrace（K-04）、自動轉移不寫 lines（表頭條件，K-05）、linePick 的 multiple／match／defaults（K-07）、
    ///     defaultChain 一層的 when（K-08）、轉換明細的 anyOf 與條件的 onEmpty（K-11）；31 以下帶了整份拒絕。
    /// 33：#509 出廠記錄的參照欄位寫 {by, value}（依同積木包目標模組的唯一欄位找出廠記錄）；32 以下帶了整份拒絕。
    /// 34：s3c4 事件 set[].from 的 $self（來源記錄本身的 Id）、整合欄位 derivedFrom 經手選追溯讀夥伴模組的欄位、整合欄位 linePick 的 multiple／match／defaults；33 以下帶了整份拒絕。
    /// 35：s3c5 報表分組與欄分組的帳齡分段（bucket age、ageBreaks，K-06）、headerTrace 欄位的 linePick／derive（K-07 表頭模式）；34 以下帶了整份拒絕。
    /// 36：s4p1 轉換明細的 groupBy（依欄位分組拆單）與 headerFromLines（同組取最小或最大寫到表頭，K-01）；35 以下帶了整份拒絕。
    /// 37：s4p2 結構 structures（K-02）、lockWhenReferenced 的 transitions（K-03）、模組 copy（K-04）、事件效果 each 物件形、trace、sync（K-05）、
    /// 查表 date.orToday 與 value "$id"（C-01 擴充）；36 以下帶了整份拒絕。
    /// 38：gr1 狀態的 editGroups（可修改的群組，K-01）；37 以下帶了整份拒絕。
    /// 39：fl1 欄位 config.editableAfterBooking（入帳後仍可補，F-01）；38 以下帶了整份拒絕。
    /// 40：s4p3 轉換明細的 limit（K-09）、佔用效果的 locksSource 與 claim 的 inUseHint（K-10）；39 以下帶了整份拒絕。
    /// 41：s4p4 計畫 plans（K-06、K-07），整合可以只宣告夥伴（給計畫引用夥伴的餘額）；40 以下帶了 plans 整份拒絕。
    /// 42：ac2r linePick.where 的數字條件（op、value／compareTo，R-01）、linePick.remainingOnly（#531）、頂層 upgradeTogether（R-03）、
    /// 頂層 traceTotals 允許只差 sum 的兩個來源（§5.9）；41 以下帶了整份拒絕。
    /// 43：s4p5 計畫的 net 種類（demand、explode、recycle、per subject、structureField、$origin、帶值的 integration、來源可引用夥伴模組，K-06）與
    /// 整合的 planOutputs（夥伴替計畫加產出）；42 以下帶了整份拒絕。
    /// </summary>
    public const int CurrentFormatVersion = 43;
    public const int MinFormatVersion = 2;

    public List<AppGroup> Groups { get; init; } = Groups ?? [];
    public List<TemplateModule> Modules { get; init; } = Modules ?? [];
    public List<AppFieldAccess> FieldAccess { get; init; } = FieldAccess ?? [];
    public List<AppOptionScope> OptionScopes { get; init; } = OptionScopes ?? [];
    public List<AppPackageReport> Reports { get; init; } = Reports ?? [];
    public List<AppWorkflow> Workflows { get; init; } = Workflows ?? [];
    public List<AppConversion> Conversions { get; init; } = Conversions ?? [];
    public List<AppPrintTemplate> PrintTemplates { get; init; } = PrintTemplates ?? [];
    public List<AppEvent> Events { get; init; } = Events ?? [];
    public List<AppCheck> Checks { get; init; } = Checks ?? [];
    public List<AppLedger> Ledgers { get; init; } = Ledgers ?? [];
    public List<AppIntegrationDecl> Integrations { get; init; } = Integrations ?? [];
    public List<AppContribution> Contributions { get; init; } = Contributions ?? [];
    public List<AppTaskRule> TaskRules { get; init; } = TaskRules ?? [];
    public List<AppApprovalFlow> ApprovalFlows { get; init; } = ApprovalFlows ?? [];

    /// <summary>名稱與非空的保留 section；有值就代表這份套件需要這個版本讀不懂的功能。</summary>
    public IEnumerable<string> UnsupportedSections()
    {
        if (Dashboards is { Count: > 0 }) yield return "dashboards";
    }
}

/// <summary>Kind 是 app（省略時）、master（共用主檔套件，格式 6）或 template（範本套件，格式 6 起）。</summary>
public record AppManifest(
    string Id, string Version, I18nText Name, I18nText? Description, string? Icon, string? Vendor, AppManifestRequires? Requires,
    string? Kind = null)
{
    public const string AppKindName = "app", MasterKindName = "master", TemplateKindName = "template";

    public AppManifestRequires Requires { get; init; } = Requires ?? new AppManifestRequires(null, null);

    public bool IsMaster => Kind == MasterKindName;

    public bool IsTemplate => Kind == TemplateKindName;

    public static string KindNameOf(AppKind kind) => kind switch
    {
        AppKind.Master => MasterKindName,
        AppKind.Template => TemplateKindName,
        _ => AppKindName
    };
}

/// <summary>Masters 是硬相依、自動滿足的共用主檔（格式 6）；形狀同 Apps。</summary>
public record AppManifestRequires(List<AppRequirementData>? Apps, List<string>? Entities, List<AppRequirementData>? Masters = null)
{
    public List<AppRequirementData> Apps { get; init; } = Apps ?? [];
    public List<string> Entities { get; init; } = Entities ?? [];
    public List<AppRequirementData> Masters { get; init; } = Masters ?? [];
}

public record AppRequirementData(string Id, List<string> Modules)
{
    public List<string> Modules { get; init; } = Modules ?? [];
}

/// <summary>Code 是套件內的群組代號；開啟時由管理員決定對應到哪個既有群組、新建或略過。</summary>
public record AppGroup(string Code, I18nText Name);

/// <summary>Field 是限定欄位名 &lt;模組代號&gt;.&lt;欄位代號&gt;；Group 是 groups[].code。</summary>
public record AppFieldAccess(string Field, string Group, FieldAccess Access);

/// <summary>Option 是 &lt;模組代號&gt;.&lt;選項代號&gt;。</summary>
public record AppOptionScope(string Option, List<string> Groups)
{
    public List<string> Groups { get; init; } = Groups ?? [];
}

// ---- 格式 3 的 section。全部用代號：模組代號、限定欄位名 <模組代號>.<欄位代號>、模組內唯一的選項代號、群組代號。 ----

/// <summary>一模組一個狀態機。StatusField 是本模組的欄位代號；Initial 與各狀態的 Option 是該欄位的選項代號。</summary>
public record AppWorkflow(
    string Module, string StatusField, string Initial, List<AppWorkflowState> States, List<AppWorkflowTransition> Transitions)
{
    public List<AppWorkflowState> States { get; init; } = States ?? [];
    public List<AppWorkflowTransition> Transitions { get; init; } = Transitions ?? [];
}

/// <summary>Editable 是格式 8 的可編輯狀態（簽核設計 §9.3）；沒標時保持 null，匯出格式 7 以前的狀態不多出 editable。
/// Cancelled 是格式 13 的取消類狀態（pb1 D-04），同樣只有 true 有意義、false 匯出成省略。
/// Amending 是格式 18 的變更狀態（s2f §4.1）：<c>true</c> 或 <c>{ "reasonRequired": bool }</c>；保留原始 JSON，形狀錯誤由驗證回報，不在反序列化就丟例外。
/// EditGroups 是格式 38 的可修改群組（gr1 §5.3）：groups[].code 清單；沒寫＝不限。開啟時換成群組 Id，全部沒對應時存成空清單（只有系統管理員能改）。</summary>
public record AppWorkflowState(string Option, bool ReadOnly = false, bool? Editable = null, bool? Cancelled = null, bool? LocksDownstream = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? Amending = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<string>? EditGroups = null)
{
    /// <summary>
    /// 可修改群組換成客戶群組 Id（gr1 §5.4）：沒寫回 null；寫了就只留對應到的（去重），全部沒對應時是空清單（不是 null，null 會變成「全部人」）。
    /// 開啟、升級新增狀態、升級預覽的候選共用這一份。
    /// </summary>
    public List<long>? EditGroupIdsOf(Func<string, long?> groupOf) =>
        EditGroups?.Select(groupOf).OfType<long>().Distinct().ToList();

    /// <summary>解析 <see cref="Amending"/>；形狀不對回 (null, false)。null、false 是「不是變更狀態」（null, true）。</summary>
    public (AmendingFlag? Flag, bool Valid) AmendingFlagOf()
    {
        if (Amending is not { } e || e.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return (null, true);
        try { return (e.Deserialize<AmendingFlag?>(), true); }
        catch (JsonException) { return (null, false); }
    }

    /// <summary>設定轉回套件 JSON（null 時省略）。</summary>
    public static JsonElement? AmendingJson(AmendingFlag? flag) => flag is null ? null : JsonSerializer.SerializeToElement(flag);
}

/// <summary>Groups 是 groups[].code；空陣列代表有該模組 Edit 權限的人都可以。Approval 是格式 8 的需簽核設定，不需簽核就省略。</summary>
public record AppWorkflowTransition(string From, string To, List<string> Groups, AppTransitionApproval? Approval = null, AppAutoTransition? Auto = null)
{
    public List<string> Groups { get; init; } = Groups ?? [];
}

/// <summary>NoMatch 是 block（省略時）或 direct；Required 只能是 true（不需簽核就省略整個 approval）。</summary>
public record AppTransitionApproval(bool Required, string? NoMatch);

/// <summary>
/// 格式 16 的自動轉移（s2e 設計 §4.9）：Lines 是本模組的明細模組代號；Field、CompareTo.Field 是限定名 &lt;明細模組&gt;.&lt;欄位&gt;；
/// Match 為 all／any、Op 為 gte／gt；CompareTo 的 Field 與 Value 二擇一。
/// </summary>
public record AppAutoTransition(string? Lines, string? Match, string Field, string Op, AppAutoCompare CompareTo);

/// <summary>自動轉移的比較對象：同一明細的數字欄位（限定名）或常數，二擇一。</summary>
public record AppAutoCompare(string? Field = null, decimal? Value = null);

/// <summary>
/// 單據轉換。Code 就是 Conversion.Key（全站唯一，慣例以應用程式 id 當前綴）。
/// SourceStates 是來源模組狀態欄位的選項代號；Header.SourceField 是目標表頭上的追溯欄位（限定名）。
/// </summary>
public record AppConversion(
    string Code, I18nText Name, bool Active, string Source, string Target, List<string> SourceStates,
    AppConversionHeader Header, AppConversionLines? Lines)
{
    public List<string> SourceStates { get; init; } = SourceStates ?? [];
}

/// <summary>
/// Set 是格式 6 的固定值（只收下拉欄位與選項代號）；沒有時保持 null，匯出格式 5 以前的轉換不多出 set。
/// Same 是格式 20 的表頭一致欄位（s2g2 C-18）：目標表頭的限定欄位名，必須是 Copy 的目的欄位；有值才匯出。
/// </summary>
public record AppConversionHeader(string SourceField, List<AppCopy> Copy, List<AppConversionSet>? Set = null, List<string>? Same = null)
{
    public List<AppCopy> Copy { get; init; } = Copy ?? [];
}

/// <summary>轉換建立目標時寫入的固定值：To 是目標的限定欄位名（可以是主檔符號），Option 是該下拉欄位的選項代號。</summary>
public record AppConversionSet(string To, string Option);

/// <summary>
/// Where 是格式 13 的明細條件（pb1 D-09）；沒有時保持 null，舊格式匯出不多出 where。
/// TolerancePercent 是格式 14 的允許超轉比例（%）；只在建立轉換時套用，比例大於 0 才匯出（超轉容許設計 D-08、D-11）。
/// Fulfills 是格式 15 的扣量履約欄位（來源明細上宣告了 traceTotal 的欄位，s2e §4.5）；有值才匯出。
/// </summary>
public record AppConversionLines(
    string SourceModule, string TargetModule, string SourceLineField, AppCopy Quantity, List<AppCopy> Copy, AppConversionWhere? Where = null,
    decimal? TolerancePercent = null, string? Fulfills = null)
{
    public List<AppCopy> Copy { get; init; } = Copy ?? [];

    /// <summary>格式 22（s2g5 D-109）：轉換時一起複製子表。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public AppConversionSubLines? SubLines { get; init; }

    /// <summary>格式 32（s3c K-11）：任一成立的明細條件。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<AppConversionWhere>? AnyOf { get; init; }

    /// <summary>格式 36（s4p1 K-01）：依欄位分組拆單，1～3 項。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<AppConversionGroup>? GroupBy { get; init; }

    /// <summary>格式 36（s4p1 K-01）：同組各列取最小或最大值寫到目標表頭。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<AppConversionAggregate>? HeaderFromLines { get; init; }

    /// <summary>格式 40（s4p3 K-09）：數量上限檢查的時機，always（沒寫時）或 onConvert；有寫才匯出。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Limit { get; init; }
}

/// <summary>
/// 分組欄位（K-01）：Field 是來源明細的欄位（限定名），或寫了 Via（來源明細的參照欄位）時是它指向模組的欄位（主檔用主檔符號），同 lines.where；
/// To 是目標表頭的欄位（限定名）。Row 為 true 是每列一組，這時其他鍵都不寫。
/// </summary>
public record AppConversionGroup(string? Field = null, string? To = null, string? Via = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Row { get; init; }
}

/// <summary>表頭彙總（K-01）：Fn 是 min 或 max，From 是來源明細欄位、To 是目標表頭欄位（限定名）。</summary>
public record AppConversionAggregate(string Fn, string From, string To);

/// <summary>
/// SourceModule／TargetModule 是來源與目標明細的子表代號；Copy、SourceField 是限定欄位名。
/// Copy 是必填鍵，不正規化成空陣列：省略或 null 要留到格式檢查回錯（fix2 N12）。
/// </summary>
public record AppConversionSubLines(string SourceModule, string TargetModule, List<AppCopy> Copy, string? SourceField = null)
{
    /// <summary>數量對應（fix2 N9）：預填來源量扣掉已轉量；要有 sourceField。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public AppCopy? Quantity { get; init; }
}

/// <summary>
/// 明細條件：Via 是來源明細的參照欄位（限定名，可省略）；Field 是下拉欄位的限定名（省略 Via 時是來源明細的欄位，
/// 否則是 Via 目標模組的欄位，可以是主檔符號如 <c>item/item.itemType</c>）；In 是允許的選項代號（至少一個）。
/// </summary>
public record AppConversionWhere(string? Via, string Field, List<string> In)
{
    public List<string> In { get; init; } = In ?? [];

    /// <summary>格式 32（s3c K-11，只用在轉換明細）：判斷不到時 match 當符合、skip（省略）當不符合。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? OnEmpty { get; init; }
}

/// <summary>
/// 列印範本。Module 是模組代號；Body 的佔位符用<b>欄位代號</b>（不是資料庫鍵）：表頭欄位 <c>{{amount}}</c>，
/// <c>{{#each 明細模組代號}}…{{/each}}</c> 裡的 <c>{{item}}</c> 指明細模組的欄位。系統值 <c>_title</c>、<c>_printedAt</c>、<c>_index</c> 照舊。
/// </summary>
public record AppPrintTemplate(string Module, string Code, I18nText Name, bool Active, string Body);

/// <summary>From、To 都是限定欄位名。</summary>
public record AppCopy(string From, string To);

/// <summary>
/// 報表。Name 是多語名稱（同 Report.NameI18n）：JSON 可以是字串（＝只有繁中）或多語物件，格式 10 起才收繁中以外的語系；
/// 匯出時只有繁中寫字串，和格式 9 以前一字不差（名稱多語設計 §8）。ShareWith 是 groups[].code。
/// </summary>
public record AppPackageReport(
    string Code, [property: JsonConverter(typeof(SectionTextJsonConverter))] I18nText Name, List<string> ShareWith, AppReportDefinition Definition)
{
    public List<string> ShareWith { get; init; } = ShareWith ?? [];
}

/// <summary>
/// ReportDefinition 的代號版：模組用模組代號、欄位用限定欄位名、選項值寫 opt_&lt;選項代號&gt;。
/// 格式 26 起（s3b3）可帶 subtotals（各層小計）與 topN（前 N 名，By 是本報表的量值 Id）；25 以下帶了整份拒絕。
/// </summary>
public record AppReportDefinition(
    int Version, string MainModule, AppReportChild? Child,
    List<AppReportFieldRef> Columns, List<AppReportGroup> Groups, List<AppReportMeasure> Measures,
    List<AppReportFilter> Filters, AppReportFieldRef? PrimaryDateField, DynamicModules.Domain.Reports.ReportDateRange? DateRange,
    List<AppReportSort> Sort, string Viz,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Subtotals = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DynamicModules.Domain.Reports.ReportTopN? TopN = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AppReportLayout? Layout = null)
{
    public List<AppReportFieldRef> Columns { get; init; } = Columns ?? [];
    public List<AppReportGroup> Groups { get; init; } = Groups ?? [];
    public List<AppReportMeasure> Measures { get; init; } = Measures ?? [];
    public List<AppReportFilter> Filters { get; init; } = Filters ?? [];
    public List<AppReportSort> Sort { get; init; } = Sort ?? [];
}

public record AppReportChild(string Module, string LinkField);

/// <summary>Field 是限定欄位名；沿參照帶出標題時為 null。Via 是來源模組上的參照欄位（限定名）。</summary>
public record AppReportFieldRef(string Source, string? Field, string? Via);

/// <summary>AgeBreaks：bucket 是 age 時的帳齡分段界線（格式 35，s3c K-06）。</summary>
public record AppReportGroup(AppReportFieldRef Field, string? Bucket,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] I18nText? BlankLabel = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AppReportFieldRef? DueSoonDays = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<int>? AgeBreaks = null);

/// <summary>Label 是量值名稱（同 ReportMeasure.Label，格式 11 起）：字串（＝只有繁中）或多語物件；沒有就不寫。</summary>
public record AppReportMeasure(
    string Id, string Kind, AppReportFieldRef? Field, AppReportFilter? Condition,
    [property: JsonConverter(typeof(SectionTextJsonConverter)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] I18nText? Label = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DynamicModules.Domain.Reports.ReportWindow? Window = null);

/// <summary>列結構（格式 27，s3b4 設計 §8）的代號版：欄位引用、條件值同報表定義；26 以下帶了整份拒絕。</summary>
public record AppReportLayout(string Kind, AppReportColumnGroup? ColumnGroup, List<AppReportLine> Lines)
{
    public List<AppReportLine> Lines { get; init; } = Lines ?? [];
}

public record AppReportColumnGroup(AppReportFieldRef Field, string? Bucket,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<int>? AgeBreaks = null);

public record AppReportLine(
    string Id, string Type,
    [property: JsonConverter(typeof(SectionTextJsonConverter))] I18nText Label,
    List<AppReportFilter>? Filters, AppReportFieldRef? ValueField, AppReportExpand? Expand, string? Expression,
    bool Negate, int Indent, bool Bold, string? Format, int? Decimals);

public record AppReportExpand(AppReportFieldRef Field, bool HideZero);

public record AppReportFilter(AppReportFieldRef Field, string Op, JsonElement? Value);

/// <summary>Key 是量值 Id，或 {source}:{field}:{via}（field、via 為限定欄位名，空的留空字串）。</summary>
public record AppReportSort(string Key, bool Desc);

// ---- 格式 4 的 section：連動事件、跨記錄檢查、分錄。引用規則同格式 3：模組代號、限定欄位名、模組內唯一的選項代號。 ----

/// <summary>
/// 連動事件。Code 就是 ModuleEvent.Key（全站唯一，慣例以應用程式 id 當前綴）；Source 是來源模組代號。
/// When 是規則條件 JSON，欄位引用寫限定欄位名，選項值寫 opt_&lt;選項代號&gt;。
/// </summary>
public record AppEvent(string Code, I18nText Name, bool Active, string Source, AppEventTrigger Trigger, JsonElement? When, List<AppEffect> Effects)
{
    public List<AppEffect> Effects { get; init; } = Effects ?? [];

    /// <summary>
    /// 格式 21（s2g4 D-45）只在整合事件：啟用開關屬於客戶的業務政策（比照轉換 pb1 D-14）——客戶停用不判整合受阻，調和與恢復不打開它。
    /// 只寫 true；false 等同省略。
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ActiveIsPolicy { get; init; }

    /// <summary>補連動（格式 17，s2e §4.14）：只在整合事件；States 是來源模組的狀態代號。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AppCatchUp? CatchUp { get; init; }

    /// <summary>變更調和（格式 18，s2f §6.1）：只在有一個 create＋each 效果的事件。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AppAmend? Amend { get; init; }
}

/// <summary>
/// 變更調和（s2f §6.1）：UpdateWhen.States 是目標模組的狀態代號；Set 是目標的限定欄位名（效果 set[].to 的子集合）；
/// CancelWhenZero.Field 是來源明細的限定欄位名（夥伴寫夥伴符號）、To 是目標的取消類狀態代號；Notify.Groups 是 groups[].code。
/// </summary>
public record AppAmend(AppAmendWhen UpdateWhen, List<string> Set,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AppAmendCancel? CancelWhenZero = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AppAmendNotify? Notify = null)
{
    public List<string> Set { get; init; } = Set ?? [];

    /// <summary>原始 JSON 有寫 set（缺鍵不能正規化成合法的空集合，s2f 修正輪 1）。</summary>
    [JsonIgnore] public bool SetDeclared { get; init; } = Set is not null;

    /// <summary>格式 21（s2g4 C-12）：resync（佔用效果依新目標量調整）或 ignore（只有釋放效果）；有 mode 時 updateWhen 等鍵都不寫。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Mode { get; init; }

    /// <summary>格式 21：resync 釋放列的 set 覆寫（to 是佔用帳的限定欄位名）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<AppEventSet>? ReleaseSet { get; init; }
}

public record AppAmendWhen(List<string> States)
{
    public List<string> States { get; init; } = States ?? [];

    /// <summary>原始 JSON 有寫 states。</summary>
    [JsonIgnore] public bool StatesDeclared { get; init; } = States is not null;
}

public record AppAmendCancel(string Field, string To);

public record AppAmendNotify(List<string> Groups)
{
    public List<string> Groups { get; init; } = Groups ?? [];
}

public record AppCatchUp([property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<string>? States = null);

/// <summary>From、To 是來源模組狀態機的狀態（選項代號）；Watch 是來源模組的限定欄位名。</summary>
public record AppEventTrigger(string On, List<string>? From, string? To, List<string>? Watch)
{
    /// <summary>格式 21（s2g4 C-10）排程時間 HH:mm（營運時區）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? At { get; init; }

    /// <summary>格式 21 排程的處理順序：來源模組的限定欄位名。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<string>? OrderBy { get; init; }
}

/// <summary>
/// Target、Each 是模組代號；Via 是來源模組上的限定欄位名；OfEvent 是同一份套件的事件代號。
/// 自訂效果（kind = custom）的參數是外掛專屬的，不轉成代號，所以套件不收。
/// </summary>
public record AppEffect(string Code, string Kind, string? Target, string? Each, string? Via, List<AppEventSet>? Set, string? OfEvent, string? OfEffect,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<AppEachWhere>? EachWhere = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OfRecord = null)
{
    public List<AppEventSet> Set { get; init; } = Set ?? [];

    /// <summary>格式 21（s2g4 C-06）佔用、釋放：Key 是目標佔用帳的限定欄位名（指向來源列或來源記錄的參照）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Key { get; init; }

    /// <summary>釋放：來源列上找佔用鍵的參照欄位（side 只能是 line 或 header，field 是限定名）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public AppEventFrom? KeyFrom { get; init; }

    /// <summary>佔用的目標量、釋放的量（公式，欄位寫限定名）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public AppEventFormula? Amount { get; init; }

    /// <summary>佔用：次數量的換算欄位（次數量＝佔用量 ÷ 它）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public AppEventFrom? AltRatio { get; init; }

    /// <summary>佔用：partial（預設）或 reject。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? OnShort { get; init; }

    /// <summary>格式 40（s4p3 K-10）佔用、釋放：寫 false 時事實照記但不讓來源變成已記帳（修改與重算照常，刪除照舊擋）；省略＝true。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? LocksSource { get; init; }

    /// <summary>格式 40（K-10）佔用：還有未釋放的佔用而擋下修改或刪列時，接在核心訊息後面的做法說明（多語，不帶數量）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public I18nText? InUseHint { get; init; }

    /// <summary>格式 22（s2g5 C-08）新增依鍵比對：Fields 是目標模組的限定欄位名，Mode 是 use 或 reject。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public AppEffectMatch? Match { get; init; }

    /// <summary>格式 22（s2g5 C-08）命名結果，後面效果的 set[].from.as 引用。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? As { get; init; }

    /// <summary>格式 30（s3c K-01）建立含明細的記錄：有序的明細樣板，只用在沒有 each 的 create。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<AppEventLine>? Lines { get; init; }

    /// <summary>
    /// 格式 37（s4p2 K-05）：檔案寫 <c>each: { via, lines }</c>，讀進來放在這裡（<see cref="Each"/> 是 null）；
    /// 轉換由 <see cref="AppEffectJsonConverter"/> 負責，檔案裡不能直接寫 eachVia。
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public AppEachVia? EachVia { get; init; }

    /// <summary>格式 37（K-05）：目標明細的追溯欄位（lineTrace，限定欄位名），由這個效果寫入。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Trace { get; init; }

    /// <summary>格式 37（K-05）：依追溯同步目標明細（更新、刪除沒有下游的、新增；追溯空白的列不動）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Sync { get; init; }
}

/// <summary>逐參照記錄的明細（K-05）：Via 是來源上的參照欄位（限定欄位名），Lines 是被參照模組的明細模組代號。</summary>
public record AppEachVia(string Via, string Lines);

/// <summary>
/// 明細樣板（格式 30，s3c K-01）：Module 是目標的明細模組代號；Each 是來源的明細模組代號（省略＝一列）；EachWhere 同效果；
/// SkipIfZero 是目標明細的限定欄位名，全部是 0 或空白時這一列不建。
/// </summary>
public record AppEventLine(string Module, List<AppEventSet> Set,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Each = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<AppEachWhere>? EachWhere = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<string>? SkipIfZero = null);

public record AppEffectMatch(List<string> Fields, string Mode)
{
    /// <summary>格式 22（s2g5 D-108）：reject 時的訊息，{f:&lt;限定欄位名&gt;} 換成比對到的記錄的欄位值；省略用核心的「已有相同的…」。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public I18nText? Message { get; init; }
}

/// <summary>To 是目標模組的限定欄位名；From／Formula／Const 三擇一。公式裡的 {欄位} 寫成 {&lt;模組代號&gt;.&lt;欄位代號&gt;}。</summary>
public record AppEventSet(string To, AppEventFrom? From, AppEventFormula? Formula, JsonElement? Const, bool AllowHiddenSource = false)
{
    /// <summary>格式 30（s3c K-02）：查表取值。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public AppEventLookup? Lookup { get; init; }

    /// <summary>格式 30（s3c K-02）：取值鏈，依序取第一個有值的來源。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<AppEventSource>? Chain { get; init; }
}

/// <summary>取值鏈的一個來源（格式 30）：From、Formula、Const、Lookup 擇一。</summary>
public record AppEventSource(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AppEventFrom? From = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AppEventFormula? Formula = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? Const = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AppEventLookup? Lookup = null);

/// <summary>
/// 事件查表（格式 30，s3c K-02）：Module 是查表模組代號；Match 的 Field、Value、Active 是查表模組的限定欄位名；
/// 0 筆當空值、超過 1 筆 409；Active（布林欄位）有寫時只比對啟用的記錄。AsSystem：以系統身分讀。
/// </summary>
public record AppEventLookup(string Module, List<AppEventLookupMatch> Match, string Value, bool AsSystem = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Active = null);

/// <summary>查表條件：Field 要等於 From（來源的值）或 Const（下拉欄位寫選項代號）。</summary>
public record AppEventLookupMatch(string Field,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AppEventFrom? From = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? Const = null);

/// <summary>
/// Field 寫 <c>$row</c> 時值是目前列的記錄 Id（格式 17，s2e §4.10）。Via（格式 17，§4.11）：side header 時經來源上的參照欄位讀一層，
/// Field 是參照目標模組的欄位。
/// </summary>
public record AppEventFrom(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string Side,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string Field,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Via = null)
{
    /// <summary>格式 22（s2g5 C-08）：前面效果 as 命名的結果；有值時不寫 side、field。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? As { get; init; }
}

/// <summary>逐列條件（格式 17，s2e §4.10）：Via、Field 是限定欄位名（夥伴寫夥伴符號），In 是選項代號，OnEmpty 是 skip（預設）或 fail。</summary>
public record AppEachWhere(string? Via, string Field,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<string>? In,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OnEmpty = null)
{
    /// <summary>格式 22（s2g5）：布林條件，field 是布林欄位、不寫 in；沒有值視同 false。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Is { get; init; }
}

public record AppEventFormula(string Side, string Expr);

/// <summary>跨記錄檢查。Code 就是 ModuleCheck.Key；Module 是被檢查的模組代號，GroupBy、Field、Limit 的欄位都是限定欄位名。</summary>
public record AppCheck(
    string Code, I18nText Name, bool Active, string Module, List<string> GroupBy, string Function, string? Field,
    JsonElement? Where, AppCheckAssert Assert, I18nText Message)
{
    public List<string> GroupBy { get; init; } = GroupBy ?? [];

    /// <summary>格式 21（s2g4 C-07）：warn 或 block；省略是 block，block 匯出成省略。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Severity { get; init; }

    /// <summary>格式 22（s2g5 D-105）：最上層表頭進入指定狀態時才驗。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public AppCheckOnEnter? OnEnter { get; init; }
}

/// <summary>Status、AsOf 是最上層表頭的限定欄位名；States 是狀態欄位的選項代號。</summary>
public record AppCheckOnEnter(string Status, List<string> States)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? AsOf { get; init; }

    /// <summary>表頭條件（列表篩選格式，欄位寫表頭的限定欄位名）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? When { get; init; }
}

public record AppCheckAssert(string Op, AppCheckLimit Limit);

public record AppCheckLimit(decimal? Const, string? Field, string? Via);

/// <summary>出廠記錄：Module 是本積木包的模組代號；Values 的鍵是欄位代號，下拉值寫選項代號，參照欄位（格式 33 起）寫 {by, value}。</summary>
public record AppSeedRecord(string Module, System.Text.Json.Nodes.JsonObject Values);

/// <summary>
/// 外部資料來源（格式 23，tx1a §8.8）：把來源 <see cref="Provider"/> 輸出的欄位依 <see cref="Map"/> 寫進本套件的模組 <see cref="Module"/>，
/// 依 <see cref="Key"/>（目標欄位代號）新增或更新。Map 的鍵是目標欄位代號，值是來源欄位名（字串），或
/// { value?, lookup?, multiply? }：lookup 依值找本套件模組的記錄（「模組.欄位」或「套件 id/模組.欄位」）、multiply 乘上 lookup 到的記錄的數字欄位。
/// Base 選填：本位幣所在（flagged 是布林旗標欄位、value 是代碼欄位），來源只提供某一種本位幣的報價時用來比對。
/// </summary>
/// <summary>期間鎖定組（格式 25，s3b 設計 §9.1）：群組寫套件群組代號；開啟時鎖定日空白。</summary>
public record AppPeriodLock(
    string Code, I18nText Name, List<AppPeriodLockMember> Members, List<string>? LockGroups = null, List<string>? UnlockGroups = null,
    bool AllowOpenRecords = false)
{
    public List<AppPeriodLockMember> Members { get; init; } = Members ?? [];
    public List<string> LockGroups { get; init; } = LockGroups ?? [];
    public List<string> UnlockGroups { get; init; } = UnlockGroups ?? [];
}

/// <summary>成員：本套件的模組代號、該模組的日期或日期時間欄位代號、未完成狀態（狀態欄位的選項代號）。</summary>
public record AppPeriodLockMember(string Module, string DateField, List<string>? OpenStates = null)
{
    public List<string> OpenStates { get; init; } = OpenStates ?? [];
}

public record AppFeed(string Code, string Provider, string Module, List<string> Key, Dictionary<string, JsonElement> Map, AppFeedBase? Base = null)
{
    public List<string> Key { get; init; } = Key ?? [];
    public Dictionary<string, JsonElement> Map { get; init; } = Map ?? [];
}

/// <summary>本位幣所在：Flagged 是布林欄位（為是的那一筆是本位幣），Value 是同模組的代碼欄位。</summary>
public record AppFeedBase(string Flagged, string Value);

/// <summary>分錄設定。ReversalField、Negate、Swap 都是限定欄位名。</summary>
public record AppLedger(string Module, string ReversalField, List<string> Negate, List<List<string>> Swap)
{
    public List<string> Negate { get; init; } = Negate ?? [];
    public List<List<string>> Swap { get; init; } = Swap ?? [];

    /// <summary>格式 21（s2g4 C-06）：這本分錄的餘額宣告。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public AppLedgerBalance? Balance { get; init; }

    /// <summary>格式 21（s2g4 C-06）：這本分錄對另一本分錄餘額的佔用宣告。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public AppLedgerAllocation? Allocation { get; init; }
}

/// <summary>餘額：Qty、Dims 是本分錄的限定欄位名；Unit 是主維度目標模組的參照欄位（可用主檔符號）；Exclude 是排除條件。</summary>
public record AppLedgerBalance(string Qty, List<string> Dims, List<AppLedgerExclude>? Exclude = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Unit = null)
{
    public List<string> Dims { get; init; } = Dims ?? [];
    public List<AppLedgerExclude> Exclude { get; init; } = Exclude ?? [];

    /// <summary>格式 22（s2g5 C-06）依序建議的排序鍵。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public AppLedgerSuggest? Suggest { get; init; }
}

public record AppLedgerSuggest(List<AppLedgerSuggestKey> Order)
{
    /// <summary>格式 22（s2g5 §10.4）存檔時自動分配的子表。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<AppLedgerFill>? Fill { get; init; }
}

/// <summary>
/// 自動分配：Dim、Qty 是子表欄位（限定名），Need 是子表所屬明細列的數字欄位，Dims 是餘額前面維度的值來源（明細列或表頭的參照欄位，依序），
/// When 全部成立才填（欄位等於 eq，布林或 opt_&lt;選項代號&gt;），Negate 時需要量與寫入數量取相反數。
/// </summary>
public record AppLedgerFill(string Dim, string Qty, string Need, List<string> Dims,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<AppLedgerFillWhen>? When = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Negate = false);

public record AppLedgerFillWhen(string Field, JsonElement Eq);

/// <summary>Via 是本分錄的維度欄位、Field 是它指向模組的欄位（限定名）；Desc 為 true 時遞減；OnlyIf 不成立的候選這個鍵當成空值。</summary>
public record AppLedgerSuggestKey(string Via, string Field,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Desc = false)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public AppLedgerOnlyIf? OnlyIf { get; init; }
}

/// <summary>成立前提（格式 22）：Ref 是維度指向模組的參照欄位（限定名）、Field 是 Ref 指向模組的欄位（限定名，可為主檔符號）、Eq 是比較值。</summary>
public record AppLedgerOnlyIf(string Ref, string Field, JsonElement Eq);

/// <summary>
/// 排除條件：Via 是本分錄的維度欄位（限定名），Field 是它指向模組的欄位（限定名），Eq 是比較值（布林或 opt_&lt;選項代號&gt;）；
/// 格式 22 起可改寫 Before: "today"（日期欄位早於今天就排除，不寫 Eq）。
/// </summary>
public record AppLedgerExclude(string Code, I18nText Name, bool Active, string Via, string Field,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] JsonElement Eq)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Before { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public AppLedgerOnlyIf? OnlyIf { get; init; }
    /// <summary>格式 22（最終審查 F前2）：只配 Before；Ref 是目標模組的參照欄位、Field 是它指向模組的數字欄位（限定名）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public AppLedgerSoonDays? SoonDays { get; init; }
}

public record AppLedgerSoonDays(string Ref, string Field);

/// <summary>佔用：Of 是本套件的餘額分錄模組代號；Qty、Dims、Alt 是本分錄的限定欄位名；Guard 是寫入後守衛。</summary>
public record AppLedgerAllocation(string Of, string Qty, List<string> Dims, AppLedgerGuard Guard,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Alt = null)
{
    public List<string> Dims { get; init; } = Dims ?? [];
}

/// <summary>守衛等級：warn 或 block。</summary>
public record AppLedgerGuard(string Severity);

// ---- 格式 5 的 section：整合（可選相依）。擁有者只加欄位、事件、檢查，夥伴從不被修改。 ----

/// <summary>
/// 整合宣告。Code 在擁有者套件內唯一。With 是夥伴；OnPartnerClosed 是 skip（預設）或 block。
/// 符號：擁有者的模組與欄位照舊，夥伴的以 &lt;應用程式 id&gt;/ 開頭（模組 inventory/move、欄位 inventory/move.qty）。
/// </summary>
/// <summary>
/// Conversions 是格式 13 的整合轉換（pb1 D-03、D-15）：來源是夥伴、目標是擁有者，元素格式同 conversions[]；
/// 沒有時保持 null，舊格式匯出不多出 conversions。讀取一律用 <c>Conversions ?? []</c>。
/// BlockWhenSet 是格式 20 起的守衛：列本整合新增的欄位（&lt;模組&gt;.&lt;欄位&gt;）；整合沒在運作時，會觸發正向連動而這些欄位有值的寫入回 409，
/// 沒有值的照常寫入（連動本來就用不到）。沒有時保持 null。
/// PlanOutputs 是格式 43 起替夥伴的計畫加的產出（s4p5 K-06）：單據的擁有者仍是本積木包。沒有時保持 null。
/// </summary>
public record AppIntegrationDecl(
    string Code, I18nText Name, List<AppIntegrationPartner> With, string? OnPartnerClosed,
    List<AppIntegrationField>? Fields, List<AppEvent>? Events, List<AppCheck>? Checks, List<AppConversion>? Conversions = null,
    List<AppTraceTotal>? TraceTotals = null, List<string>? BlockWhenSet = null)
{
    public List<AppIntegrationPartner> With { get; init; } = With ?? [];
    public List<AppIntegrationField> Fields { get; init; } = Fields ?? [];
    public List<AppEvent> Events { get; init; } = Events ?? [];
    public List<AppCheck> Checks { get; init; } = Checks ?? [];
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<AppPlanOutput>? PlanOutputs { get; init; }
}

/// <summary>
/// 整合宣告的履約來源（格式 15，s2e §4.4）：Target 是夥伴符號 &lt;積木包 id&gt;/&lt;模組&gt;.&lt;履約欄位&gt;；Module 是本積木包的來源模組；
/// Trace 是本整合新增的 lineTrace 欄位（&lt;模組&gt;.&lt;欄位&gt;）；Sum 是來源模組的數字欄位；States 是計入的狀態選項代號（省略＝非取消類）。
/// </summary>
public record AppTraceTotal(string Target, string Module, string Trace, string Sum, List<string>? States = null, AppConversionWhere? Where = null);

public record AppIntegrationPartner(string Id, List<string> Modules)
{
    public List<string> Modules { get; init; } = Modules ?? [];
}

/// <summary>加到擁有者模組的欄位。Block 是該模組既有區塊的代號；Config 同模組欄位的 config（refTarget 可帶 app），沒寫就是空的設定。</summary>
public record AppIntegrationField(string Module, string Block, string Code, FieldType Type, I18nText Label, JsonElement Config)
{
    private static readonly JsonElement EmptyObject = JsonDocument.Parse("{}").RootElement.Clone();

    // 沒有這個鍵時的預設值寫不出去（序列化會丟例外），開啟積木包就變成 500（#578）
    public JsonElement Config { get; init; } = Config.ValueKind == JsonValueKind.Undefined ? EmptyObject : Config;
}

// ---- 格式 6 的 section：在共用主檔的模組上加自己的區塊與欄位。 ----

/// <summary>
/// 貢獻：Master 是 requires.masters 的主檔 id，Module 是該主檔標 extensible 的模組代號，同一個（主檔, 模組）至多一筆。
/// Fields 同模組欄位的格式（不得必填、型別有限制）；Permissions 的群組與 FieldAccess 的欄位都只能是本套件的，
/// FieldAccess.Field 寫主檔符號 &lt;主檔 id&gt;/&lt;模組代號&gt;.&lt;本貢獻的欄位代號&gt;。
/// </summary>
public record AppContribution(
    string Master, string Module, AppContributionBlock Block, List<TemplateField> Fields,
    List<TemplatePermission>? Permissions, List<AppFieldAccess>? FieldAccess)
{
    public List<TemplateField> Fields { get; init; } = Fields ?? [];
    public List<TemplatePermission> Permissions { get; init; } = Permissions ?? [];
    public List<AppFieldAccess> FieldAccess { get; init; } = FieldAccess ?? [];
}

/// <summary>貢獻者在主檔模組裡的專屬區塊。</summary>
public record AppContributionBlock(string Code, I18nText Name);

// ---- 格式 7 的 section：任務規則（任務管理設計 §5.8）。 ----

/// <summary>
/// 任務規則。Code 就是 TaskRule.Key（全站唯一，慣例以應用程式 id 當前綴）。Module 是本套件的模組代號，
/// 或主檔符號 &lt;主檔 id&gt;/&lt;模組代號&gt;（必須列在 requires.masters）；欄位都用限定欄位名（主檔模組上用主檔符號）。
/// Repeat 是 once（省略時）或 everyTime。When 是規則條件 JSON，寫法同連動事件。
/// </summary>
public record AppTaskRule(string Code, I18nText Name, bool Active, string Module, string? Repeat, AppTaskTrigger Trigger, JsonElement? When, List<AppTaskRuleTask> Tasks)
{
    public const string Once = "once", EveryTime = "everyTime";

    public List<AppTaskRuleTask> Tasks { get; init; } = Tasks ?? [];
}

/// <summary>Field 是限定欄位名（只用在 onFieldBecomes）；Value 是 opt_&lt;選項代號&gt;（下拉）或 true／false（是非）。</summary>
public record AppTaskTrigger(string On, string? Field, JsonElement? Value);

/// <summary>Assignee 是人員欄位的限定欄位名；Due 不給代表沒有到期日。</summary>
public record AppTaskRuleTask(string Code, I18nText Title, I18nText? Description, string Assignee, AppTaskDue? Due, JsonElement? When);

/// <summary>Field 是日期或日期時間欄位的限定欄位名；OffsetDays 正數往後、負數往前。</summary>
public record AppTaskDue(string Field, int OffsetDays);

// ---- 格式 8、9 的 section：簽核流程（簽核設計 §14、流程圖設計 §13 第 5 點）。形狀與 DefinitionJson 相同，引用寫代號。 ----

/// <summary>
/// 簽核流程。Code 就是 ApprovalFlow.Key（全站唯一，慣例以應用程式 id 當前綴）；Module 是本套件的獨立模組代號，
/// To、RejectTo 是該模組狀態機的選項代號；When 是規則條件 JSON，欄位寫同模組的限定欄位名。Shape 必填：
/// 格式 8 只收 sequence（Stages），格式 9 只收 graph（Nodes、Edges）。讀進來的 sequence 由 <see cref="AppApprovalFlowCodec.AsGraph"/> 轉成 graph。
/// </summary>
public record AppApprovalFlow(
    string Code, I18nText Name, bool Active, string Module, string To, int Priority, string Shape,
    JsonElement? When, string? RejectTo, AppApproverSource? FallbackApprovers, List<AppApprovalStage>? Stages,
    List<AppApprovalNode>? Nodes = null, List<AppApprovalEdge>? Edges = null);

/// <summary>關卡；EditableFields 是同模組的限定欄位名。OnEmpty 省略時是 fallback。</summary>
public record AppApprovalStage(
    string Code, I18nText Name, JsonElement? When, AppApproverSource Approvers, string Mode,
    List<string>? EditableFields, int? DueHours, string? OnEmpty);

/// <summary>套件只收 group、manager、userField、initiatorPick；Groups、CandidateGroups 是 groups[].code，Field 是限定欄位名。</summary>
public record AppApproverSource(string Source, List<string>? Groups, int? Level, string? Field, List<string>? CandidateGroups, int? Min, int? Max);

/// <summary>
/// 流程圖節點（格式 9，對齊 DefinitionJson 的 nodes，流程圖設計 §7.2）；依 Kind 使用其中的屬性。
/// EditableFields 是限定欄位名；Recipients 只收 group、initiator、initiatorManager（§12.1：套件不收具體使用者）；
/// Template 的欄位佔位符寫 {f:&lt;限定欄位名&gt;}。版面（LayoutJson）不進套件（§7.5）。
/// </summary>
public record AppApprovalNode(
    string Id, string Kind, I18nText? Name = null, JsonElement? When = null, AppApproverSource? Approvers = null, string? Mode = null,
    List<string>? EditableFields = null, int? DueHours = null, string? OnEmpty = null, string? ForkId = null,
    List<AppNotifyRecipient>? Recipients = null, AppNotifyTemplate? Template = null);

/// <summary>流程圖連線（§7.4）；When、Order、Default 只用在條件節點的出線，When 的欄位寫限定欄位名。</summary>
public record AppApprovalEdge(string Id, string From, string To, I18nText? Label = null, JsonElement? When = null, int? Order = null, bool? Default = null);

/// <summary>通知收件人：Groups 是 groups[].code（kind = group），Level 是主管層數（kind = initiatorManager，省略時第 1 層）。</summary>
public record AppNotifyRecipient(string Kind, List<string>? Groups = null, int? Level = null);

/// <summary>通知範本；內文選填。</summary>
public record AppNotifyTemplate(I18nText Title, I18nText? Body = null);

/// <summary>
/// 結構（格式 37，s4p2 K-02）：表頭模組 Module 的一筆是一個版本，產出 Output（參照）、底數 Base、生效日 Date、狀態 Status（Active 是生效狀態的選項代號）、
/// 版本標籤 Label；明細模組 Lines 的每一列是一個元件 Component（參照，和 Output 指向同一個模組）、用量 Qty（每底數）、損耗率 Scrap（%，選填）、單位 Unit（選填，只顯示）。
/// 欄位都寫限定欄位名（模組代號.欄位代號）。
/// </summary>
public record AppStructure(
    string Code, string Module, string Output, string Base, string Date, AppStructureStatus Status, string Lines, string Component, string Qty)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Label { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Scrap { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Unit { get; init; }
}

/// <summary>結構的狀態：Field 是表頭的下拉欄位（限定欄位名），Active 是生效狀態的選項代號。</summary>
public record AppStructureStatus(string Field, List<string> Active);

/// <summary>
/// 計畫（格式 41，s4p4 K-06）：對象 Subject 的每一筆拿供給合計和門檻 Threshold 比，低於門檻就依批量 Lot 算出建議量，照 Outputs 建單據，
/// 結果寫進 RunLog 的兩個模組。Kind 是 reorder（低於門檻補到門檻），或格式 43 起的 net（需求 Demand 減供給 Supply，缺的依 Explode 的結構逐層展開）。
/// Threshold、Lot 只給 reorder 用；Demand、Explode、Recycle 只給 net 用。欄位都寫限定欄位名，主檔的帶主檔前綴（item/item.reorderMin）。
/// 條件（Where、When）是一般條件，欄位只能是對象上的欄位、可以省略模組前綴，選項值寫 opt_&lt;選項代號&gt;。
/// </summary>
public record AppPlan(
    string Code, I18nText Name, string Kind, AppPlanSubject Subject,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Threshold,
    List<AppPlanSource> Supply, List<AppPlanOutput> Outputs, AppPlanRunLog RunLog)
{
    public List<AppPlanSource> Supply { get; init; } = Supply ?? [];
    public List<AppPlanOutput> Outputs { get; init; } = Outputs ?? [];

    /// <summary>手動執行的按鈕文字與執行前的說明（四語）；沒寫就用平台的通用文字。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public I18nText? Action { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public I18nText? Hint { get; init; }
    /// <summary>格式 43 起：說明文件的 https 網址，執行前的說明後面給一個連結；沒寫就不顯示。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Guide { get; init; }
    /// <summary>批量欄位：填了大於 0 的值時，建議量是它的最小整數倍；沒宣告或空白就補到剛好。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Lot { get; init; }
    /// <summary>要產出、但沒有任何產出的 when 成立時用哪個結果；取第一個成立的，最後一項不寫 when（保底）。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<AppPlanOtherwise>? Otherwise { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AppPlanSchedule? Schedule { get; init; }
    /// <summary>需求來源；形狀同供給，可多帶需求日與來源記錄。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<AppPlanSource>? Demand { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AppPlanExplode? Explode { get; init; }
    /// <summary>重跑前回收先前沒人動過的產出。要人確認，所以不能和 Schedule 一起宣告。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? Recycle { get; init; }
}

/// <summary>逐層展開：Structure 是本積木包的結構代號，When 是哪些對象要展開（沒寫就都展開）。</summary>
public record AppPlanExplode(string Structure)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? When { get; init; }
}

/// <summary>計畫的對象：Module 是模組代號或主檔符號（item/item）。</summary>
public record AppPlanSubject(string Module)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Where { get; init; }
}

/// <summary>
/// 計畫的一個數量來源。單據來源：Module 的每一列用 Subject（參照欄位）歸到對象、加總 Qty，只計入表頭狀態在 HeaderStates 的（沒有表頭時是自己的狀態）。
/// 餘額來源：Balance 是餘額帳的模組（夥伴的帶前綴 inventory/move），Measure 是 onHand（現有）或 available（可用）。
/// Integration 是這個來源屬於哪個整合；Required 表示夥伴沒開時整個計畫不能執行。
/// Date、Origin 只給需求用：Date 依序取第一個有值的日期欄位，Origin 依序取第一個有值的來源記錄；所屬表頭的欄位寫 $parent.&lt;欄位&gt;。
/// </summary>
public record AppPlanSource(string Code)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Module { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Subject { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Qty { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? HeaderStates { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Balance { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Measure { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Integration { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? Required { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Date { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<AppPlanOrigin>? Origin { get; init; }
}

/// <summary>需求的來源記錄：Field 是參照欄位，或 $parent.$id（所屬表頭本身）；Integration 的夥伴沒開時略過這一項。</summary>
public record AppPlanOrigin(string Field)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Integration { get; init; }
}

/// <summary>
/// 執行紀錄：表頭模組 Module、明細模組 Lines、唯一可以手改的 Note（表頭的文字欄位）；Results 把核心的結果代碼、說明代碼與自訂代碼對到
/// 明細 Columns.Result、Columns.Notes 的選項代號；Rows 是列出哪些對象（belowMin＝餘額低於門檻的，算不出數量的也列；demand＝有需求、需求算不出或上層不完整的）。
/// </summary>
public record AppPlanRunLog(
    string Module, string Lines, string Note, string Rows, AppPlanRunHeader Header, AppPlanRunColumns Columns, Dictionary<string, string> Results);

/// <summary>
/// 執行紀錄表頭的欄位：狀態、失敗原因、觸發方式、執行日、開始與結束時間、檢查／低於門檻／建議的項數、產出張數、產出單號。
/// Below 只給 reorder 用。Counts 是各產出的建議項數（產出代碼 → 欄位；夥伴的寫 夥伴/代碼），Recycled 是回收張數，都只給 net 用。
/// </summary>
public record AppPlanRunHeader(
    AppPlanRunStatus Status, string Reason, AppPlanRunTrigger Trigger, string Date, string StartedAt, string FinishedAt,
    string Checked,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Below,
    string Suggested, string OutputCount, string Outputs)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? Counts { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Recycled { get; init; }
}

public record AppPlanRunStatus(string Field, string Succeeded, string Failed);

public record AppPlanRunTrigger(string Field, string Manual, string Scheduled);

/// <summary>
/// 執行紀錄明細的欄位；Supply 是來源代碼 → 欄位。Lot、Unit、UnitQty 要和計畫的 lot、產出的 unit 一起有或一起沒有。
/// Threshold 只給 reorder 用；Level（層）、Demand（總需求）、Net（淨需求）、Date（需求日）只給 net 用。
/// Copy 把對象上的值照抄一份（選單欄位抄成選項文字，寫進文字欄位），看紀錄時不必點進對象。
/// </summary>
public record AppPlanRunColumns(
    string Subject,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Threshold,
    Dictionary<string, string> Supply, string Total, string Qty, string Result, string Notes, string Output)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Lot { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Unit { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? UnitQty { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Level { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Demand { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Net { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Date { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<AppPlanSet>? Copy { get; init; }
}

/// <summary>
/// 計畫的產出：Target 是單據表頭模組。Per = run 是每次執行一張、每個對象在 Lines 明細模組一列，Set 帶表頭、LineSet 帶明細；
/// Per = subject（格式 43）是每個對象一張、沒有 Lines，值都由 Set 帶。Overflow = split 時超過單張列數上限就分張，先依 OrderBy（對象上的欄位）排序再切。
/// StructureField 是目標上記住結構版本的參照欄位：存檔後核對和計算用的是同一個版本。Plan 只在整合的 planOutputs 用，寫 夥伴/計畫代碼。
/// </summary>
public record AppPlanOutput(
    string Code, string Target,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Lines,
    string Per,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] List<AppPlanSet>? LineSet)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? When { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<AppPlanSet>? Set { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AppPlanUnit? Unit { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? OrderBy { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Overflow { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? StructureField { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Plan { get; init; }
}

/// <summary>
/// 帶值：From 是對象上的欄位，或 $subject（對象本身）、$qty（建議數量）、$unit（建議單位）、$date（reorder 是執行日、net 是需求日）、
/// $origin（net：全部需求都來自同一筆記錄時的那一筆）。Integration 的夥伴沒開時不帶這一項（目標欄位是整合加的）。
/// </summary>
public record AppPlanSet(string To, string From)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Integration { get; init; }
}

/// <summary>
/// 產出單位：Field 是對象上的產出單位、Fallback 是基準單位；Decimals、Active 是單位主檔的小數位與啟用欄位；Ratio 查換算明細。
/// </summary>
public record AppPlanUnit(string Field, string Fallback, string Decimals, string Active, AppPlanRatio Ratio);

/// <summary>換算明細的查表：Match 要有對象（eq $subject）與單位（eq $unit）各一條，Value 是比率、Active 是啟用欄位。</summary>
public record AppPlanRatio(string Module, List<AppPlanMatch> Match, string Value, string Active)
{
    public List<AppPlanMatch> Match { get; init; } = Match ?? [];
}

public record AppPlanMatch(string Field, string Eq);

public record AppPlanOtherwise(string Result)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? When { get; init; }
}

/// <summary>出廠的排程時間（HH:mm）。啟用與執行身分是客戶的設定：Active 只能省略或寫 false，RunAs 只能省略或寫空白。</summary>
public record AppPlanSchedule(string Time)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? Active { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RunAs { get; init; }
}

/// <summary>一組升級時要一起套用的項目（格式 42，R-03）。</summary>
public record AppUpgradeTogether(List<string> Items);
