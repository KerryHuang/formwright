using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes.Handlers;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.ConversionService;

/// <summary>
/// 轉換複製來的參照值不符目標欄位的參照守衛時改成留白，回一欄一句的提示（#178）。
/// 提示的 Key 與用法同 <see cref="ConversionParentFilter"/>，要在它之前呼叫：守衛留白的上層讓下層跟著處理。
/// 只處理來自 copy 而且轉換視窗沒有送的欄位；使用者自己送的值、看不到或不存在的目標、凍結欄位照舊交給寫入管線擋。
/// </summary>
public class ConversionGuardFilter(
    IModuleRepository modules, IDynamicAccessGuard guard, ReferenceValidator refs, ReferenceResolver resolver)
{
    /// <summary>把 <paramref name="values"/> 裡守衛不符的複製值改成 null。</summary>
    public async Task<List<(string Key, MessageRef Message)>> BlankHeaderAsync(
        Module target, EffectivePermissions perms, Dictionary<string, JsonElement?> values, IReadOnlySet<string> copied,
        CancellationToken ct)
    {
        var notices = new List<(string Key, MessageRef Message)>();
        foreach (var (field, message) in await RejectedAsync(target, target, perms, values, copied, ct))
        {
            values[field.Key] = null;
            notices.Add((field.Key, message));
        }
        return notices;
    }

    /// <summary>明細列同樣處理；<paramref name="copied"/> 是明細對應複製的欄位鍵。</summary>
    public async Task<List<(string Key, MessageRef Message)>> BlankRowsAsync(
        Module target, string lineModuleKey, List<DetailRowInput> rows, IReadOnlySet<string> copied, CancellationToken ct)
    {
        var notices = new List<(string Key, MessageRef Message)>();
        var line = await modules.GetByKeyAsync(lineModuleKey, includeChildren: true, ct);
        // 沒有權限等整個請求的失敗，交給接下來的新增回報
        if (line is null || (await guard.AuthorizeDetailAsync(target, line, PermissionAction.Add, ct)).Permissions is not { } perms)
            return notices;
        for (var i = 0; i < rows.Count; i++)
        {
            var rejected = await RejectedAsync(target, line, perms, rows[i].Values!, copied, ct);
            if (rejected.Count == 0) continue;
            var blanked = new Dictionary<string, JsonElement?>(rows[i].Values!);
            foreach (var (field, message) in rejected)
            {
                blanked[field.Key] = null;
                notices.Add(($"details.{lineModuleKey}[{i}].{field.Key}", message));
            }
            rows[i] = rows[i] with { Values = blanked };
        }
        return notices;
    }

    /// <summary>
    /// 守衛不符的複製欄位與提示。操作者看不到守衛看的欄位時，提示不提狀態、單據與欄位（vg1 設計 §7.6）。看得到時，操作者解析得到那筆記錄的標題（含看得到欄位）才點名，否則用不帶欄位與記錄名稱的句子；
    /// 句子不帶目標記錄的實際狀態值。
    /// </summary>
    private async Task<List<(Field Field, MessageRef Message)>> RejectedAsync(
        Module target, Module module, EffectivePermissions perms, IReadOnlyDictionary<string, JsonElement?> values,
        IReadOnlySet<string> copied, CancellationToken ct)
    {
        var result = new List<(Field, MessageRef)>();
        foreach (var field in module.Blocks.SelectMany(b => b.Fields)
                     .Where(f => copied.Contains(f.Key) && !perms.Frozen.ContainsKey(f.Id)))
        {
            if (values.GetValueOrDefault(field.Key) is not { ValueKind: not JsonValueKind.Null } value
                || ReferenceHandler.KeyOf(value) is not { } key || await refs.RejectedByGuardAsync(field, key, ct) is not { Rejected: true } rejection) continue;
            if (!rejection.Explainable)
            {
                result.Add((field, MessageRef.Of(MessageText.ConvertReferenceDropped)));
                continue;
            }
            var title = await ConversionParentFilter.TitleAsync(resolver, module, perms, values, field, ct);
            result.Add((field, title is not null
                ? MessageRef.Of(MessageText.ConvertGuardDropped, field.LabelI18n, title, target.NameI18n)
                : MessageRef.Of(MessageText.ConvertGuardDroppedUnnamed, target.NameI18n)));
        }
        return result;
    }
}
