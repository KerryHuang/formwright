using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Lookups;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.References;

/// <summary>
/// 位數來源的存檔驗證：值欄位與擋下模式的公式超過位數就擋。錯誤只說讀者看得到的：看不到超過的欄位時掛在整筆、用通用訊息，
/// 看不到位數來源時不帶它的名稱：經參照取位數時，沿途每一層的參照欄位、中繼記錄與來源記錄的標題都看得到才算。位數本身不是機密。
/// </summary>
public class ScaleFromCheck(
    ScaleFromResolver resolver, IModuleRepository modules, IRecordGate gate, RequestLocale locale, IMessageCatalog messages)
{
    /// <param name="reader">收到錯誤的人：決定錯誤能帶哪些欄位。</param>
    /// <param name="changedParentRefs">這次改了值的表頭參照欄位 Id：位數經它決定（$parent.&lt;參照&gt;）的欄位，值沒變也重驗（fix2 N8）。</param>
    public async Task AddErrorsAsync(
        Module module, IReadOnlyDictionary<string, JsonElement?> values, IReadOnlyDictionary<string, JsonElement?>? previous,
        ErrorReader reader, IReadOnlyDictionary<string, JsonElement?>? header, IReadOnlySet<string>? mirrored, Dictionary<string, string[]> errors,
        CancellationToken ct, IReadOnlySet<long>? changedParentRefs = null)
    {
        foreach (var field in module.Blocks.SelectMany(b => b.Fields).Where(Checked))
        {
            if (mirrored?.Contains(field.Key) == true || errors.ContainsKey(field.Key)) continue;
            var from = field.Config.ScaleFrom!;
            if (previous is not null && !Changed(field.Key)
                && !(from.OwnFieldId is { } own && Changed(LookupReader.KeyOfField(own)))
                && !(from is { Parent: true, Via: [var parentRef, ..] } && changedParentRefs?.Contains(parentRef) == true)) continue;
            if (await resolver.ResolveAsync(field, values, header, ct) is not { } limit) continue;
            if (!ScaleFromResolver.Exceeds(values.GetValueOrDefault(field.Key), limit.Scale)) continue;
            if (!await reader.SeesAsync(field, ct))
            {
                errors.TryAdd(RecordValueProcessor.RecordErrorKey, [Text(MessageRef.Of(MessageText.RefParentMismatchHidden))]);
                continue;
            }
            // 位數以系統身分讀；來源記錄的標題、來源欄位的名稱只給看得到它的人
            object? name = from.Via is { Count: > 0 } via ? await SourceTitleAsync(module, from, via, limit.Path, reader, ct)
                : (await HeldFieldAsync(module, from, from.FieldId, reader, ct))?.LabelI18n;
            errors[field.Key] = [Text(name is null ? MessageRef.Of(MessageText.ScaleExceeded, limit.Scale) : MessageRef.Of(MessageText.ScaleExceededFrom, limit.Scale, name))];
        }

        bool Changed(string key) =>
            LookupMatch.KeyOf(values.GetValueOrDefault(key)) != LookupMatch.KeyOf(previous!.GetValueOrDefault(key));
    }

    /// <summary>
    /// 經參照取位數時的來源標題：起點的參照欄位、每一筆中繼記錄與它往下一層的參照欄位都要看得到，來源記錄的標題才能說；
    /// 否則看得到終點的人會從標題得知中間那段看不到的關係。
    /// </summary>
    private async Task<string?> SourceTitleAsync(
        Module module, ScaleFromConfig from, IReadOnlyList<long> via, IReadOnlyList<long> path, ErrorReader reader, CancellationToken ct)
    {
        if (path.Count != via.Count || await HeldFieldAsync(module, from, via[0], reader, ct) is null) return null;
        var seen = await gate.FindManyAsync(path, ct);
        for (var i = 0; i < path.Count - 1; i++)
            if (seen.GetValueOrDefault(path[i]) is not { } step
                || step.View.Module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == via[i + 1]) is not { } next || !step.CanSee(next)) return null;
        return seen.GetValueOrDefault(path[^1])?.Title is { Length: > 0 } title ? title : null;
    }

    /// <summary>位數設定在本列或表頭上的那個欄位；讀者看不到回 null。表頭欄位的可見性取自表頭模組，不在明細的權限裡。</summary>
    private async Task<Field?> HeldFieldAsync(Module module, ScaleFromConfig from, long fieldId, ErrorReader reader, CancellationToken ct)
    {
        if (!from.Parent)
            return module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == fieldId) is { } own && await reader.SeesAsync(own, ct) ? own : null;
        return await reader.SeesRecordAsync(ct) && ModuleRelations.ParentKeyOf(module) is { } key && await modules.GetByKeyAsync(key, includeChildren: true, ct) is { } parent
            && parent.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == fieldId) is { } source
            && await gate.OpenForMessageAsync(parent, ct) is { } view && view.CanSee(source) ? source : null;
    }

    /// <summary>
    /// 表頭的位數欄位變小時，存檔後的完整明細（含沒送出的已存列）都要符合：不在背景改寫已存的值，請使用者先改明細。
    /// 錯誤掛在表頭欄位上；超過的明細欄位讀者看不到時只說「有明細」。
    /// </summary>
    /// <param name="reader">收到錯誤的人對表頭看得到什麼；<paramref name="finalDetails"/> 各帶自己那一層的。</param>
    public async Task AddParentNarrowedErrorsAsync(
        Module header, IReadOnlyDictionary<string, JsonElement?> values, IReadOnlyDictionary<string, JsonElement?>? previous,
        ErrorReader reader, IReadOnlyList<(Module Child, ErrorReader Reader, IReadOnlyList<IReadOnlyDictionary<string, JsonElement?>> Rows)> finalDetails,
        Dictionary<string, string[]> errors, CancellationToken ct)
    {
        if (previous is null) return;
        foreach (var (child, childReader, rows) in finalDetails)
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
            if (!await reader.SeesAsync(source, ct)) errors.TryAdd(RecordValueProcessor.RecordErrorKey, [Text(MessageRef.Of(MessageText.RefParentMismatchHidden))]);
            else errors[source.Key] = [Text(await childReader.SeesAsync(field, ct) ? MessageRef.Of(MessageText.ScaleSourceNarrowed, field.LabelI18n, scale)
                : MessageRef.Of(MessageText.ScaleSourceNarrowedHidden, scale))];
        }
    }

    private static bool Checked(Field f) =>
        f.Status == FieldStatus.Active && f.Config.ScaleFrom is { } from
        && (f.Type is FieldType.Decimal or FieldType.Currency or FieldType.Percent || f.Type == FieldType.Formula && from.Reject);

    private string Text(MessageRef message) => message.Resolve(messages, locale.Current);
}
