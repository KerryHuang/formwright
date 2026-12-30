using System.Text.Json;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;

namespace DynamicModules.Application.Dynamic.RecordService;

/// <summary>把記錄值依欄位設定投影成 RecordIndex 列。</summary>
public static class RecordIndexer
{
    /// <summary>
    /// 索引回填版本；<c>SystemSetting.IndexBackfillVersion</c> 達到它之前，報表不走 SQL 聚合。
    /// 1：ScaledValue 精確換算、TextTruncated。2（hr1b）：使用者欄位一律建索引，補上以前沒開篩選、排序的使用者欄位。
    /// </summary>
    public const string BackfillVersion = "2";

    /// <summary>使用者欄位一律建索引（RefKey＝使用者代碼）：資料範圍依據與「是我」篩選用同一個索引判斷（HRM 設計 §8.4）。</summary>
    public static bool ShouldIndex(Field field) =>
        field.Status == FieldStatus.Active
        && (field.Config.IsFilterable || field.Config.IsSortable || field.Type is FieldType.MultiEnum or FieldType.Reference or FieldType.User);

    /// <summary>
    /// 重建、回填一個欄位的索引時要不要算這筆：未刪除的都要；已刪除但還能還原的（有刪除批次）也要，資料範圍靠索引判斷，
    /// 少了索引刪除者就看不到、也還原不了（階段 5 設計 §8.6a）。它們的公式與彙總除外：刪除期間不重算，
    /// 存的值可能還是舊的結果型別，還原時才重算並整筆重寫索引。編輯表頭時移除的明細列沒有批次，不補。
    /// </summary>
    public static bool Covers(Record record, Field field) =>
        !record.DeleteFlag || (record.DeleteBatchId is not null && field.Type is not (FieldType.Formula or FieldType.Rollup));

    public static List<RecordIndex> Build(
        Module module, IReadOnlyDictionary<string, JsonElement?> values, FieldTypeRegistry registry) =>
        module.Blocks.SelectMany(b => b.Fields).Where(ShouldIndex)
            .SelectMany(f => BuildField(f, values, registry)).ToList();

    public static List<RecordIndex> BuildField(
        Field field, IReadOnlyDictionary<string, JsonElement?> values, FieldTypeRegistry registry)
    {
        if (!values.TryGetValue(field.Key, out var value) || value is null || value.Value.ValueKind == JsonValueKind.Null)
            return [];
        // 單值文字的索引值若與原值不同就是被截斷了（多選的原值是陣列，選項索引值不經截斷）
        var original = value.Value.ValueKind == JsonValueKind.String ? value.Value.GetString() : null;
        return registry.Get(field.Type).ToIndex(value.Value, field).Select(v => new RecordIndex
        {
            FieldId = field.Id, Seq = v.Seq, TextValue = v.TextValue, NumberValue = v.NumberValue,
            DateValue = v.DateValue, RefKey = v.RefKey,
            ScaledValue = v.NumberValue is null ? null : ScaledNumber.OfExact(field, value.Value),
            TextTruncated = original is not null && v.TextValue is not null && v.TextValue != original
        }).ToList();
    }
}
