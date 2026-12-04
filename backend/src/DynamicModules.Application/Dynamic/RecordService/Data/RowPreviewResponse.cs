using System.Text.Json;
using DynamicModules.Application.Dynamic.References;

namespace DynamicModules.Application.Dynamic.RecordService.Data;

/// <summary>
/// 列預覽（s2g1）：Patch 只含系統帶的鍵（帶值、帶值鏈、查表、每單位價格、公式；null 表示清空）；
/// Scales 是有位數來源的欄位此列目前的有效位數（解析不到的不列）；References 是 Patch 內參照值的標題。
/// </summary>
public record RowPreviewResponse(
    Dictionary<string, JsonElement?> Patch, Dictionary<string, int> Scales, IReadOnlyDictionary<string, ReferenceInfo> References);
