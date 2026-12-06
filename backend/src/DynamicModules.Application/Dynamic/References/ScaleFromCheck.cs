using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Lookups;

namespace DynamicModules.Application.Dynamic.References;

/// <summary>位數來源的存檔驗證：值欄位與擋下模式的公式超過位數就擋。</summary>
public class ScaleFromCheck(
    ScaleFromResolver resolver, IRecordRepository records, IModuleRepository modules, IDynamicAccessGuard guard,
    RequestLocale locale, IMessageCatalog messages)
{
    /// <param name="changedParentRefs">這次改了值的表頭參照欄位 Id：位數經它決定（$parent.&lt;參照&gt;）的欄位，值沒變也重驗（fix2 N8）。</param>
    public async Task AddErrorsAsync(
        Module module, IReadOnlyDictionary<string, JsonElement?> values, IReadOnlyDictionary<string, JsonElement?>? previous,
        IReadOnlyDictionary<string, JsonElement?>? header, IReadOnlySet<string>? mirrored, Dictionary<string, string[]> errors,
        CancellationToken ct, IReadOnlySet<long>? changedParentRefs = null)
    {
        foreach (var field in module.Blocks.SelectMany(b => b.Fields).Where(Checked))
        {
            if (mirrored?.Contains(field.Key) == true || errors.ContainsKey(field.Key)) continue;
            var from = field.Config.ScaleFrom!;
            if (previous is not null && !Changed(field.Key)
                && !(from.OwnFieldId is { } own && Changed(LookupReader.KeyOfField(own)))
                && !(from is { Parent: true, Via: [var parentRef, ..] } && changedParentRefs?.Contains(parentRef) == true)) continue;
            if (await resolver.ResolveAsync(module, field, values, header, ct) is not { } limit) continue;
            if (ScaleFromResolver.Exceeds(values.GetValueOrDefault(field.Key), limit.Scale))
                errors[field.Key] =
                [
                    Text(limit.SourceId is { } source && !await TitleVisibleAsync(source, ct)
                        ? MessageRef.Of(MessageText.ScaleExceeded, limit.Scale)
                        : MessageRef.Of(MessageText.ScaleExceededFrom, limit.Scale, limit.SourceTitle))
                ];
        }

        bool Changed(string key) =>
            LookupMatch.KeyOf(values.GetValueOrDefault(key)) != LookupMatch.KeyOf(previous!.GetValueOrDefault(key));
    }

    /// <summary>
    /// 表頭的位數欄位變小時，存檔後的完整明細（含沒送出的已存列）都要符合：不在背景改寫已存的值，請使用者先改明細。
    /// 錯誤掛在表頭欄位上。
    /// </summary>
    public Task AddParentNarrowedErrorsAsync(
        Module header, IReadOnlyDictionary<string, JsonElement?> values, IReadOnlyDictionary<string, JsonElement?>? previous,
        IReadOnlyList<(Module Child, IReadOnlyList<IReadOnlyDictionary<string, JsonElement?>> Rows)> finalDetails,
        Dictionary<string, string[]> errors, CancellationToken ct)
    {
        if (previous is null) return Task.CompletedTask;
        foreach (var (child, rows) in finalDetails)
        foreach (var field in child.Blocks.SelectMany(b => b.Fields).Where(f =>
                     f.Status == FieldStatus.Active && f.Config.ScaleFrom is { Parent: true }))
        {
            var source = header.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == field.Config.ScaleFrom!.FieldId);
            if (source is null || errors.ContainsKey(source.Key)) continue;
            if (values.GetValueOrDefault(source.Key) is not { ValueKind: JsonValueKind.Number } after) continue;
            var scale = ScaleFromResolver.Clamp(field, after.GetDecimal());
            var before = previous.GetValueOrDefault(source.Key) is { ValueKind: JsonValueKind.Number } b
                ? ScaleFromResolver.Clamp(field, b.GetDecimal())
                : int.MaxValue;
            if (scale >= before || !rows.Any(r => ScaleFromResolver.Exceeds(r.GetValueOrDefault(field.Key), scale))) continue;
            errors[source.Key] = [Text(MessageRef.Of(MessageText.ScaleSourceNarrowed, field.LabelI18n, scale))];
        }
        return Task.CompletedTask;
    }

    /// <summary>位數以系統身分讀；名稱只給讀得到來源記錄、也看得到它標題的人。</summary>
    private async Task<bool> TitleVisibleAsync(long recordId, CancellationToken ct) =>
        await RecordReadGate.ReadAsync(recordId, records, modules, guard, ct) is { } read && read.Module.TitleVisibleTo(read.Read);

    private static bool Checked(Field f) =>
        f.Status == FieldStatus.Active && f.Config.ScaleFrom is { } from
        && (f.Type is FieldType.Decimal or FieldType.Currency or FieldType.Percent || f.Type == FieldType.Formula && from.Reject);

    private string Text(MessageRef message) => message.Resolve(messages, locale.Current);
}
