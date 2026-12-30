using System.Text.Json;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Domain.ValueObjects;

/// <summary>欄位設定；依欄位型別使用其中的屬性。</summary>
public record FieldConfig
{
    public bool Required { get; init; }
    public bool ReadOnly { get; init; }
    public int? MaxLength { get; init; }
    public int? Precision { get; init; }
    public int? Scale { get; init; }
    public JsonElement? DefaultValue { get; init; }
    /// <summary>date：新增記錄沒提供值時帶 IBusinessTime.Today；不能和 DefaultValue 同時設定。</summary>
    public bool DefaultToday { get; init; }

    /// <summary>明細模組的欄位：新增列沒提供值時，帶表頭這個欄位（Field.Id）這次存檔後的值。</summary>
    public long? ParentDefaultFieldId { get; init; }

    /// <summary>表單上佔滿整列；null 依型別預設（textarea 佔滿，其他不佔滿）。</summary>
    public bool? FullWidth { get; init; }

    public bool ShowInList { get; init; }
    public bool IsFilterable { get; init; }
    public bool IsSortable { get; init; }

    /// <summary>formula：公式運算式。</summary>
    public string? Formula { get; init; }

    /// <summary>formula：結果型別 number、currency、date。</summary>
    public string? ResultType { get; init; }

    /// <summary>autonumber：編號格式，如 REP-{yyyyMM}-{0000}。</summary>
    public string? Format { get; init; }

    /// <summary>reference：參照目標；建立後不能更改。</summary>
    public ReferenceTarget? RefTarget { get; init; }

    /// <summary>reference：被參照記錄刪除時的處理；null 視同 restrict。只能用在 module 目標。</summary>
    public ReferenceOnDelete? OnDelete { get; init; }

    /// <summary>reference：lookup 或 detail；null 視同 lookup。建立後不能更改。</summary>
    public ReferenceRelation? Relation { get; init; }

    /// <summary>autonumber：編號範圍；"parent" 表示在表頭內編號（明細模組用）。</summary>
    public string? Scope { get; init; }

    /// <summary>rollup：彙總設定。</summary>
    public RollupConfig? Rollup { get; init; }

    /// <summary>reference：選了目標記錄後，把目標的欄位值帶進本筆（快照，之後不跟著目標變）。</summary>
    public FillConfig? Fill { get; init; }

    /// <summary>
    /// reference：目標記錄必須通過全部條件（下拉欄位屬於指定選項，或布林欄位等於指定值），才能在建立或改選時填入（只擋有變動的值，不擋目標之後的狀態變化）。
    /// JSON 是單一物件（一個下拉條件，舊格式）或陣列（tx1a）。
    /// </summary>
    [System.Text.Json.Serialization.JsonConverter(typeof(RefGuardListJsonConverter))]
    public List<RefGuardConfig>? RefGuard { get; init; }

    /// <summary>reference：上層過濾。只能選「比對欄位的值＝本單上層欄位的值」的目標記錄；挑選清單與存檔都檢查。</summary>
    public ParentFilterConfig? ParentFilter { get; init; }

    /// <summary>reference（relation lineTrace）：可手選的明細追溯（s2e 設計 §4.3）；只能由積木包或整合宣告。</summary>
    public LinePickConfig? LinePick { get; init; }

    /// <summary>reference（有 LinePick）：由追溯列推得本模組欄位（From：追溯列模組的欄位；To：本模組欄位）。</summary>
    public List<FillMapping>? Derive { get; init; }

    /// <summary>
    /// reference（唯讀 lineTrace、沒有 LinePick）：隨同模組另一個可手選追溯推得（s2g2，整合欄位用）：TraceFieldId 那個追溯欄位改值時，
    /// 本欄位寫入追溯列的 FieldId 欄位值；追溯清空時一起清空；追溯沒變時本欄位不能改（同 derive 的鎖）。
    /// </summary>
    public DerivedFromConfig? DerivedFrom { get; init; }

    /// <summary>decimal（明細模組、唯讀）：履約欄位（s2e 設計 §4.4），值由夥伴整合宣告的來源推算。</summary>
    public TraceTotalConfig? TraceTotal { get; init; }

    /// <summary>數字欄位（上限依據的數量）：逐列容許比例欄位（s2f 設計 §8.2），同模組的百分比欄位；空白時守衛退回轉換或履約的比例。</summary>
    public long? ToleranceFieldId { get; init; }

    /// <summary>依序取第一個有值的來源帶入本欄位（s2f 設計 §8.1）；語意同 fill 的 default 模式（快照，鏈上參照改了才重新求值）。</summary>
    public List<DefaultChainLink>? DefaultChain { get; init; }

    /// <summary>記錄被引用後本欄位不能改（s2g1 C-04）；只能由積木包宣告。</summary>
    public LockWhenReferencedConfig? LockWhenReferenced { get; init; }

    /// <summary>查表（s2g1 C-01）：從另一個模組的列取值或限定候選；只能由積木包宣告。</summary>
    public LookupConfig? Lookup { get; init; }

    /// <summary>位數來源（s2g1 C-02）：小數位數依另一個整數欄位決定；只能由積木包宣告。</summary>
    public ScaleFromConfig? ScaleFrom { get; init; }

    /// <summary>每單位價格（s2g1 C-03）：本欄位是依同模組某個比例欄位計價的單價；比例改變時單價依比例換算。只能由積木包宣告。</summary>
    public long? PerUnitOfFieldId { get; init; }

    /// <summary>
    /// 帶入使用者的部門（HRM 設計 §7.2，H-05）：部門參照欄位依同模組某個使用者欄位帶出那個人的核心部門；follow 跟著組織異動、唯讀，
    /// snapshot 只在新增時帶、之後可改。只能由積木包宣告。
    /// </summary>
    public FromUserConfig? FromUser { get; init; }

    /// <summary>text：格式樣式（s3c K-10，.NET Regex、整個值都要符合，見 <see cref="Text.TextPattern"/>）；新寫入或改過的值才檢查。</summary>
    public string? Pattern { get; init; }

    /// <summary>
    /// 入帳後仍可補（fl1 F-01）：記錄已記帳（產生過連動記錄）後，這個表頭欄位照樣可以改，其他欄位照舊鎖住。
    /// 資格（不是計算欄位、不是任何連動或計算的輸入）由 <c>AnnotationEligibility</c> 守。false 不寫出（舊格式套件與匯出不多出這個鍵）。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool EditableAfterBooking { get; init; }
}

/// <summary><see cref="FieldConfig.FromUser"/>：FieldId 是同模組的使用者欄位；Mode 是 follow 或 snapshot。</summary>
public record FromUserConfig(long FieldId, string Mode)
{
    public const string Follow = "follow";
    public const string Snapshot = "snapshot";
    public static readonly IReadOnlySet<string> Modes = new HashSet<string>(StringComparer.Ordinal) { Follow, Snapshot };
    [System.Text.Json.Serialization.JsonIgnore] public bool IsFollow => Mode == Follow;
}

/// <summary>
/// 帶值鏈的一層，三種擇一：RefFieldId 是本模組（Parent 為 true 時是表頭模組）的參照欄位、FieldId 是參照目標模組的欄位；Lookup 查表；
/// FlaggedFieldId 是本欄位參照的目標模組的布林欄位，取該欄位為是、而且通過本欄位參照守衛的唯一一筆（沒有或不只一筆當成沒有值，格式 23）。
/// AsSystem：以系統身分讀來源（不看操作者的讀取權），只用在唯讀欄位的系統快照（格式 22）。
/// OnCreateOnly：只在新增記錄時求值，更新時這一層當成沒有值（格式 23）。
/// </summary>
public record DefaultChainLink(long RefFieldId, bool Parent, long FieldId, LookupConfig? Lookup = null, bool AsSystem = false,
    long? FlaggedFieldId = null, bool OnCreateOnly = false, DefaultChainWhen? When = null)
{
    /// <summary>定義上引用到的欄位（停用、刪除守衛用）。</summary>
    public IEnumerable<long> FieldIds() => (Lookup?.FieldIds() ?? (FlaggedFieldId is { } flagged ? [flagged] : [RefFieldId, FieldId]))
        .Concat(When is { } w ? [w.FieldId] : []);
}

/// <summary>
/// 帶值鏈一層的條件（s3c K-08，格式 32）：FieldId 是本模組（Parent 時是表頭）的布林欄位（Eq：值要是明確的 true／false 且等於它；沒有值、null 都不成立，eq:false 也一樣）
/// 或下拉欄位（OptionIds：值在其中）。不成立時這一層當成沒有值，往下一層。
/// </summary>
public record DefaultChainWhen(long FieldId, bool Parent, bool? Eq = null, List<long>? OptionIds = null);

/// <summary>
/// 位數來源（欄位 Id 版）。FieldId 是整數欄位：本筆、表頭（Parent），或經參照讀取（Via：第一層是本模組參照欄位，Parent 時是表頭的參照欄位；
/// 第二層是它指向模組的參照欄位）。Reject 只用在公式：超過位數擋下而不是取位。
/// </summary>
public record ScaleFromConfig(long FieldId, bool Parent, List<long>? Via, bool Reject)
{
    /// <summary>本模組裡決定位數的欄位（不含表頭）：值變了要重驗。</summary>
    public long? OwnFieldId => Parent ? null : Via is { Count: > 0 } ? Via[0] : FieldId;

    public IEnumerable<long> FieldIds() => (Via ?? []).Append(FieldId);
}

/// <summary>
/// 查表設定（欄位 Id 版）。Match：查表列要符合的條件；Date：取日期不晚於指定欄位的最新一列；ValueFieldId：取值欄位；
/// CandidateFieldId：候選欄位；Baseline：基準值或固定候選；ActiveFieldId：目標模組的啟用欄位；Except：候選改成「扣掉符合列的值」；
/// AsSystem：取值不看操作者的讀取權。
/// 只做啟用過濾（格式 24）時只有 ActiveFieldId，ModuleId 是 0、Match 是空的。
/// </summary>
public record LookupConfig(
    long ModuleId, List<LookupMatchItem> Match, LookupDate? Date, long? ValueFieldId, long? CandidateFieldId, LookupBaseline? Baseline,
    long? ActiveFieldId, bool Except, bool AsSystem)
{
    /// <summary>套件寫 value: "$id"（s4p2 C-01 擴充）：取查到那一列記錄本身的 Id，本欄位要是指向查表模組的參照；存成 ValueFieldId = 0。</summary>
    public const string SelfValue = "$id";
    public const long SelfValueFieldId = 0;

    /// <summary>取值是查到那一列本身的 Id（<see cref="SelfValue"/>）。</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool ValueIsSelf => ValueFieldId == SelfValueFieldId;

    /// <summary>只做啟用過濾：沒有查表模組、條件、取值與候選，只有目標模組的啟用欄位。</summary>
    public bool OnlyActive() =>
        this is { ModuleId: 0, Match.Count: 0, Date: null, ValueFieldId: null, CandidateFieldId: null, Baseline: null,
            ActiveFieldId: not null, Except: false, AsSystem: false };

    /// <summary>會限制本欄位能選哪些記錄（下拉過濾與存檔驗證）：有候選，或只做啟用過濾。</summary>
    public bool LimitsTargets() => CandidateFieldId is not null || OnlyActive();

    /// <summary>本模組（不含表頭）被這個查表引用的欄位：這些值變了就要重新求值或重驗。</summary>
    public IEnumerable<long> OwnFieldIds()
    {
        foreach (var m in Match)
            if (m is { EqFieldId: { } eq, EqParent: false }) yield return eq;
        if (Date is { Parent: false } date) yield return date.OnOrBeforeFieldId;
        if (Baseline is { } b)
        {
            yield return b.RefFieldId ?? b.FieldId;
            if (b.OnFieldId is { } on) yield return on;
        }
    }

    /// <summary>定義上引用到的所有欄位（停用、刪除守衛用）。</summary>
    public IEnumerable<long> FieldIds() =>
        OwnFieldIds()
            .Concat(Match.Select(m => m.FieldId)).Concat(Match.Where(m => m is { EqFieldId: not null, EqParent: true }).Select(m => m.EqFieldId!.Value))
            .Concat(Date is { } d ? [d.FieldId, d.OnOrBeforeFieldId] : [])
            .Concat(new[] { ValueFieldId, CandidateFieldId, ActiveFieldId, Baseline?.FieldId }.OfType<long>())
            .Distinct();
}

/// <summary>FieldId：查表模組的欄位；右邊三擇一：本模組（EqParent 時是表頭）欄位、<c>$self</c>（本筆 Id）、常數。</summary>
public record LookupMatchItem(long FieldId, long? EqFieldId, string? EqSpecial, bool EqParent, JsonElement? Const)
{
    public const string Self = "$self";
}

/// <summary>OrToday（s4p2 C-01 擴充）：OnOrBefore 欄位空白時以今天（營運時區）選，而不是查不到。</summary>
public record LookupDate(long FieldId, long OnOrBeforeFieldId, bool Parent)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool OrToday { get; init; }
}

/// <summary>RefFieldId 有值時 FieldId 是它指向模組的欄位，否則 FieldId 是本模組欄位；Value、OnFieldId 只給取值模式。</summary>
public record LookupBaseline(long? RefFieldId, long FieldId, JsonElement? Value, long? OnFieldId);

/// <summary>
/// 可手選的明細追溯。HeaderGuard：追溯列表頭模組的下拉欄位與允許選項；Where：追溯列條件（同轉換明細條件，判斷不到當不符合）；
/// PickerFieldIds：挑選清單多顯示的追溯列模組欄位。
/// </summary>
/// <summary>隨追溯推得（s2g2）：TraceFieldId 是同模組可手選追溯欄位，FieldId 是追溯列模組的欄位。</summary>
public record DerivedFromConfig(long TraceFieldId, long FieldId);

/// <summary>
/// 可手選明細追溯。s3c K-07 起：Multiple 一次挑多列（只用在明細模組，前端每列建一筆）；Match 挑選條件比對本單（候選列或其表頭的 FieldId
/// 要等於本列或本單表頭的 EqFieldId，本單沒有值時沒有候選）；Defaults 選入時帶入本列欄位的預設值（From 是追溯列欄位，To 是本模組欄位，同型別、可改）。
/// </summary>
public record LinePickConfig(RefGuardConfig? HeaderGuard, ConversionLineWhere? Where, List<long>? PickerFieldIds = null,
    bool Multiple = false, List<LinePickMatch>? Match = null, List<FillMapping>? Defaults = null,
    // #531：已無可轉量的來源列不列在挑選清單（和轉換可轉量同一份計算）；只影響清單，存檔檢查照舊
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool RemainingOnly = false);

/// <summary>挑選條件（s3c K-07）：FieldId 在追溯列模組或其表頭；EqFieldId 在本模組或本模組的表頭。</summary>
public record LinePickMatch(long FieldId, long EqFieldId);

/// <summary>
/// 履約欄位。Manual：baseline（沒有適用的 Active 來源時可人工記基準量）或 none；MaxFieldId／MinFieldId：同明細模組的數字欄位；
/// Accepts：接受哪些積木包的哪個整合當來源。
/// </summary>
public record TraceTotalConfig(string Manual, long? MaxFieldId, long? MinFieldId, List<TraceTotalAccept> Accepts)
{
    /// <summary>s3c K-04 起可省略（只接受同積木包的頂層 traceTotals）；省略時是空清單。</summary>
    public List<TraceTotalAccept> Accepts { get; init; } = Accepts ?? [];

    public const string Baseline = "baseline";
    public const string None = "none";
    public bool AllowsBaseline => Manual == Baseline;
}

public record TraceTotalAccept(string App, string Integration);

/// <summary>
/// 守衛條件。FieldId：目標模組的下拉欄位 Id 與 OptionIds（允許的選項 Id，至少一個），或布林欄位 Id 與 Eq（必須等於的值，OptionIds 空）。
/// 布林欄位沒有值視同否。
/// </summary>
public record RefGuardConfig(long FieldId, List<long> OptionIds, bool? Eq = null)
{
    public bool IsBoolean => Eq is not null;
}

/// <summary>refGuard 讀寫物件（一個下拉條件）或陣列；只有一個下拉條件時仍寫成物件，維持既有資料與匯出的形狀。</summary>
public sealed class RefGuardListJsonConverter : System.Text.Json.Serialization.JsonConverter<List<RefGuardConfig>>
{
    public override List<RefGuardConfig>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.StartObject)
            return [JsonSerializer.Deserialize<RefGuardConfig>(ref reader, options)!];
        if (reader.TokenType != JsonTokenType.StartArray) throw new JsonException("refGuard 要是物件或陣列");
        var list = new List<RefGuardConfig>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            list.Add(JsonSerializer.Deserialize<RefGuardConfig>(ref reader, options) ?? throw new JsonException("refGuard 的條件不能是 null"));
        return list;
    }

    public override void Write(Utf8JsonWriter writer, List<RefGuardConfig> value, JsonSerializerOptions options)
    {
        if (value is [{ Eq: null } single]) { JsonSerializer.Serialize(writer, single, options); return; }
        writer.WriteStartArray();
        foreach (var item in value) JsonSerializer.Serialize(writer, item, options);
        writer.WriteEndArray();
    }
}

/// <summary>
/// 上層過濾。SourceFieldId：本單的上層參照欄位（Scope 為 header 時是表頭模組的欄位）；
/// TargetFieldId：參照目標模組裡的參照欄位，兩者參照同一個對象。Scope 省略表示本模組。
/// </summary>
public record ParentFilterConfig(long SourceFieldId, long TargetFieldId, string? Scope = null)
{
    public const string HeaderScope = "header";
    public bool OnHeader => Scope == HeaderScope;
}

/// <summary>帶值設定。Mode 為 lock（系統填、使用者不能改）或 default（只在欄位空白時填，使用者可以改）。</summary>
public record FillConfig(string Mode, List<FillMapping> Map)
{
    public const string Lock = "lock";
    public const string Default = "default";
}

/// <summary>From：被參照模組的欄位 Id；To：本模組的欄位 Id；Convert：帶值換算（只用在 fill，格式 23）。</summary>
public record FillMapping(long From, long To, FillConvert? Convert = null);

/// <summary>帶值換算（tx1a §8.5）：來源值 × Multiply ÷ Divide，結果依目的欄位位數四捨五入；任一因數空白或為 0 時不帶值。</summary>
public record FillConvert(FillFactor? Multiply, FillFactor? Divide);

/// <summary>換算因數：本模組的數字欄位，Parent 為 true 時是表頭模組的欄位（明細模組用）。</summary>
public record FillFactor(long FieldId, bool Parent);

/// <summary>彙總欄位設定：來源參照欄位、函數、被彙總欄位（count 不需要）與子記錄條件。</summary>
public record RollupConfig(long SourceFieldId, RollupFunction Function, long? AggregateFieldId, JsonElement? Condition);

/// <summary>Kind 是 module（Key 為 Module.Key）或 entity（Key 為登錄的實體鍵）。</summary>
public record ReferenceTarget(string Kind, string Key)
{
    public const string ModuleKind = "module";
    public const string EntityKind = "entity";
}

/// <summary>
/// 被引用後鎖欄位。Any：任何非明細關係的參照；Fields：只看列出的欄位（套件代號，執行時經應用程式的代號對照解析）。
/// JSON 是 <c>true</c> 或 <c>["app/module.field", …]</c>；格式 37（s4p2 K-03）另可寫物件
/// <c>{ "by": true 或 [...], "transitions": [{ "from", "to" }] }</c>：只鎖列出的值轉移（下拉欄位的選項，存的是選項 Id），其他改動照常。
/// </summary>
[System.Text.Json.Serialization.JsonConverter(typeof(LockWhenReferencedJsonConverter))]
public record LockWhenReferencedConfig(bool Any, List<LockReference>? Fields)
{
    /// <summary>被引用後不能做的值轉移（選項 Id）；null 是整個欄位鎖住（s2g1 C-04 原語意）。</summary>
    public List<LockTransition>? Transitions { get; init; }

    public virtual bool Equals(LockWhenReferencedConfig? other) =>
        other is not null && Any == other.Any && (Fields ?? []).SequenceEqual(other.Fields ?? [])
        && (Transitions is null) == (other.Transitions is null) && (Transitions ?? []).SequenceEqual(other.Transitions ?? []);
    public override int GetHashCode() => HashCode.Combine(Any, Fields?.Count ?? 0, Transitions?.Count ?? -1);
}

/// <summary>被引用後鎖住的一個值轉移（s4p2 K-03）：From、To 是同一個下拉欄位的選項 Id。</summary>
public record LockTransition(long From, long To);

/// <summary>App 是應用程式 id，Field 是 <c>模組代號.欄位代號</c>。</summary>
public record LockReference(string App, string Field)
{
    public static LockReference? Parse(string? text)
    {
        var slash = text?.IndexOf('/') ?? -1;
        if (slash <= 0) return null;
        var field = text![(slash + 1)..];
        var dot = field.IndexOf('.');
        return dot <= 0 || dot == field.Length - 1 || field.Contains('/') ? null : new LockReference(text[..slash], field);
    }

    public override string ToString() => $"{App}/{Field}";
}

public sealed class LockWhenReferencedJsonConverter : System.Text.Json.Serialization.JsonConverter<LockWhenReferencedConfig>
{
    private const string Shape = "lockWhenReferenced 要是 true、[\"app/module.field\"] 或 { by, transitions: [{ from, to }] }";

    public override LockWhenReferencedConfig? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject) return ReadBy(ref reader);
        LockWhenReferencedConfig? by = null;
        List<LockTransition>? transitions = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName) throw new JsonException(Shape);
            var name = reader.GetString();
            reader.Read();
            if (name == "by") by = ReadBy(ref reader);
            else if (name == "transitions") transitions = ReadTransitions(ref reader);
            else throw new JsonException(Shape);
        }
        // 物件形一定要有 by 與至少一個轉移：缺一不能默默變成「整欄鎖」或「什麼都不鎖」
        if (by is null || transitions is not { Count: > 0 }) throw new JsonException(Shape);
        return by with { Transitions = transitions };
    }

    private static LockWhenReferencedConfig ReadBy(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.True) return new LockWhenReferencedConfig(true, null);
        if (reader.TokenType != JsonTokenType.StartArray) throw new JsonException(Shape);
        var fields = new List<LockReference>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            fields.Add(reader.TokenType == JsonTokenType.String && LockReference.Parse(reader.GetString()) is { } r ? r : throw new JsonException(Shape));
        return fields.Count == 0 ? throw new JsonException(Shape) : new LockWhenReferencedConfig(false, fields);
    }

    private static List<LockTransition> ReadTransitions(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartArray) throw new JsonException(Shape);
        var list = new List<LockTransition>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.StartObject) throw new JsonException(Shape);
            long? from = null, to = null;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                var name = reader.GetString();
                reader.Read();
                if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt64(out var id)) throw new JsonException(Shape);
                if (name == "from") from = id;
                else if (name == "to") to = id;
                else throw new JsonException(Shape);
            }
            list.Add(from is { } f && to is { } t ? new LockTransition(f, t) : throw new JsonException(Shape));
        }
        return list;
    }

    public override void Write(Utf8JsonWriter writer, LockWhenReferencedConfig value, JsonSerializerOptions options)
    {
        if (value.Transitions is { } transitions)
        {
            writer.WriteStartObject();
            writer.WritePropertyName("by");
            WriteBy(writer, value);
            writer.WriteStartArray("transitions");
            foreach (var t in transitions)
            {
                writer.WriteStartObject();
                writer.WriteNumber("from", t.From);
                writer.WriteNumber("to", t.To);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
            return;
        }
        WriteBy(writer, value);
    }

    private static void WriteBy(Utf8JsonWriter writer, LockWhenReferencedConfig value)
    {
        if (value.Any) { writer.WriteBooleanValue(true); return; }
        writer.WriteStartArray();
        foreach (var r in value.Fields ?? []) writer.WriteStringValue(r.ToString());
        writer.WriteEndArray();
    }
}

/// <summary>
/// 模組的複製記錄設定（s4p2 K-04）：Enabled 開啟記錄頁「複製」；ResetFieldIds 是複製時清空的表頭欄位（自動編號、狀態、唯一、附件欄位本來就不複製）。
/// </summary>
public record ModuleCopy(bool Enabled, List<long>? ResetFieldIds)
{
    public List<long> ResetFieldIds { get; init; } = ResetFieldIds ?? [];

    public virtual bool Equals(ModuleCopy? other) =>
        other is not null && Enabled == other.Enabled && ResetFieldIds.SequenceEqual(other.ResetFieldIds);
    public override int GetHashCode() => HashCode.Combine(Enabled, ResetFieldIds.Count);
}
