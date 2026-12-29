using System.Text.Json;

namespace DynamicModules.Domain.Amendments;

/// <summary>某欄位的舊值與新值（null＝沒有值）。</summary>
public sealed record FieldChange(string Key, JsonElement? Old, JsonElement? New);

/// <summary>明細列；Seq 是列在「所在那份快照」依 Id 排序的 1 起項次（新增、修改列用變更後，刪除列用變更前）。</summary>
public sealed record AmendmentLineRef(long RowId, int Seq);

public sealed record AmendmentLineChange(long RowId, int Seq, List<FieldChange> Fields);

public sealed record AmendmentLinesDiff(List<AmendmentLineRef> Added, List<AmendmentLineRef> Removed, List<AmendmentLineChange> Modified)
{
    public bool IsEmpty => Added.Count == 0 && Removed.Count == 0 && Modified.Count == 0;
}

/// <summary>一次變更的差異（s2f 設計 §4.6）；寫進變更紀錄的 DiffJson。</summary>
public sealed record AmendmentDiffData(List<FieldChange> Header, Dictionary<string, AmendmentLinesDiff> Details)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>調和要通知、但通知群組沒有成員（s2f 設計 §6.3）。</summary>
    public bool NotifyGroupsEmpty { get; init; }

    public bool IsEmpty => Header.Count == 0 && Details.Values.All(d => d.IsEmpty);

    public static string Serialize(AmendmentDiffData diff) => JsonSerializer.Serialize(diff, Json);

    /// <summary>解析失敗丟例外（fail closed）。</summary>
    public static AmendmentDiffData Parse(string json) =>
        JsonSerializer.Deserialize<AmendmentDiffData>(json, Json) is { Header: not null, Details: not null } d ? d : throw new JsonException("變更差異格式錯誤");
}

/// <summary>
/// 比對變更前後的快照。忽略的鍵由呼叫端給（狀態欄位、彙總、履約欄位：由系統或下游改動，不是這次變更的內容）；公式照列。
/// 鍵不存在與 JSON null 相同；數字以 decimal 比較（1 與 1.0 相同）。
/// </summary>
public static class AmendmentDiff
{
    public static AmendmentDiffData Compute(
        AmendmentSnapshot before, AmendmentSnapshot after, IReadOnlySet<string> ignoredHeaderKeys,
        IReadOnlyDictionary<string, IReadOnlySet<string>> ignoredLineKeys)
    {
        var header = Fields(before.Header, after.Header, ignoredHeaderKeys);
        var details = new Dictionary<string, AmendmentLinesDiff>();
        foreach (var key in before.Details.Keys.Union(after.Details.Keys).Order(StringComparer.Ordinal))
        {
            var old = (before.Details.GetValueOrDefault(key) ?? []).OrderBy(r => r.Id).ToList();
            var now = (after.Details.GetValueOrDefault(key) ?? []).OrderBy(r => r.Id).ToList();
            var ignored = ignoredLineKeys.GetValueOrDefault(key) ?? new HashSet<string>();
            var oldById = old.Select((r, i) => (r, Seq: i + 1)).ToDictionary(x => x.r.Id);
            var lines = new AmendmentLinesDiff([], [], []);
            for (var i = 0; i < now.Count; i++)
            {
                var row = now[i];
                if (!oldById.TryGetValue(row.Id, out var prior)) lines.Added.Add(new AmendmentLineRef(row.Id, i + 1));
                else if (Fields(prior.r.Values, row.Values, ignored) is { Count: > 0 } changed) lines.Modified.Add(new AmendmentLineChange(row.Id, i + 1, changed));
            }
            var nowIds = now.Select(r => r.Id).ToHashSet();
            lines.Removed.AddRange(old.Select((r, i) => (r, i)).Where(x => !nowIds.Contains(x.r.Id)).Select(x => new AmendmentLineRef(x.r.Id, x.i + 1)));
            details[key] = lines;
        }
        return new AmendmentDiffData(header, details);
    }

    private static List<FieldChange> Fields(
        IReadOnlyDictionary<string, JsonElement?> before, IReadOnlyDictionary<string, JsonElement?> after, IReadOnlySet<string> ignored) =>
        before.Keys.Union(after.Keys).Where(k => !ignored.Contains(k))
            .OrderBy(k => k.Length).ThenBy(k => k, StringComparer.Ordinal)
            .Select(k => (k, Old: Value(before, k), New: Value(after, k)))
            .Where(x => !Same(x.Old, x.New))
            .Select(x => new FieldChange(x.k, x.Old, x.New)).ToList();

    private static JsonElement? Value(IReadOnlyDictionary<string, JsonElement?> d, string key) =>
        d.TryGetValue(key, out var v) && v is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } e ? e : null;

    private static bool Same(JsonElement? a, JsonElement? b)
    {
        if (a is null || b is null) return a is null && b is null;
        if (a.Value.ValueKind == JsonValueKind.Number && b.Value.ValueKind == JsonValueKind.Number
            && a.Value.TryGetDecimal(out var x) && b.Value.TryGetDecimal(out var y)) return x == y;
        // 快照存的是跳脫過的 JSON，不能比原文（#561）
        if (a.Value.ValueKind == JsonValueKind.String && b.Value.ValueKind == JsonValueKind.String) return a.Value.GetString() == b.Value.GetString();
        if (a.Value.ValueKind == JsonValueKind.Array && b.Value.ValueKind == JsonValueKind.Array) return FieldTypes.JsonContent.SameArray(a.Value, b.Value);
        return a.Value.GetRawText() == b.Value.GetRawText();
    }
}
