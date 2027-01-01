using DynamicModules.Domain.Authorization;
using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Lookups;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.References;

/// <summary>查表候選的集合。Except 時 Ids 是要排除的；ActiveFieldId 是目標模組的啟用欄位。</summary>
public sealed record LookupAllowed(IReadOnlySet<long> Ids, bool Except, long? ActiveFieldId)
{
    public bool Allows(long id, bool targetActive) => targetActive && (Except ? !Ids.Contains(id) : Ids.Contains(id));
}

/// <summary>
/// 查表候選（Config.Lookup 的 candidates 模式，s2g1 C-01；只做啟用過濾時沒有候選集合，只看啟用欄位）。以系統身分讀、只回 Id 集合，不洩漏記錄內容；錯誤訊息在 <see cref="LookupCandidateCheck"/>。
/// 值與表頭以 Field.Key 為鍵。
/// </summary>
public class LookupCandidates(LookupReader reader, IModuleRepository modules, IRecordRepository records)
{
    internal static bool IsSelf(LookupConfig lookup) => lookup.Match.Any(m => m.EqSpecial == LookupMatchItem.Self);

    /// <returns>null 表示「不限制」（任一查表條件的來源空白）；呼叫端仍要套啟用欄位。</returns>
    public async Task<LookupAllowed?> AllowedIdsAsync(
        Module module, Field field, IReadOnlyDictionary<string, JsonElement?> row, IReadOnlyDictionary<string, JsonElement?>? header,
        long? selfId, IReadOnlyList<IReadOnlyDictionary<string, JsonElement?>>? ownDetailRows, CancellationToken ct)
    {
        if (field.Config.Lookup is not { CandidateFieldId: { } candidateId } lookup) return null;
        var matched = new List<IReadOnlyDictionary<string, JsonElement?>>();
        if (IsSelf(lookup))
        {
            // $self：本筆自己的明細列。有這次存檔後的完整集合就用它；新記錄沒有列
            var others = lookup.Match.Where(m => m.EqSpecial is null).ToList();
            if (LookupReader.Conditions(lookup with { Match = others }, row, header, selfId) is not { } fixedConditions) return null;
            if (ownDetailRows is not null)
                matched.AddRange(ownDetailRows.Where(r => fixedConditions.All(c =>
                    LookupMatch.KeyOf(r.GetValueOrDefault(LookupReader.KeyOfField(c.FieldId))) == c.Value)));
            else if (selfId is not null && await reader.ModuleAsync(lookup.ModuleId, ct) is { } source
                && LookupReader.Conditions(lookup, row, header, selfId) is { } conditions)
                matched.AddRange((await reader.RowsAsync(source, conditions, ct)).Select(r => r.Values));
        }
        else
        {
            if (LookupReader.Conditions(lookup, row, header, selfId) is not { } conditions) return null;
            if (await reader.ModuleAsync(lookup.ModuleId, ct) is { } source)
                matched.AddRange((await reader.RowsAsync(source, conditions, ct)).Select(r => r.Values));
        }

        var key = LookupReader.KeyOfField(candidateId);
        var ids = new HashSet<long>();
        foreach (var values in matched)
            if (Id(values.GetValueOrDefault(key)) is { } id) ids.Add(id);
        if (!lookup.Except && lookup.Baseline is not null
            && Id(await reader.BaselineValueAsync(lookup with { AsSystem = true }, row, ct)) is { } baseline)
            ids.Add(baseline);
        return new LookupAllowed(ids, lookup.Except, lookup.ActiveFieldId);
    }

    /// <summary>目標模組裡啟用欄位為否的記錄（沒有值的當啟用）。</summary>
    public async Task<IReadOnlySet<long>> InactiveIdsAsync(Field field, CancellationToken ct)
    {
        var none = new HashSet<long>();
        if (field.Config is not { Lookup.ActiveFieldId: { } activeId, RefTarget: { } target }) return none;
        if (await modules.GetByKeyAsync(target.Key, includeChildren: false, ct) is not { } listed
            || await reader.ModuleAsync(listed.Id, ct) is not { } module) return none;
        var key = LookupReader.KeyOfField(activeId);
        return (await records.ListWhereValuesInAsync(module.Id, [], RecordScope.All, ct))
            .Where(r => RecordValueProcessor.Parse(r.ValuesJson).GetValueOrDefault(key) is { ValueKind: JsonValueKind.False })
            .Select(r => r.Id).ToHashSet();
    }

    public async Task<bool> AllowsAsync(
        Module module, Field field, JsonElement? value, IReadOnlyDictionary<string, JsonElement?> row,
        IReadOnlyDictionary<string, JsonElement?>? header, long? selfId,
        IReadOnlyList<IReadOnlyDictionary<string, JsonElement?>>? ownDetailRows, CancellationToken ct)
    {
        if (Id(value) is not { } id) return true;
        var active = !(await InactiveIdsAsync(field, ct)).Contains(id);
        return await AllowedIdsAsync(module, field, row, header, selfId, ownDetailRows, ct) is { } allowed
            ? allowed.Allows(id, active)
            : active;
    }

    internal static long? Id(JsonElement? value) =>
        long.TryParse(LookupMatch.KeyOf(value), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;
}
