using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Lookups;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.References;

/// <summary>
/// 查表候選的存檔驗證：照真實值擋，錯誤只說讀者看得到的。看不到本筆欄位時掛在整筆、用通用訊息；
/// 看得到欄位但看不到目標時不帶標題也不帶 id。
/// </summary>
public class LookupCandidateCheck(LookupCandidates candidates, IRecordGate gate, RequestLocale locale, IMessageCatalog messages)
{
    /// <summary>
    /// 只在本欄位值有變、查表引用的本模組欄位有變、或 $self 查表而本次明細列有影響時檢查；沒變的既有值照存。
    /// <paramref name="details"/> 是表頭這次存檔的明細集合；鏡像沖銷（mirrored）照抄不驗。
    /// </summary>
    /// <param name="reader">收到錯誤的人：決定錯誤能不能帶欄位。</param>
    public async Task AddErrorsAsync(
        Module module, IReadOnlyDictionary<string, JsonElement?> values, IReadOnlyDictionary<string, JsonElement?>? previous, ErrorReader reader,
        IReadOnlyDictionary<string, JsonElement?>? header, long? selfId, IReadOnlyList<DetailSet>? details,
        IReadOnlySet<string>? mirrored, Dictionary<string, string[]> errors, CancellationToken ct)
    {
        foreach (var field in module.Blocks.SelectMany(b => b.Fields)
                     .Where(f => f is { Status: FieldStatus.Active, Type: FieldType.Reference } && f.Config.Lookup?.LimitsTargets() == true))
        {
            var lookup = field.Config.Lookup!;
            if (mirrored?.Contains(field.Key) == true || errors.ContainsKey(field.Key)) continue;
            if (LookupCandidates.Id(values.GetValueOrDefault(field.Key)) is not { } id) continue;
            var set = LookupCandidates.IsSelf(lookup) ? details?.FirstOrDefault(s => s.Child.Id == lookup.ModuleId) : null;
            var changed = previous is null
                || Changed(field.Key)
                || lookup.OwnFieldIds().Select(LookupReader.KeyOfField).Any(Changed)
                || set is not null && RowsAffected(set, lookup);
            if (!changed) continue;
            if (await candidates.AllowsAsync(module, field, values.GetValueOrDefault(field.Key), values, header, selfId,
                    set?.FinalRows(), ct)) continue;
            if (!await reader.SeesAsync(field, ct))
            {
                errors.TryAdd(RecordValueProcessor.RecordErrorKey, [Text(MessageRef.Of(MessageText.RefParentMismatchHidden))]);
                continue;
            }
            errors[field.Key] = [Text((await gate.FindReferencedAsync(field, id, ct))?.Title is { Length: > 0 } title
                ? MessageRef.Of(MessageText.LookupNotCandidate, title, field.LabelI18n)
                : MessageRef.Of(MessageText.LookupNotCandidateHidden, field.LabelI18n))];
        }

        bool Changed(string key) =>
            LookupMatch.KeyOf(values.GetValueOrDefault(key)) != LookupMatch.KeyOf(previous?.GetValueOrDefault(key));
    }

    /// <summary>明細列有新增、刪除，或改了候選欄位。</summary>
    private static bool RowsAffected(DetailSet set, LookupConfig lookup)
    {
        var key = LookupReader.KeyOfField(lookup.CandidateFieldId!.Value);
        return set.Changes.Any(c => c.Before is null || c.After is null
            || LookupMatch.KeyOf(c.Before.GetValueOrDefault(key)) != LookupMatch.KeyOf(c.After.GetValueOrDefault(key)));
    }

    private string Text(MessageRef message) => message.Resolve(messages, locale.Current);
}
