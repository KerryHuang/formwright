using System.Text.Json;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Lookups;

namespace DynamicModules.Application.Dynamic.References;

/// <summary>
/// 查表帶值（Config.Lookup 的取值模式）。只寫快照：新增列，或查表條件引用的本模組欄位這次有變時才求值，之後查表來源怎麼變都不回頭改。
/// 系統已經寫入的欄位（轉換複製、追溯推得、事件設值）不重算；使用者在同一個請求手改的值也保留。
/// 在 <see cref="DefaultChainFill"/> 之後、RecordValueProcessor.Process 之前呼叫。
/// </summary>
public class LookupFill(LookupReader reader)
{
    public async Task<IReadOnlySet<string>> ApplyAsync(
        Module module, Dictionary<string, JsonElement?> input, IReadOnlyDictionary<string, JsonElement?>? previous,
        IReadOnlyDictionary<string, JsonElement?>? header, long? selfId, IReadOnlySet<string> requestSystemKeys,
        Func<Field, bool> userCanWrite, CancellationToken ct, IReadOnlySet<string>? manual = null)
    {
        var filled = new HashSet<string>();
        var fields = module.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active).ToList();
        foreach (var field in fields.Where(f => f.Config.Lookup?.ValueFieldId is not null))
        {
            var lookup = field.Config.Lookup!;
            if (requestSystemKeys.Contains(field.Key)) continue;
            if (previous is not null && !lookup.OwnFieldIds().Select(LookupReader.KeyOfField).Any(Changed)) continue;
            if (userCanWrite(field) && LookupMatch.KeyOf(input.GetValueOrDefault(field.Key)) is { } typed
                && (manual?.Contains(field.Key) == true || typed != LookupMatch.KeyOf(previous?.GetValueOrDefault(field.Key))))
                continue;
            input[field.Key] = await reader.ValueAsync(module, field, lookup, Merged(), header, selfId, ct);
            filled.Add(field.Key);
        }
        return filled;

        bool Changed(string key) =>
            input.TryGetValue(key, out var after) && LookupMatch.KeyOf(after) != LookupMatch.KeyOf(previous?.GetValueOrDefault(key));

        Dictionary<string, JsonElement?> Merged()
        {
            var row = previous is null ? new Dictionary<string, JsonElement?>() : new Dictionary<string, JsonElement?>(previous);
            foreach (var (key, value) in input) row[key] = value;
            return row;
        }
    }
}
