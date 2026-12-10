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
    /// <param name="manualBasis">判定「使用者手改」用的值；不給就用 <paramref name="input"/>。補跑時傳第一次查表前的快照，
    /// 第一次帶出的值才不會被當成手填，而查表條件仍讀目前的 <paramref name="input"/>。</param>
    public async Task<IReadOnlySet<string>> ApplyAsync(
        Module module, Dictionary<string, JsonElement?> input, IReadOnlyDictionary<string, JsonElement?>? previous,
        IReadOnlyDictionary<string, JsonElement?>? header, long? selfId, IReadOnlySet<string> requestSystemKeys,
        Func<Field, bool> userCanWrite, CancellationToken ct, IReadOnlySet<string>? manual = null,
        IReadOnlyDictionary<string, JsonElement?>? manualBasis = null)
    {
        var filled = new HashSet<string>();
        var basis = manualBasis ?? input;
        foreach (var field in ValueFields(module))
        {
            var lookup = field.Config.Lookup!;
            if (requestSystemKeys.Contains(field.Key)) continue;
            if (previous is not null && !lookup.OwnFieldIds().Select(LookupReader.KeyOfField).Any(Changed)) continue;
            if (userCanWrite(field) && LookupMatch.KeyOf(basis.GetValueOrDefault(field.Key)) is { } typed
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

    /// <summary>
    /// 帶入使用者的部門改了查表條件後補跑查表（HRM 設計 §7.4 第 17 條）：不還原第一次帶出的值，手填判定以
    /// <paramref name="beforeLookup"/>（第一次查表前的輸入）為準；查表欄位彼此相依、下游排在上游之前時，
    /// 跑到值不再變為止，最多跑查表欄位數那麼多輪。
    /// </summary>
    public async Task<IReadOnlySet<string>> RefillAsync(
        Module module, Dictionary<string, JsonElement?> input, IReadOnlyDictionary<string, JsonElement?> beforeLookup,
        IReadOnlyDictionary<string, JsonElement?>? previous, IReadOnlyDictionary<string, JsonElement?>? header, long? selfId,
        IReadOnlySet<string> requestSystemKeys, Func<Field, bool> userCanWrite, CancellationToken ct, IReadOnlySet<string>? manual = null)
    {
        var filled = new HashSet<string>();
        var rounds = ValueFields(module).Count();
        for (var round = 0; round < rounds; round++)
        {
            var before = new Dictionary<string, JsonElement?>(input);
            var keys = await ApplyAsync(module, input, previous, header, selfId, requestSystemKeys, userCanWrite, ct, manual, beforeLookup);
            filled.UnionWith(keys);
            if (!keys.Any(k => LookupMatch.KeyOf(before.GetValueOrDefault(k)) != LookupMatch.KeyOf(input.GetValueOrDefault(k)))) break;
        }
        return filled;
    }

    private static IEnumerable<Field> ValueFields(Module module) =>
        module.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active && f.Config.Lookup?.ValueFieldId is not null);
}
