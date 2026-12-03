using System.Text.Json;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.Display;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.RecordService.Queries.GetRecordHistory;

/// <summary>
/// 歷程與變更差異共用的「欄位值 → 顯示文字」（s2f 設計 §4.7：與歷程頁同一套規則）。
/// 參照欄位依讀者目前的權限解析標題：組成暫時的 Record（Id 用呼叫端給的鍵、ValuesJson 只放該欄位）交給 ReferenceResolver。
/// </summary>
public static class HistoryValueText
{
    public static JsonElement? Parse(string? raw) => raw is null ? null : JsonDocument.Parse(raw).RootElement.Clone();

    /// <summary>回傳鍵 → 該欄位的參照資訊；非參照欄位不必傳。</summary>
    public static async Task<Dictionary<long, Dictionary<string, ReferenceInfo>>> ResolveReferencesAsync(
        ReferenceResolver resolver, Module module, EffectivePermissions perms, IEnumerable<(long Key, Field Field, string? Raw)> items, CancellationToken ct)
    {
        var temp = items.Select(x => new Record
        {
            Id = x.Key,
            ValuesJson = x.Raw is null ? "{}" : $"{{{JsonSerializer.Serialize(x.Field.Key)}:{x.Raw}}}"
        }).ToList();
        if (temp.Count == 0) return [];
        return (await resolver.ResolveAsync(module, perms, temp, ct)).ToDictionary(kv => kv.Key, kv => kv.Value);
    }

    public static string Text(Field field, JsonElement? value, FieldDisplayContext display, ReferenceInfo? reference, IReadOnlyDictionary<string, string> userNames) =>
        FieldDisplay.Format(field, value, display, reference, userNames);
}
