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

    /// <summary>ETag 用的版本：表頭 Version 接上每個明細模組的 Version（依 Key 排序），以 . 串接；不序列化。</summary>
    [JsonIgnore]
    public string ETagVersion { get; init; } = Version.ToString();

    /// <summary>有效權限的雜湊，只給 ETag 用，不序列化。</summary>
    [JsonIgnore]
    public string PermHash { get; init; } = "";
}

/// <summary>狀態機：狀態值是 opt_&lt;id&gt;；Transitions 只列目前使用者能做的轉移（預覽為全部）。前端只用來縮小選項，後端另外強制。</summary>
public record SchemaWorkflow(string StatusFieldKey, string InitialState, List<SchemaWorkflowState> States, List<SchemaWorkflowTransition> Transitions);

/// <summary>Amending：變更狀態（s2f §4.1），AmendReasonRequired：進入時要填變更原因。</summary>
public record SchemaWorkflowState(string Value, bool ReadOnly, bool Amending = false, bool AmendReasonRequired = false);

/// <param name="Approval">這條轉移需要送出簽核（簽核設計 §15；ETag 納入）。</param>
public record SchemaWorkflowTransition(string From, string To, bool Approval = false);

public record SchemaPermissions(bool Read, bool Add, bool Edit, bool Delete, bool PrintExport, bool Pricing);

/// <summary>表頭 schema 內的明細模組：欄位已攤平、排除表頭欄位，規則是明細模組自己的。</summary>
public record SchemaDetail(
    string ModuleKey, I18nText Name, long ParentFieldId, string ParentFieldKey, string? TitleFieldKey,
    List<SchemaField> Fields, List<SchemaRule> Rules);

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
    bool? ParentOptional = null, LookupSelfInfo? LookupSelf = null);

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
