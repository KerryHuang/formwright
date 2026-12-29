using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.ConversionService.Data;

public record ConversionInput(
    string Key, I18nText Name, string SourceModuleKey, string TargetModuleKey, bool Active, ConversionDefinition Definition);

public record ConversionResponse(
    long Id, string Key, I18nText Name, string SourceModuleKey, string TargetModuleKey, bool Active, ConversionDefinition Definition);

/// <summary>轉換請求的一列：要轉的來源明細列與數量。</summary>
public record ConvertLineInput(long SourceLineId, decimal Quantity);

/// <summary>
/// 某來源記錄上一個轉換的可用狀況。Lines 為 null 是表頭轉換。TolerancePercent 是允許超轉比例（%，沒設是 0）；
/// 讀者看不到明細容許比例時不輸出，改輸出 <see cref="ToleranceHidden"/>（vg1 V2）。
/// </summary>
public record ConversionAvailability(
    string Key, I18nText Name, string TargetModuleKey, I18nText TargetName, bool Allowed, string? Reason,
    List<ConversionLineStatus>? Lines, List<ConvertedTarget> Targets,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? TolerancePercent)
{
    /// <summary>容許比例看不到：可以轉，但前端沒有上限可擋，超過時由後端回錯。只有 true 才輸出。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool ToleranceHidden { get; init; }

    /// <summary>
    /// 分組拆單（K-08）：轉換有分組時是分組欄位的名稱（讀者語系，多個用「／」接；每列一組是空字串），每列的分組值在 <see cref="ConversionLineStatus.Group"/>；
    /// 沒有分組時 null（不輸出）。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? GroupFields { get; init; }
}

/// <summary>
/// Remaining = Quantity − Converted（即時計算；來源後來改量時可能是負數）。
/// MaxQuantity 是這一列最多還能轉多少：max(0, 上限（含允許超轉）− Converted)，前端不另算公式（超轉容許設計 D-05）。
/// TolerancePercent 是這一列的有效容許比例（明細上的比例，空白退回轉換比例，s2f §8.2；沒設是 0）。
/// 後兩者在讀者看不到容許比例時不輸出。
/// </summary>
public record ConversionLineStatus(long LineId, string Title, decimal Quantity, decimal Converted, decimal Remaining,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? MaxQuantity,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? TolerancePercent)
{
    /// <summary>這一列的分組值（K-08，伺服器依讀者權限算好，前端不猜）；轉換沒有分組時 null（不輸出）。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ConversionLineGroup? Group { get; init; }
}

/// <summary>
/// 一列的分組值：Key 是組合鍵（同鍵同一張），Label 是給讀者看的文字；Key 為 null 是空白（不能轉）。
/// Hidden：經參照讀的記錄讀者看不到，這列不能轉、也不顯示值。
/// </summary>
public record ConversionLineGroup(string? Key, string Label, bool Hidden = false);

public record ConvertedTarget(long Id, string Title, string ModuleKey);

/// <summary>轉換成功的回應：目標記錄加上提示（沒帶過去的欄位，一個一句；沒有時是空陣列）。</summary>
public record ConvertedRecordResponse : DynamicRecordResponse
{
    public ConvertedRecordResponse(DynamicRecordResponse record, IReadOnlyList<string> notices) : base(record) => Notices = notices;

    public IReadOnlyList<string> Notices { get; init; }

    /// <summary>
    /// 這次建出的每一張目標（K-08，依分組第一次出現的順序）；本身（舊的單筆欄位）是第一張，相容既有前端與呼叫端，下一版再拿掉（D-01）。
    /// </summary>
    public IReadOnlyList<ConvertedTargetResult> Created { get; init; } = [];
}

/// <summary>建出的一張目標：單號（標題）、分組值（讀者看得到的文字，每個分組欄位一個；每列一組時是空的）、明細列數與提示。</summary>
public record ConvertedTargetResult(long Id, string ModuleKey, string Title, IReadOnlyList<string> Groups, int LineCount, IReadOnlyList<string> Notices);

public static class ConversionMapper
{
    public static ConversionResponse ToResponse(this Conversion c, string sourceKey, string targetKey) =>
        new(c.Id, c.Key, c.NameI18n, sourceKey, targetKey, c.Active, c.Definition);
}
