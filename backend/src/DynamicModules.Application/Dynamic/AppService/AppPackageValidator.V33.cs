using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using static DynamicModules.Application.Dynamic.TemplateService.TemplateGraph;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 33（#509，s3c 設計 §5.2、§18.4 I-13）：出廠記錄的參照欄位寫 {"by": "<目標模組的唯一欄位代號>", "value": "<值>"}，
// 目標模組是該參照欄位指向的本積木包模組；安裝時依序建立出廠記錄，參照解析成前面已建的那一筆（MasterSeedRecords）。
// 32 以下帶了整份拒絕（AppJson.Format33KeysInOlderFormat）。
public static partial class AppPackageValidator
{
    public const int SeedReferenceFormatVersion = 33;

    /// <summary>參照欄位出廠值的 {by, value}（只有這兩個鍵、都是字串、by 不空白）；不是這個形狀回 null。</summary>
    public static (string By, string Value)? SeedReference(JsonNode? value) =>
        value is JsonObject { Count: 2 } o && o["by"] is JsonValue b && b.TryGetValue<string>(out var by) && by.Length > 0
        && o["value"] is JsonValue v && v.TryGetValue<string>(out var text) ? (by, text) : null;

    /// <summary>參照欄位指向的本積木包模組代號（一般參照、目標是模組且沒有寫 app）；其他回 null。</summary>
    public static string? SeedReferenceTarget(TemplateField field) =>
        field.Type == FieldType.Reference && RelationOf(field.Config) is null or ReferenceRelation.Lookup
        && ConfigObject(field.Config, "refTarget") is { } t && ConfigString(t, "kind") == ReferenceTarget.ModuleKind && ConfigString(t, "app") is null
            ? ConfigString(t, "key") : null;

    /// <summary>
    /// 唯一欄位：文字欄位，且本積木包有一條擋存檔的 count 檢查（啟用、沒有 where 與 onEnter、severity 不是 warn）
    /// 只依這個欄位分組、斷言「最多 1 筆」。欄位屬性 unique（核心欄位補強設計 §7.3）上線後再一起認。
    /// </summary>
    private static bool IsUniqueSeedKey(AppPackageData p, TemplateModule module, string code) =>
        FieldsOf(module).Any(f => f.Code == code && f.Type == FieldType.Text)
        && p.Checks.Any(c => c is { Active: true, Function: "count", Where: null, OnEnter: null, Assert.Op: "lte", Assert.Limit: { Const: 1, Field: null } }
            && c.Severity is null or "block" && c.Module == module.Code && c.GroupBy is [var g] && g == Qualify(module.Code, code));

    /// <summary>出廠記錄參照欄位的值（格式 33）：形狀、目標模組在本積木包、by 是唯一欄位、被參照的出廠記錄排在前面。</summary>
    private static void SeedReferenceValue(AppPackageData p, int index, TemplateField field, JsonNode? value, List<string> errors)
    {
        var at = $"seedRecords[{index}].values.{field.Code}";
        if (p.FormatVersion < SeedReferenceFormatVersion) { errors.Add($"{at}: formatVersion {SeedReferenceFormatVersion} 才支援參照欄位的出廠值"); return; }
        if (SeedReference(value) is not var (by, wanted))
        {
            errors.Add($"{at}: 參照欄位要寫 {{\"by\": \"<目標模組的唯一欄位代號>\", \"value\": \"<值>\"}}");
            return;
        }
        var targetCode = SeedReferenceTarget(field);
        if (p.Modules.FirstOrDefault(m => m is not null && m.Code == targetCode) is not { } target)
        {
            errors.Add($"{at}: 參照的目標模組必須在本積木包內");
            return;
        }
        if (!IsUniqueSeedKey(p, target, by))
        {
            errors.Add($"{at}.by: {by} 不是 {target.Code} 的唯一欄位（要是文字欄位，且本積木包有「{target.Code}.{by} 最多 1 筆」的 count 檢查）");
            return;
        }
        var seeds = p.SeedRecords!;
        bool Matches(AppSeedRecord? s) => s?.Module == target.Code && s.Values?[by] is JsonValue v && v.TryGetValue<string>(out var x) && x == wanted;
        if (seeds.Take(index).Any(Matches)) return;
        var later = seeds.FindIndex(index, Matches);
        errors.Add(later >= 0
            ? $"{at}: 指到第 {later + 1} 筆出廠記錄（{target.Code}.{by} 為「{wanted}」），被參照的記錄要排在本筆（第 {index + 1} 筆）之前"
            : $"{at}: 本積木包沒有 {target.Code}.{by} 為「{wanted}」的出廠記錄");
    }
}
