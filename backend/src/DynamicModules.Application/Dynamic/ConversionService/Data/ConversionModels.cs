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

/// <summary>某來源記錄上一個轉換的可用狀況。Lines 為 null 是表頭轉換。TolerancePercent 是允許超轉比例（%，沒設是 0）。</summary>
public record ConversionAvailability(
    string Key, I18nText Name, string TargetModuleKey, I18nText TargetName, bool Allowed, string? Reason,
    List<ConversionLineStatus>? Lines, List<ConvertedTarget> Targets, decimal TolerancePercent);

/// <summary>
/// Remaining = Quantity − Converted（即時計算；來源後來改量時可能是負數）。
/// MaxQuantity 是這一列最多還能轉多少：max(0, 上限（含允許超轉）− Converted)，前端不另算公式（超轉容許設計 D-05）。
/// TolerancePercent 是這一列的有效容許比例（明細上的比例，空白退回轉換比例，s2f §8.2；沒設是 0）。
/// </summary>
public record ConversionLineStatus(long LineId, string Title, decimal Quantity, decimal Converted, decimal Remaining, decimal MaxQuantity,
    decimal TolerancePercent = 0);

public record ConvertedTarget(long Id, string Title, string ModuleKey);

/// <summary>轉換成功的回應：目標記錄加上提示（沒帶過去的欄位，一個一句；沒有時是空陣列）。</summary>
public record ConvertedRecordResponse : DynamicRecordResponse
{
    public ConvertedRecordResponse(DynamicRecordResponse record, IReadOnlyList<string> notices) : base(record) => Notices = notices;

    public IReadOnlyList<string> Notices { get; init; }
}

public static class ConversionMapper
{
    public static ConversionResponse ToResponse(this Conversion c, string sourceKey, string targetKey) =>
        new(c.Id, c.Key, c.NameI18n, sourceKey, targetKey, c.Active, c.Definition);
}
