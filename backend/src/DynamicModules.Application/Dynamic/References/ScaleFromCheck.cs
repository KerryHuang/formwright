using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Common.Security;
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
/// 看不到位數來源（欄位或記錄）時不帶它的名稱；位數本身不是機密。
/// </summary>
public class ScaleFromCheck(
    ScaleFromResolver resolver, IModuleRepository modules, IRecordGate gate, RequestLocale locale, IMessageCatalog messages)
{
    /// <param name="perms">送值的人對這個模組的權限：決定錯誤能帶哪些欄位。</param>
    /// <param name="changedParentRefs">這次改了值的表頭參照欄位 Id：位數經它決定（$parent.&lt;參照&gt;）的欄位，值沒變也重驗（fix2 N8）。</param>
    public async Task AddErrorsAsync(
        Module module, IReadOnlyDictionary<string, JsonElement?> values, IReadOnlyDictionary<string, JsonElement?>? previous,
        EffectivePermissions perms, IReadOnlyDictionary<string, JsonElement?>? header, IReadOnlySet<string>? mirrored, Dictionary<string, string[]> errors,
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
            if (!perms.CanSee(field))
            {
                errors.TryAdd(RecordValueProcessor.RecordErrorKey, [Text(MessageRef.Of(MessageText.RefParentMismatchHidden))]);
                continue;
            }
            // 位數以系統身分讀；來源記錄的標題、來源欄位的名稱只給看得到它的人
            object? name = limit.SourceId is { } source ? (await gate.FindAsync(source, ct))?.Title : (await SourceFieldAsync(module, from, perms, ct))?.LabelI18n;
            errors[field.Key] = [Text(name is null ? MessageRef.Of(MessageText.ScaleExceeded, limit.Scale) : MessageRef.Of(MessageText.ScaleExceededFrom, limit.Scale, name))];
        }

        bool Changed(string key) =>
            LookupMatch.KeyOf(values.GetValueOrDefault(key)) != LookupMatch.KeyOf(previous!.GetValueOrDefault(key));
    }

    /// <summary>位數在本列或表頭上時的來源欄位；讀者看不到回 null。表頭欄位的可見性取自表頭模組，不在明細的權限裡。</summary>
    private async Task<Field?> SourceFieldAsync(Module module, ScaleFromConfig from, EffectivePermissions perms, CancellationToken ct)
    {
        if (!from.Parent) return module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == from.FieldId && perms.CanSee(f));
        return ModuleRelations.ParentKeyOf(module) is { } key && await modules.GetByKeyAsync(key, includeChildren: true, ct) is { } parent
            && parent.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == from.FieldId) is { } source
            && await gate.OpenForMessageAsync(parent, ct) is { } view && view.CanSee(source) ? source : null;
    }

    /// <summary>
    /// 表頭的位數欄位變小時，存檔後的完整明細（含沒送出的已存列）都要符合：不在背景改寫已存的值，請使用者先改明細。
    /// 錯誤掛在表頭欄位上；超過的明細欄位讀者看不到時只說「有明細」。
    /// </summary>
    /// <param name="perms">送值的人對表頭的權限；<paramref name="finalDetails"/> 各帶自己那一層的。</param>
    public Task AddParentNarrowedErrorsAsync(
        Module header, IReadOnlyDictionary<string, JsonElement?> values, IReadOnlyDictionary<string, JsonElement?>? previous,
        EffectivePermissions perms, IReadOnlyList<(Module Child, EffectivePermissions Perms, IReadOnlyList<IReadOnlyDictionary<string, JsonElement?>> Rows)> finalDetails,
        Dictionary<string, string[]> errors, CancellationToken ct)
    {
        if (previous is null) return Task.CompletedTask;
        foreach (var (child, childPerms, rows) in finalDetails)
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
            if (!perms.CanSee(source)) errors.TryAdd(RecordValueProcessor.RecordErrorKey, [Text(MessageRef.Of(MessageText.RefParentMismatchHidden))]);
            else errors[source.Key] = [Text(childPerms.CanSee(field) ? MessageRef.Of(MessageText.ScaleSourceNarrowed, field.LabelI18n, scale)
                : MessageRef.Of(MessageText.ScaleSourceNarrowedHidden, scale))];
        }
        return Task.CompletedTask;
    }

    private static bool Checked(Field f) =>
        f.Status == FieldStatus.Active && f.Config.ScaleFrom is { } from
        && (f.Type is FieldType.Decimal or FieldType.Currency or FieldType.Percent || f.Type == FieldType.Formula && from.Reject);

    private string Text(MessageRef message) => message.Resolve(messages, locale.Current);
}
