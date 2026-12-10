using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Data;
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
/// 查表候選（Config.Lookup 的 candidates 模式，s2g1 C-01；只做啟用過濾時沒有候選集合，只看啟用欄位）。以系統身分讀、只回 Id 集合，不洩漏記錄內容。
/// 值與表頭以 Field.Key 為鍵。
/// </summary>
public class LookupCandidates(
    LookupReader reader, IModuleRepository modules, IRecordRepository records, RequestLocale locale, IMessageCatalog messages,
    ISystemIdentity system)
{
    private static bool IsSelf(LookupConfig lookup) => lookup.Match.Any(m => m.EqSpecial == LookupMatchItem.Self);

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
        return (await records.ListWhereValuesInAsync(module.Id, [], null, ct))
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

    /// <summary>
    /// 存檔驗證。只在本欄位值有變、查表引用的本模組欄位有變、或 $self 查表而本次明細列有影響時檢查；沒變的既有值照存。
    /// <paramref name="details"/> 是表頭這次存檔的明細集合；鏡像沖銷（mirrored）照抄不驗。
    /// </summary>
    public async Task AddErrorsAsync(
        Module module, IReadOnlyDictionary<string, JsonElement?> values, IReadOnlyDictionary<string, JsonElement?>? previous,
        IReadOnlyDictionary<string, JsonElement?>? header, long? selfId, IReadOnlyList<RecordService.DetailSet>? details,
        IReadOnlySet<string>? mirrored, Dictionary<string, string[]> errors, CancellationToken ct)
    {
        foreach (var field in module.Blocks.SelectMany(b => b.Fields)
                     .Where(f => f is { Status: FieldStatus.Active, Type: FieldType.Reference } && f.Config.Lookup?.LimitsTargets() == true))
        {
            var lookup = field.Config.Lookup!;
            if (mirrored?.Contains(field.Key) == true || errors.ContainsKey(field.Key)) continue;
            if (Id(values.GetValueOrDefault(field.Key)) is not { } id) continue;
            var set = IsSelf(lookup) ? details?.FirstOrDefault(s => s.Child.Id == lookup.ModuleId) : null;
            var changed = previous is null
                || Changed(field.Key)
                || lookup.OwnFieldIds().Select(LookupReader.KeyOfField).Any(Changed)
                || set is not null && RowsAffected(set, lookup);
            if (!changed) continue;
            if (await AllowsAsync(module, field, values.GetValueOrDefault(field.Key), values, header, selfId,
                    set?.FinalRows(), ct)) continue;
            var title = await VisibleTitleAsync(id, ct);
            errors[field.Key] =
            [
                MessageRef.Of(MessageText.LookupNotCandidate,
                        string.IsNullOrEmpty(title) ? id.ToString(CultureInfo.InvariantCulture) : title, field.LabelI18n)
                    .Resolve(messages, locale.Current)
            ];
        }

        bool Changed(string key) =>
            LookupMatch.KeyOf(values.GetValueOrDefault(key)) != LookupMatch.KeyOf(previous?.GetValueOrDefault(key));
    }

    /// <summary>
    /// 錯誤訊息用的標題。守衛以系統身分判斷，但只有操作者讀得到那筆記錄（讀取權、資料範圍、標題欄位可見）時才帶標題，
    /// 否則回 null，訊息改用請求本來就帶著的 Id。事件回寫等系統身分下的寫入也照原操作者判斷：錯誤會原樣回給操作者。
    /// </summary>
    private async Task<string?> VisibleTitleAsync(long id, CancellationToken ct)
    {
        using var asOperator = system.Suspend();
        return await records.GetAsync(id, ct) is { DeleteFlag: false } record
            && await reader.ModuleAsync(record.ModuleId, ct) is { } target
            && await reader.ReadPermissionsAsync(target, ct) is { } perms
            && perms.InScope(record.OwnerUserId) && target.TitleVisibleTo(perms)
                ? record.Title
                : null;
    }

    /// <summary>明細列有新增、刪除，或改了候選欄位。</summary>
    private static bool RowsAffected(RecordService.DetailSet set, LookupConfig lookup)
    {
        var key = LookupReader.KeyOfField(lookup.CandidateFieldId!.Value);
        return set.Changes.Any(c => c.Before is null || c.After is null
            || LookupMatch.KeyOf(c.Before.GetValueOrDefault(key)) != LookupMatch.KeyOf(c.After.GetValueOrDefault(key)));
    }

    private static long? Id(JsonElement? value) =>
        long.TryParse(LookupMatch.KeyOf(value), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;
}
