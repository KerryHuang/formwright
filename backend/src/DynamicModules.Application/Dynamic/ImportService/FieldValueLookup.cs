using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Conditions;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.Text;

namespace DynamicModules.Application.Dynamic.ImportService;

/// <summary>
/// 以欄位值找讀者看得到的記錄（匯入設計 §4 C-03）：範圍與可見性一律取自關卡的視圖，欄位看不到時什麼都找不到，不能拿來反推隱藏的值。
/// 比對去前後空白、不分大小寫；資料庫只取候選，複核在記憶體做，兩種資料庫結果一致。
/// </summary>
public static class FieldValueLookup
{
    /// <summary>一次最多查幾個值。</summary>
    private const int ValuesPerQuery = 50;
    /// <summary>
    /// 一條查詢最多幾個條件（欄位數 × 值的個數，技術限制）：每個條件是一個子查詢、兩個參數，全部用 OR 串起來。
    /// SQLite 的運算式最深 1000 層、參數最多 32766 個，PostgreSQL 參數最多 65535 個；取一半，留給資料範圍等其他條件。
    /// </summary>
    private const int ConditionsPerQuery = 500;
    private const int PageSize = 200;
    /// <summary>長文字在索引會截斷，取候選只比前段；完整的值在記憶體複核。</summary>
    private const int CandidateLength = 200;

    /// <summary>
    /// 值 → 任一欄位對到的記錄 id（依 id 排序，同一筆多個欄位都對到只算一次）；沒對到的值不在結果裡。
    /// 不管幾個欄位都只讀一趟：只要有一個欄位得整個範圍掃，就在那一趟比對全部欄位。
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, IReadOnlyList<long>>> FindAsync(
        IModuleView view, IReadOnlyCollection<Field> fields, IReadOnlyCollection<string> values, DateOnly today, CancellationToken ct)
    {
        var found = new Dictionary<string, SortedSet<long>>(StringComparer.OrdinalIgnoreCase);
        var wanted = values.Select(v => v.Trim()).Where(v => v.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var visible = fields.Where(view.CanSee).ToList();
        if (wanted.Count == 0 || visible.Count == 0) return new Dictionary<string, IReadOnlyList<long>>();

        // 沒有索引、有資料庫折疊不了大小寫的字（SQLite 的 LIKE 只折疊 ASCII），或欄位多到只查一個值就超過條件上限：整個範圍掃一次，比對全部的值
        var valuesPerQuery = Math.Min(ValuesPerQuery, ConditionsPerQuery / visible.Count);
        if (valuesPerQuery == 0 || !visible.All(RecordIndexer.ShouldIndex) || wanted.Any(HasNonAsciiCase)) await CollectAsync(null);
        else
            foreach (var chunk in wanted.Chunk(valuesPerQuery))
                await CollectAsync(new ConditionGroup(false, [.. visible.SelectMany(field => chunk.Select(v => new FieldCondition(field, FilterOperator.Contains,
                    [new IndexValue(0, TextCut.Cut(v, CandidateLength), null, null, null)], null)))]));
        return values.Distinct().Where(v => found.ContainsKey(v.Trim())).ToDictionary(v => v, v => (IReadOnlyList<long>)[.. found[v.Trim()]]);

        async Task CollectAsync(ConditionNode? filter)
        {
            for (var page = 1; ; page++)
            {
                var (rows, total) = await view.PageAsync(new RecordQuery(view.Module.Id, filter, [], null, today, page, PageSize), ct);
                foreach (var row in rows)
                foreach (var field in visible)
                    if (row.Get(field).TryGet(out var value) && TextOf(value) is { } text && wanted.Contains(text))
                        (found.TryGetValue(text, out var ids) ? ids : found[text] = []).Add(row.Id);
                if (rows.Count == 0 || page * PageSize >= total) break;
            }
        }
    }

    private static string? TextOf(JsonElement? value) => value switch
    {
        { ValueKind: JsonValueKind.String } s => s.GetString()!.Trim(),
        { ValueKind: JsonValueKind.Number } n => n.GetDecimal().ToString(CultureInfo.InvariantCulture),
        _ => null
    };

    private static bool HasNonAsciiCase(string text) =>
        text.Any(c => c > 127 && (char.ToUpperInvariant(c) != c || char.ToLowerInvariant(c) != c));
}
