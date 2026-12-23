using System.Text.Json;
using System.Text.Json.Serialization;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Domain.Entities.Dynamic;

/// <summary>
/// 連動事件定義：來源模組的記錄寫入時（新增、修改、狀態轉移），在同一個交易內新增或更新其他模組的記錄。
/// 不含任何業務名詞；情境完全由定義決定。設計見 docs/superpowers/specs/2026-11-08-events-ledger-design.md §4。
/// </summary>
public class ModuleEvent : AuditableEntity
{
    public long Id { get; set; }
    public string Key { get; set; } = "";
    public I18nText NameI18n { get; set; } = new();
    public long SourceModuleId { get; set; }
    public bool Active { get; set; } = true;
    public EventDefinition Definition { get; set; } = new();
}

/// <summary>When 是規則條件 JSON（ConditionParser／ConditionEvaluator），對寫入後的來源值求值；null 代表無條件。</summary>
public record EventDefinition(EventTrigger Trigger, JsonElement? When, List<EventEffect> Effects)
{
    public EventDefinition() : this(new EventTrigger("create", null, null, null), null, []) { }

    /// <summary>補連動（s2e §4.14）：有這個鍵的整合事件才能對漏掉的來源記錄人工補建；null 是不可補。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EventCatchUp? CatchUp { get; init; }

    /// <summary>變更調和（s2f §6.1）：來源在變更狀態改了之後，這個事件已建出的目標怎麼跟；null 是不支援變更。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EventAmend? Amend { get; init; }
}

/// <summary>
/// 變更調和（s2f §6.1）：UpdateWhenStates 是目標狀態（選項 Id），在這些狀態才自動調整；SetFieldIds 是要重新套用的目標欄位（效果 set[].to 的子集合）；
/// CancelWhenZero 是來源明細數量欄位變 0 時轉到的取消狀態；NotifyGroupIds 是不能自動調整時通知的權限群組。
/// </summary>
public record EventAmend(List<long> UpdateWhenStates, List<long> SetFieldIds,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] EventAmendCancel? CancelWhenZero = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<long>? NotifyGroupIds = null)
{
    /// <summary>佔用效果的變更調和（s2g4 C-12）：再確認時把每個鍵的佔用調到新的目標量。</summary>
    public const string ResyncMode = "resync";
    /// <summary>只有釋放效果的事件：事實不需調和（s2g4 C-12）。</summary>
    public const string IgnoreMode = "ignore";

    /// <summary>null 是 s2f 的逐列新增調和（updateWhen／set／cancelWhenZero）；resync、ignore 時那些鍵都是空的。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Mode { get; init; }

    /// <summary>resync 釋放時寫入佔用帳的 set 覆寫（例：類型＝釋放）；其餘欄位沿用佔用效果的 set。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<EventSet>? ReleaseSet { get; init; }
}

/// <summary>FieldId：來源明細的數量欄位；ToState：目標的取消類狀態（選項 Id）。</summary>
public record EventAmendCancel(long FieldId, long ToState);

/// <summary>States：可補的來源狀態（選項 Id）；null 時 transition 觸發預設為 [ToState]，其他觸發不限狀態。</summary>
public record EventCatchUp([property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<long>? States = null);

/// <summary>
/// On：create、update、transition、action（s2g4 C-09：記錄頁按鈕）、schedule（s2g4 C-10：每天排程）。
/// FromStates 空代表任一狀態（action、schedule 是記錄目前要在的狀態）；Watch 空代表任一欄位。
/// </summary>
public record EventTrigger(string On, List<long>? FromStates, long? ToState, List<long>? Watch)
{
    public const string ActionOn = "action", ScheduleOn = "schedule";

    /// <summary>排程：營運時區每天的時間（HH:mm），之後第一次檢查時執行；業務政策，設計器可改。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? At { get; init; }

    /// <summary>排程：依這些來源欄位遞增處理，同值再依進入目前狀態的時間、再依記錄 Id。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<long>? OrderBy { get; init; }

    /// <summary>不由寫入觸發（手動動作、排程）。</summary>
    [JsonIgnore] public bool IsManual => On is ActionOn or ScheduleOn;
}

/// <summary>
/// Kind：create、update、reverse、custom、claim、release（s2g4）。Each：來源的明細模組代號；Via：來源上指向目標的參照欄位（update）；
/// OfEvent／OfEffect：reverse 要沖銷哪個事件效果新增的分錄；Handler／Args：custom 的擴充點。
/// EachWhere（s2e §4.10）：有 Each 的 create 逐列篩選，依序判斷、全部成立才建、前一項不成立就不再判斷。
/// OfRecordFieldId（s2e §4.6）：reverse 改查這個參照欄位（指向來源模組自己）所指原記錄的事實，新事實記在本記錄、ItemKey 是被沖的原目標。
/// </summary>
public record EventEffect(
    string Code, string Kind, string? TargetModuleKey, string? Each, long? Via, List<EventSet>? Set,
    string? OfEvent, string? OfEffect, string? Handler, JsonElement? Args,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<EventEachWhere>? EachWhere = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? OfRecordFieldId = null)
{
    public const string ClaimKind = "claim", ReleaseKind = "release";
    public const string OnShortPartial = "partial", OnShortReject = "reject";

    /// <summary>佔用、釋放（s2g4 C-06）：目標佔用帳上指向來源列（有 each）或來源記錄的參照欄位，核心自動寫入。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? KeyFieldId { get; init; }

    /// <summary>釋放：由來源列的這個參照欄位找佔用的鍵（例：下游明細列上指向上游明細列的追溯欄位）；null 是來源列或記錄本身。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public EventFrom? KeyFrom { get; init; }

    /// <summary>佔用的目標量、釋放的量（佔用帳數量單位）；釋放省略＝全部釋放。可讀履約欄位（是當下的計算，不是複製）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public EventFormula? Amount { get; init; }

    /// <summary>佔用：次數量＝佔用量 ÷ 這個欄位的值（例：換算率）；佔用帳沒有次數量時不用。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public EventFrom? AltRatio { get; init; }

    /// <summary>佔用：可用量不足時 partial（部分佔用，預設）或 reject（409 擋下）。業務政策，設計器可改。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? OnShort { get; init; }

    [JsonIgnore] public bool IsAllocationKind => Kind is ClaimKind or ReleaseKind;

    /// <summary>
    /// 佔用不鎖來源（s4p3 K-10）：只有 claim、release 能寫；null 與 true 是現行（事實讓來源變成已記帳）。
    /// false 時事實照寫，但在事實上記下不鎖，之後的修改與重算照常（刪除照舊看全部事實）；配 AllocationSourceInUse 守衛。
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? LocksSource { get; init; }

    /// <summary>這個效果寫的事實要不要鎖來源（沒寫當 true）。</summary>
    [JsonIgnore] public bool FactLocksSource => LocksSource != false;

    /// <summary>佔用（K-10）：還有未釋放的佔用而擋下修改或刪列時，接在核心訊息後面的做法說明（套件提供，四語，不帶數量）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public I18nText? InUseHint { get; init; }

    /// <summary>新增依鍵比對（s2g5 C-08）：只用在 create。依目標欄位（值取自本效果的 set）找現有未刪除記錄。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public EventMatch? Match { get; init; }

    /// <summary>命名結果（s2g5 C-08）：只用在 create。後面效果的 set[].from.As 引用這個名稱，值是新建或比對到的記錄 Id。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? As { get; init; }

    /// <summary>
    /// 建立含明細的記錄（s3c K-01）：只用在沒有 each 的 create。有序的樣板清單，每個樣板建目標明細模組的一列，
    /// 或有 Each 時逐來源明細各建一列；表頭與明細在同一個請求寫入。
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<EventLineTemplate>? Lines { get; init; }

    /// <summary>
    /// 逐參照記錄的明細（s4p2 K-05）：來源上的這個參照欄位指向的記錄，逐它的明細模組 <see cref="EachViaLines"/> 的列處理；
    /// 目標（<see cref="EventEffect.TargetModuleKey"/>）是來源自己的明細模組。有它時 <see cref="EventEffect.Each"/> 是 null。
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? EachViaFieldId { get; init; }

    /// <summary>被參照記錄的明細模組鍵（K-05）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? EachViaLines { get; init; }

    /// <summary>目標明細上的追溯欄位（lineTrace，指向 <see cref="EachViaLines"/>），由這個效果寫入（K-05）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? TraceFieldId { get; init; }

    /// <summary>
    /// 依追溯同步（K-05）：目標明細中追溯有值的列依追溯比對——還在的更新 set 的欄位、不在的刪除（有下游引用的保留）、新的新增；
    /// 追溯空白的列（手加）不動。不寫事實。
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool Sync { get; init; }
}

/// <summary>
/// K-01 的明細樣板：ModuleKey 是目標的明細模組；Each 是來源的明細模組（null＝一列，取表頭的值）；EachWhere 同效果的逐列條件；
/// SkipIfZero 是目標明細欄位，全部是 0 或空白時這一列不建；Set 的 To 是目標明細欄位。
/// </summary>
public record EventLineTemplate(string ModuleKey, string? Each, List<EventSet> Set,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<EventEachWhere>? EachWhere = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<long>? SkipIfZero = null);

/// <summary>新增依鍵比對（s2g5 C-08）：FieldIds 是目標模組的欄位；Mode 是 use（用現有的、不新建）或 reject（409 MatchExists）。</summary>
public record EventMatch(List<long> FieldIds, string Mode)
{
    public const string Use = "use", Reject = "reject";

    /// <summary>
    /// reject 時的訊息（s2g5 D-108，可省略）：積木包或設計者提供，{f:&lt;欄位 Id&gt;} 換成比對到的那筆記錄的欄位值（參照欄位換成被參照記錄的標題）；
    /// 省略時用核心的 MatchExists。
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DynamicModules.Domain.ValueObjects.I18nText? Message { get; init; }
}

/// <summary>
/// 逐列條件（pb1 D-09 的明細條件加 OnEmpty）：ViaFieldId 是明細上的參照欄位（null＝條件欄位就在明細上），FieldId 是下拉欄位，OptionIds 是符合的選項。
/// OnEmpty：skip（預設，判斷不到當不符合）或 fail（判斷不到整個事件失敗）。
/// </summary>
public record EventEachWhere(long? ViaFieldId, long FieldId, List<long> OptionIds,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OnEmpty = null)
{
    public const string Skip = "skip", Fail = "fail";
    [JsonIgnore] public bool FailsOnEmpty => OnEmpty == Fail;

    /// <summary>布林條件（s2g5）：有值時 FieldId 是布林欄位、OptionIds 為空，欄位值等於它才符合；沒有值的布林欄位視同 false。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Is { get; init; }
}

/// <summary>
/// 值來源擇一：From（複製）、Formula（公式）、Const（常數）、Lookup（查表，s3c K-02）、Chain（取值鏈，s3c K-02：依序取第一個有值的來源）。
/// AllowHiddenSource：明確允許複製被隱藏的來源欄位。
/// </summary>
public record EventSet(long To, EventFrom? From, EventFormula? Formula, JsonElement? Const, bool AllowHiddenSource)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public EventLookup? Lookup { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<EventSource>? Chain { get; init; }
}

/// <summary>取值鏈的一個來源（s3c K-02）：From、Formula、Const、Lookup 擇一。</summary>
public record EventSource(EventFrom? From, EventFormula? Formula, JsonElement? Const, EventLookup? Lookup);

/// <summary>
/// 事件查表（s3c K-02）：在 ModuleKey 模組找 Match 全部符合的一筆，取 ValueFieldId 的值。0 筆當空值、超過 1 筆 409（fail closed）；
/// ActiveFieldId（布林）有值時只比對啟用的記錄。AsSystem：以系統身分讀，不看操作者的讀取權。
/// </summary>
public record EventLookup(string ModuleKey, List<EventLookupMatch> Match, long ValueFieldId, bool AsSystem,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? ActiveFieldId = null);

/// <summary>查表條件：查表模組的 FieldId 要等於 From（來源的值）或 Const。</summary>
public record EventLookupMatch(long FieldId, EventFrom? From, JsonElement? Const);

/// <summary>
/// Side：header 或 line（line 只能用在有 Each 的 create）。Row（s2e §4.10 的 $row）：值是目前列的記錄 Id，FieldId 為 0，
/// 只能寫到指向 Each 模組的明細追溯欄位；Side 為 header 時（套件寫 <c>$self</c>，s3c 設計 §6.5，格式 34）值是來源記錄本身的 Id，
/// 只能用在新增效果（含明細樣板）、寫到指向來源模組的一般參照。ViaFieldId（s2e §4.11）：side header 時經來源上的這個參照欄位讀一層（系統讀取），
/// FieldId 是參照目標模組的欄位；參照空白或目標已刪除時值為空。
/// </summary>
public record EventFrom(string Side, long FieldId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Row = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? ViaFieldId = null)
{
    public const string RowSymbol = "$row";

    /// <summary>來源記錄本身的 Id（格式 34）；內部表示為 Side header 的 Row。</summary>
    public const string SelfSymbol = "$self";

    /// <summary>前面效果以 As 命名的結果記錄 Id（s2g5 C-08）；有值時 Side、FieldId 不用（有 each 時取同一列的結果）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? As { get; init; }
}

public record EventFormula(string Side, string Expr);

/// <summary>事件效果新增或沖銷的事實；唯一索引保證同一事件對同一來源最多生效一次。</summary>
public class EventFact
{
    public long Id { get; set; }
    public string EventKey { get; set; } = "";
    public string EffectCode { get; set; } = "";
    public long SourceRecordId { get; set; }
    public long ItemKey { get; set; }
    public long TargetRecordId { get; set; }
    public string OperationId { get; set; } = "";
    public DateTime CreatedTime { get; set; }

    /// <summary>
    /// 這筆事實讓來源變成已記帳（s4p3 K-10）：寫入當時依效果的 locksSource 記下，之後改效果設定不影響既有事實。
    /// 修改與重算只看 true 的事實；刪除照舊看全部事實。
    /// </summary>
    public bool LocksSource { get; set; } = true;
}
