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

    /// <summary>reference：目標記錄的狀態欄位必須屬於指定選項，才能在建立或改選時填入（只擋有變動的值，不擋目標之後的狀態變化）。</summary>
    public RefGuardConfig? RefGuard { get; init; }

    /// <summary>reference：上層過濾。只能選「比對欄位的值＝本單上層欄位的值」的目標記錄；挑選清單與存檔都檢查。</summary>
    public ParentFilterConfig? ParentFilter { get; init; }

    /// <summary>reference（relation lineTrace）：可手選的明細追溯（s2e 設計 §4.3）；只能由積木包或整合宣告。</summary>
    public LinePickConfig? LinePick { get; init; }

    /// <summary>reference（有 LinePick）：由追溯列推得本模組欄位（From：追溯列模組的欄位；To：本模組欄位）。</summary>
    public List<FillMapping>? Derive { get; init; }

    /// <summary>decimal（明細模組、唯讀）：履約欄位（s2e 設計 §4.4），值由夥伴整合宣告的來源推算。</summary>
    public TraceTotalConfig? TraceTotal { get; init; }

    /// <summary>數字欄位（上限依據的數量）：逐列容許比例欄位（s2f 設計 §8.2），同模組的百分比欄位；空白時守衛退回轉換或履約的比例。</summary>
    public long? ToleranceFieldId { get; init; }

    /// <summary>依序取第一個有值的來源帶入本欄位（s2f 設計 §8.1）；語意同 fill 的 default 模式（快照，鏈上參照改了才重新求值）。</summary>
    public List<DefaultChainLink>? DefaultChain { get; init; }

    /// <summary>記錄被引用後本欄位不能改（s2g1 C-04）；只能由積木包宣告。</summary>
    public LockWhenReferencedConfig? LockWhenReferenced { get; init; }
}

/// <summary>帶值鏈的一層：RefFieldId 是本模組（Parent 為 true 時是表頭模組）的參照欄位；FieldId 是參照目標模組的欄位。</summary>
public record DefaultChainLink(long RefFieldId, bool Parent, long FieldId);

/// <summary>
/// 可手選的明細追溯。HeaderGuard：追溯列表頭模組的下拉欄位與允許選項；Where：追溯列條件（同轉換明細條件，判斷不到當不符合）；
/// PickerFieldIds：挑選清單多顯示的追溯列模組欄位。
/// </summary>
public record LinePickConfig(RefGuardConfig? HeaderGuard, ConversionLineWhere? Where, List<long>? PickerFieldIds = null);

/// <summary>
/// 履約欄位。Manual：baseline（沒有適用的 Active 來源時可人工記基準量）或 none；MaxFieldId／MinFieldId：同明細模組的數字欄位；
/// Accepts：接受哪些積木包的哪個整合當來源。
/// </summary>
public record TraceTotalConfig(string Manual, long? MaxFieldId, long? MinFieldId, List<TraceTotalAccept> Accepts)
{
    public const string Baseline = "baseline";
    public const string None = "none";
    public bool AllowsBaseline => Manual == Baseline;
}

public record TraceTotalAccept(string App, string Integration);

/// <summary>FieldId：目標模組的下拉欄位 Id；OptionIds：允許的選項 Id（至少一個）。</summary>
public record RefGuardConfig(long FieldId, List<long> OptionIds);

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

/// <summary>From：被參照模組的欄位 Id；To：本模組的欄位 Id。</summary>
public record FillMapping(long From, long To);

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
/// JSON 是 <c>true</c> 或 <c>["app/module.field", …]</c>。
/// </summary>
[System.Text.Json.Serialization.JsonConverter(typeof(LockWhenReferencedJsonConverter))]
public record LockWhenReferencedConfig(bool Any, List<LockReference>? Fields)
{
    public virtual bool Equals(LockWhenReferencedConfig? other) =>
        other is not null && Any == other.Any && (Fields ?? []).SequenceEqual(other.Fields ?? []);
    public override int GetHashCode() => HashCode.Combine(Any, Fields?.Count ?? 0);
}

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
    private const string Shape = "lockWhenReferenced 要是 true 或 [\"app/module.field\"]";

    public override LockWhenReferencedConfig? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.True) return new LockWhenReferencedConfig(true, null);
        if (reader.TokenType != JsonTokenType.StartArray) throw new JsonException(Shape);
        var fields = new List<LockReference>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            fields.Add(reader.TokenType == JsonTokenType.String && LockReference.Parse(reader.GetString()) is { } r ? r : throw new JsonException(Shape));
        return fields.Count == 0 ? throw new JsonException(Shape) : new LockWhenReferencedConfig(false, fields);
    }

    public override void Write(Utf8JsonWriter writer, LockWhenReferencedConfig value, JsonSerializerOptions options)
    {
        if (value.Any) { writer.WriteBooleanValue(true); return; }
        writer.WriteStartArray();
        foreach (var r in value.Fields ?? []) writer.WriteStringValue(r.ToString());
        writer.WriteEndArray();
    }
}
