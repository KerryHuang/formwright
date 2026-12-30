using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Domain.Entities.Dynamic;

/// <summary>
/// 單據轉換定義：把來源模組的一筆記錄轉成目標模組的一筆記錄。
/// 追溯用目標單上的兩個唯讀欄位記來源（表頭：參照欄位；明細：整數欄位存來源明細列 Id），不另存連結表。
/// </summary>
public class Conversion : AuditableEntity
{
    public long Id { get; set; }
    public string Key { get; set; } = "";
    public I18nText NameI18n { get; set; } = new();
    public long SourceModuleId { get; set; }
    public long TargetModuleId { get; set; }
    public bool Active { get; set; } = true;
    public ConversionDefinition Definition { get; set; } = new();
}

/// <summary>SourceStates 空代表不限來源狀態；Lines 為 null 是表頭轉換（同一張來源最多轉一次）。</summary>
public record ConversionDefinition(List<long> SourceStates, ConversionHeader Header, ConversionLines? Lines)
{
    public ConversionDefinition() : this([], new ConversionHeader(0, []), null) { }

    /// <summary>換掉明細轉換的允許超轉比例（比例屬於客戶，超轉容許設計 D-08）；表頭轉換原樣回傳。</summary>
    public ConversionDefinition WithTolerance(decimal? percent) =>
        Lines is { } l ? this with { Lines = l with { TolerancePercent = percent } } : this;

    /// <summary>換掉明細轉換的數量上限時機（s4p3 K-09，設計器可改的政策）；表頭轉換原樣回傳。</summary>
    public ConversionDefinition WithLimit(string? limit) =>
        Lines is { } l ? this with { Lines = l with { Limit = limit } } : this;
}

/// <summary>
/// SourceFieldId：目標表頭上指向來源表頭的唯讀參照欄位；Copy：來源表頭欄位 → 目標表頭欄位；
/// Set：建立目標時寫入的固定值（目標表頭的下拉欄位 → 選項），沒有時是 null。
/// </summary>
/// Same：表頭一致欄位（s2g2 C-18，目標表頭欄位 Id，必須是 Copy 的目的欄位）：有明細追溯或表頭追溯連到上游的目標，這些欄位必須等於上游對應的 Copy 來源欄位。
public record ConversionHeader(long SourceFieldId, List<FillMapping> Copy, List<ConversionFixedValue>? Set = null, List<long>? Same = null);

/// <summary>轉換的固定值：目標表頭的下拉欄位 FieldId 寫入選項 OptionId（例如潛在客戶轉往來對象時角色設為客戶）。</summary>
public record ConversionFixedValue(long FieldId, long OptionId);

/// <summary>
/// 明細轉換。SourceModuleKey／TargetModuleKey 是來源與目標的明細模組；SourceLineFieldId 是目標明細上存來源明細列 Id 的唯讀整數欄位；
/// Quantity：來源明細的數量欄位 → 目標明細的數量欄位，剩餘量就是用這個欄位算。
/// Where：明細條件（pb1 D-09），只轉符合的來源明細列；null 是不限。
/// TolerancePercent：允許超轉比例（%，超轉容許設計 D-01）；null 與 0 都是不能超過來源數量。
/// </summary>
public record ConversionLines(
    string SourceModuleKey, string TargetModuleKey, long SourceLineFieldId, FillMapping Quantity, List<FillMapping> Copy,
    ConversionLineWhere? Where = null, decimal? TolerancePercent = null, long? FulfillsFieldId = null)
{
    /// <summary>子表複製（s2g5 C-05，D-109）：每轉一列，把來源列的子表列依對應複製到目標列的子表；null 是不複製。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ConversionSubLines? SubLines { get; init; }

    /// <summary>任一成立（s3c K-11，格式 32）：有值時來源明細列要符合其中至少一條（和 Where 同時存在時兩者都要成立）；null 是不限。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<ConversionLineWhere>? AnyOf { get; init; }

    /// <summary>
    /// 依欄位分組拆單（s4p1 K-01，格式 36）：1～3 項，依分組值一次建多張目標，分組值寫進每張目標的 To 欄位（系統填入）；
    /// 特例 <see cref="ConversionGroupKey.Row"/> 是每列一組。null 是不分組（一次一張）。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<ConversionGroupKey>? GroupBy { get; init; }

    /// <summary>同組各列取最小或最大值寫到該張目標表頭（K-01）；null 是不寫。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<ConversionLineAggregate>? HeaderFromLines { get; init; }

    /// <summary>
    /// 數量上限檢查的時機（s4p3 K-09，格式 40）：null 與 <see cref="LimitAlways"/> 是每次存檔都驗（現行）；
    /// <see cref="LimitOnConvert"/> 是只在轉換當下限制，轉出後改量、來源量變少都不擋。只管這一條轉換，履約上下限與一般檢查照舊。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Limit { get; init; }

    public const string LimitAlways = "always", LimitOnConvert = "onConvert";

    /// <summary>合法值：沒寫、always、onConvert。</summary>
    public static bool IsValidLimit(string? limit) => limit is null or LimitAlways or LimitOnConvert;

    /// <summary>轉出後的存檔仍要驗上限（沒寫當 always）。</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool LimitsOnSave => Limit != LimitOnConvert;
}

/// <summary>
/// 一個分組欄位（K-01）：ViaFieldId 為 null 時 FieldId 是來源明細自己的欄位；否則 ViaFieldId 是來源明細的參照欄位、FieldId 是它指向模組的欄位（只讀一層，同明細條件）。
/// To 是目標表頭欄位。Row 為 true 是「每列一組」，這時其他三個都不寫、也不能和其他分組並用。
/// </summary>
public record ConversionGroupKey(long? ViaFieldId = null, long? FieldId = null, long? To = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? Row { get; init; }
}

/// <summary>同組各列的 From（來源明細欄位）取 Fn（min／max）寫到目標表頭的 To（K-01）。</summary>
public record ConversionLineAggregate(string Fn, long From, long To);

/// <summary>
/// SourceModuleKey：來源明細的子表；TargetModuleKey：目標明細的子表；Copy：來源子表欄位 → 目標子表欄位；
/// SourceFieldId（可省略）：目標子表上存來源子表列 Id 的欄位（明細追溯）。來源子表看不到的欄位不複製，讀不到子表就整個不複製。
/// Quantity（可省略，s2g5 fix2 N9）：數量對應；宣告了就預填「來源量 − 已轉量」（已轉量＝目標子表經追溯欄位指向同一列、表頭不是取消類狀態的數量合計），
/// 扣完為 0 的列不帶。要有 SourceFieldId。
/// </summary>
public record ConversionSubLines(string SourceModuleKey, string TargetModuleKey, List<FillMapping> Copy, long? SourceFieldId = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public FillMapping? Quantity { get; init; }
}

/// <summary>
/// 轉換超轉容許（超轉容許設計 D-02～D-04、TD-01）：不變式「佔量的已轉量 ≤ <see cref="Limit"/>」。
/// 上限算法與範圍檢查只寫在這裡；比例的範圍是格式上限（可寫死清單），比例本身是轉換定義裡的設定。
/// </summary>
public static class ConversionTolerance
{
    public const decimal MaxPercent = 100m;
    private const int Decimals = 2;

    /// <summary>0～100、小數最多兩位；沒設（null）合法。</summary>
    public static bool IsValid(decimal? percent) =>
        percent is not { } p || (p >= 0 && p <= MaxPercent && decimal.Round(p, Decimals) == p);

    /// <summary>可轉出的上限：來源數量 ×（1＋比例／100），不捨入；比例 null 或 0 時就是來源數量。</summary>
    public static decimal Limit(decimal sourceQuantity, decimal? percent) =>
        percent is { } p && p != 0 ? sourceQuantity + sourceQuantity * p / 100m : sourceQuantity;

    /// <summary>
    /// 寫入前後各用自己的比例算出上限後的放行判斷（s2f 設計 §8.4）：寫入後在上限內放行；
    /// 寫入前已超量的舊資料，只要量沒變多、上限沒變小也放行（政策調嚴不溯及既有資料）。
    /// </summary>
    public static bool Allows(decimal after, decimal before, decimal limitAfter, decimal limitBefore) =>
        after <= limitAfter || (before > limitBefore && after <= before && limitAfter >= limitBefore);
}

/// <summary>
/// 明細條件（pb1 D-09）：ViaFieldId 為 null 時 FieldId 是來源明細自己的下拉欄位；否則 ViaFieldId 是來源明細的參照欄位、
/// FieldId 是它指向模組的下拉欄位（只讀一層）。值在 OptionIds 裡才算符合；判斷不到（空白、已刪除、沒有值）一律不符合（D-10）。
/// </summary>
public record ConversionLineWhere(long? ViaFieldId, long FieldId, List<long> OptionIds)
{
    /// <summary>布林條件（s2g5，只用在事件 eachWhere）：有值時 FieldId 是布林欄位、OptionIds 為空；沒有值的布林欄位視同 false。</summary>
    public bool? Is { get; init; }

    /// <summary>判斷不到時的結果（s3c K-11，只用在轉換明細）：match 當成符合；null 或 skip 當不符合（D-10 既有行為）。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? OnEmpty { get; init; }

    public const string OnEmptyMatch = "match", OnEmptySkip = "skip";

    /// <summary>
    /// 數字條件（ac2r R-01，只用在 linePick.where）：有值時 FieldId 是數字欄位、OptionIds 為空；比較對象是常數 <see cref="Value"/>
    /// 或同一筆記錄的數字欄位 <see cref="CompareFieldId"/>（恰好一個）。任一邊沒有值視同不符合。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Op { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public decimal? Value { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? CompareFieldId { get; init; }

    public static readonly IReadOnlyList<string> Ops = ["gt", "gte", "lt", "lte", "eq", "ne"];

    /// <summary>數字條件的任一個鍵有值；轉換明細不收（只用在 linePick.where）。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasComparisonKeys => Op is not null || Value is not null || CompareFieldId is not null;

    /// <summary>兩邊都有值時的比較；不認得的運算子不成立（fail closed）。</summary>
    public bool Compares(decimal left, decimal right) => Op switch
    {
        "gt" => left > right, "gte" => left >= right, "lt" => left < right, "lte" => left <= right,
        "eq" => left == right, "ne" => left != right, _ => false,
    };
}
