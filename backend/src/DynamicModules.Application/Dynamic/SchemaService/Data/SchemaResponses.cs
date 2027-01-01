using System.Text.Json;
using System.Text.Json.Serialization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.SchemaService.Data;

/// <summary>Ledger：不可修改的分錄模組，修改與刪除權限同時被壓成 false。ReadOnly：模組所屬應用程式已關閉。Permissions 的新增、修改、刪除同時被壓成 false，前端照權限就會藏起按鈕。
/// HasTitleTemplate：標題由樣板組成，列表的標題欄叫「標題」，依標題欄位排序就是依組好的標題排序。
/// ApprovalEnabled：狀態機有需簽核的轉移，清單頁才提供「簽核中」系統篩選（簽核設計 §13.4.1）；與使用者能不能做那條轉移無關。</summary>
public record ModuleSchemaResponse(
    string Key, string ProgramCode, I18nText Name, string? Icon, string? TitleFieldKey, int Version, List<SchemaBlock> Blocks,
    SchemaPermissions Permissions, List<SchemaRule> Rules,
    ModuleKind Kind, string? HostEntityKey, List<SchemaDetail>? Details = null, SchemaWorkflow? Workflow = null, bool ReadOnly = false,
    bool Ledger = false, bool HasTitleTemplate = false, bool TasksEnabled = true, bool ApprovalEnabled = false)
{
    /// <summary>佔用帳（s2g4 C-06）：清單頁提供可用量報表的入口。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Allocation { get; init; }

    /// <summary>記錄頁顯示「複製」（s4p2 K-04）：模組開了 copy、讀者有讀取與新增權、模組沒有關閉。後端複製時另外強制。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CanCopy { get; init; }

    /// <summary>以這個模組為表頭的結構代號（s4p2 K-02）：記錄頁顯示「多層展開」分頁；讀者看不到結構用到的欄位時不列。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Structures { get; init; }

    /// <summary>有外部資料來源（feeds）寫入這個模組（txh）：清單頁固定多一個「修改者」欄，看得出哪些記錄是自動更新寫的。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool FeedTarget { get; init; }

    /// <summary>已鎖定的期間（s3b 設計 §11）：表單依此在依據欄位下方即時提示；沒有鎖定時省略。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<PeriodLockService.PeriodLockSchemaDto>? PeriodLocks { get; init; }

    /// <summary>計畫的執行紀錄（s4p4 K-06）：新增＝執行，只有備註可以填；明細與其他欄位由計畫寫入。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SchemaPlanRun? Plan { get; init; }

    /// <summary>ETag 用的版本：表頭 Version 接上每個明細模組的 Version（依 Key 排序），以 . 串接；不序列化。</summary>
    [JsonIgnore]
    public string ETagVersion { get; init; } = Version.ToString();

    /// <summary>有效權限的雜湊，只給 ETag 用，不序列化。</summary>
    [JsonIgnore]
    public string PermHash { get; init; } = "";
}

/// <param name="NoteFieldKey">唯一可以手改的欄位；宣告失效時 null（什麼都不能填）。</param>
/// <param name="Action">手動執行的按鈕文字；<paramref name="Hint"/> 是執行前的說明。套件沒寫就省略，前端用通用文字。</param>
/// <param name="PrimaryKeys">畫面窄時結果明細要留著的欄位，其餘收進展開區。</param>
public record SchemaPlanRun(string? NoteFieldKey, I18nText? Action, I18nText? Hint, List<string> PrimaryKeys)
{
    public const string On = "on", Off = "off", Changed = "changed";

    /// <summary>排程狀態：開、關、因內容變更被關掉；沒宣告排程時省略。只給狀態，執行身分與時間只在系統管理員的設定頁。</summary>
    public string? Schedule { get; init; }
    /// <summary>說明文件的網址（https）；套件沒寫就省略。</summary>
    public string? Guide { get; init; }
}

/// <summary>狀態機：狀態值是 opt_&lt;id&gt;；Transitions 只列目前使用者能做的轉移（預覽為全部）。前端只用來縮小選項，後端另外強制。</summary>
public record SchemaWorkflow(string StatusFieldKey, string InitialState, List<SchemaWorkflowState> States, List<SchemaWorkflowTransition> Transitions);

/// <summary>Amending：變更狀態（s2f §4.1），AmendReasonRequired：進入時要填變更原因。</summary>
/// <summary>Cancelled：取消類狀態（fl1 I-07 B'）；唯讀但不是取消類的狀態仍可補入帳後仍可補的欄位，前端據此開「編輯」。</summary>
public record SchemaWorkflowState(string Value, bool ReadOnly, bool Amending = false, bool AmendReasonRequired = false, bool Cancelled = false);

/// <param name="Approval">這條轉移需要送出簽核（簽核設計 §15；ETag 納入）。</param>
public record SchemaWorkflowTransition(string From, string To, bool Approval = false);

public record SchemaPermissions(bool Read, bool Add, bool Edit, bool Delete, bool PrintExport, bool Pricing);

/// <summary>表頭 schema 內的明細模組：欄位已攤平、排除表頭欄位，規則是明細模組自己的。</summary>
public record SchemaDetail(
    string ModuleKey, I18nText Name, long ParentFieldId, string ParentFieldKey, string? TitleFieldKey,
    List<SchemaField> Fields, List<SchemaRule> Rules)
{
    /// <summary>
    /// 子表（s2g5 C-05，D-92）：這個明細模組底下的明細模組，只在第一層明細帶（最多兩層）；權限以根表頭解析（D-113），
    /// 欄位例外取自子表模組。沒有子表或都看不到時省略。
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<SchemaDetail>? Details { get; init; }

    /// <summary>子表的分配描述（只在子表帶）：由既有定義推得，推不出來或用到的欄位看不到時省略。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SchemaSubLineAllocation? Allocation { get; init; }
}

/// <summary>
/// 子表的分配描述（s2g5 C-05、C-06，前端子表分配抽屜用）：
/// SumFieldKey 是明細上彙總本子表數量的欄位（sum、無條件）；QtyFieldKey 是被彙總的子表數量欄位；
/// NeedFieldKey 是明細上的應分配量：啟用中的檢查宣告「明細的 SumFieldKey 合計等於本列的某欄位」時才有。
/// </summary>
public record SchemaSubLineAllocation(string SumFieldKey, string QtyFieldKey, string? NeedFieldKey)
{
    /// <summary>依序建議的呼叫方式；推不出來時省略。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SchemaSubLineSuggest? Suggest { get; init; }
}

/// <summary>
/// 依序建議（C-06 `GET balances/{BalanceModuleKey}/suggest`）：Dims 是餘額維度扣掉最後一個，依序從明細列（line）或表頭（header）的欄位取值；
/// TargetFieldKey 是子表上對應最後一個維度的參照欄位（建議列的記錄填進這裡，空白＝沒有該維度的餘額）。
/// 來源：啟用中、以本子表為 each 的 create 效果，目標是宣告了 suggest 的餘額帳，維度全部由 set 的 from 對應。
/// </summary>
public record SchemaSubLineSuggest(string BalanceModuleKey, List<SchemaSuggestDim> Dims, string TargetFieldKey);

/// <param name="Side">line（所屬明細列）或 header（最上層表頭）。</param>
public record SchemaSuggestDim(string Side, string FieldKey);

public record SchemaBlock(long Id, I18nText Label, bool Collapsed, int Columns, List<SchemaField> Fields);

/// <param name="LockedBy">凍結的貢獻欄位（貢獻者應用程式已關閉，共用主檔設計 §7）：屬於哪個應用程式；其他欄位是 null。</param>
/// <param name="ToleranceFallbackPercent">
/// 只在被 toleranceField 指到的容許比例欄位有值：這一列比例空白時退回的轉換比例（s2f §8.3，前端顯示上限用，不另算）。
/// </param>
public record SchemaField(
    long Id, string Key, FieldType Type, I18nText Label, FieldConfig Config, List<SchemaOption> Options,
    SchemaReference? Reference = null, SchemaLock? LockedBy = null, decimal? ToleranceFallbackPercent = null);

/// <summary>欄位凍結的原因：所屬應用程式的 id 與名稱。</summary>
public record SchemaLock(string AppKey, I18nText AppName);

/// <summary>
/// 參照欄位的目標資訊；網址相對於 API 根路徑。LightUrl 列出全部可讀的目標（篩選條件用）；
/// PickUrl 只在欄位有目標狀態守衛或上層過濾時有值，填寫表單的挑選器用它，只列符合條件的目標。
/// Parent 只在欄位有上層過濾、而且上層欄位呼叫端看得到時有值：表單看它監聽上層、帶 parentValue 與清空本欄。
/// LinePick 是可手選的明細追溯（s2e §4.3）：PickUrl 指向 fields/{id}/line-options，回應的列是 id、label、fields。
/// </summary>
public record SchemaReference(
    string Kind, string Key, I18nText Name, string LightUrl, string? PickUrl = null, SchemaParent? Parent = null, bool? LinePick = null,
    bool? ParentOptional = null, LookupSelfInfo? LookupSelf = null, LinePickInfo? Pick = null);

/// <summary>
/// 可手選追溯的挑選設定（s3c K-07）：Multiple 一次挑多列；Match 是挑選時要帶的本單值（Field 是欄位鍵，Scope 為 header 時是表頭欄位，
/// 否則是同一列），前端以 match.&lt;Field&gt;=值 帶給 PickUrl。
/// </summary>
public record LinePickInfo(bool Multiple, List<SchemaParent> Match);

/// <summary>
/// $self 查表（候選來自本筆自己的明細列）：前端用 DetailKey 明細各列的 CandidateField 值（加上本筆 BaselineField 的值）組挑選器的
/// ids 或 excludeIds。欄位都是 Field.Key。
/// </summary>
public record LookupSelfInfo(string DetailKey, string CandidateField, string? BaselineField, string? ActiveField, bool Except);

/// <summary>上層欄位的鍵與名稱；Scope 為 header 時是表頭模組的欄位，否則是同一筆（同一列）的欄位。</summary>
public record SchemaParent(string Field, string? Scope, I18nText Label);

/// <summary>給前端即時預覽的規則；Options 是 opt_&lt;id&gt;，只在 OptionFilter 有值。</summary>
public record SchemaRule(RuleKind Kind, JsonElement Condition, List<string> Targets, List<string> Options, I18nText? Message);

public record SchemaOption(string Value, I18nText Label, string? Color, bool Active);

/// <summary>Closed：所屬應用程式已關閉，仍可進入查閱，前端放在「已關閉的應用程式」分組。</summary>
/// <summary>Section 是選單分區的多語系文字；前端以繁中值分組（不同應用程式的同名分區合成一組）。</summary>
/// <summary>AppName 是模組所屬積木包的名稱，自己設計的模組是 null；前端只在同名模組旁顯示它（導覽首頁設計 §2）。</summary>
public record MenuItem(string Key, I18nText Name, string? Icon, I18nText? Section, bool Closed = false, I18nText? AppName = null);

public static class SchemaETag
{
    /// <summary>schema 的 ETag，含雙引號，如 "order-v3-1a2b3c4d"；換人或改權限 permHash 就變。</summary>
    // 程序實例標記：Demo 每次部署重建資料庫時版本號會重複，帶上它讓重啟前的瀏覽器快取一定失效。
    public static readonly string Instance = Guid.NewGuid().ToString("N")[..8];

    public static string For(string key, string version, string permHash) => $"\"{key}-v{version}-{permHash}-{Instance}\"";
}
