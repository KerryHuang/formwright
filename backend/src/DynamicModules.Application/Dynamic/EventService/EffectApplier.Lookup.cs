using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Lookups;

namespace DynamicModules.Application.Dynamic.EventService;

/// <summary>事件查表（s3c K-02）：沿用 s2g C-01 的查表讀取（LookupReader），位置從預設鏈延伸到事件的 set。</summary>
public partial class EffectApplier
{
    /// <summary>
    /// 在查表模組找條件全部符合的一筆、取值欄位的值。任一條件的來源空白、0 筆 → 空值；超過 1 筆 → 錯誤（資料有重複，fail closed）。
    /// 有啟用欄位時只比對啟用的記錄（沒有值視同停用）。AsSystem 以系統身分讀；否則照原操作者的讀取權與資料範圍，看不到就當查不到。
    /// 錯誤訊息只帶查表模組名稱，不帶查到記錄的內容。
    /// </summary>
    private async Task<(JsonElement? Value, MessageRef? Error)> LookupValueAsync(
        EffectRun run, EventLookup lookup, Module? lineModule, IReadOnlyDictionary<string, JsonElement?>? lineValues, long itemKey, CancellationToken ct)
    {
        var source = await Modules.GetByKeyAsync(lookup.ModuleKey, includeChildren: true, ct);
        if (source is null || !source.IsReadable()) return (null, $"查表模組「{lookup.ModuleKey}」未啟用或已關閉");

        var conditions = new List<(long FieldId, string Value)>();
        foreach (var m in lookup.Match)
        {
            var raw = m.From is { } from ? await FromValueAsync(run, from, lineModule, lineValues, itemKey, ct) : m.Const;
            if (LookupMatch.KeyOf(raw) is not { } key) return (null, null);
            conditions.Add((m.FieldId, key));
        }

        var perms = lookup.AsSystem ? null : await Disclosure.ModuleViewAsync(source, ct);
        var valueField = source.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == lookup.ValueFieldId && f.Status == FieldStatus.Active);
        if (valueField is null) return (null, $"查表模組「{lookup.ModuleKey}」的取值欄位 {lookup.ValueFieldId} 已不存在");
        if (!lookup.AsSystem && (perms is null || !perms.CanSee(valueField))) return (null, null);

        var rows = (await Lookups.RowsAsync(source, conditions, ct))
            .Where(r => perms is null || perms.InScope(r.Record.OwnerUserId))
            .Where(r => lookup.ActiveFieldId is not { } active || r.Values.GetValueOrDefault($"f_{active}") is { ValueKind: JsonValueKind.True })
            .ToList();
        return rows.Count switch
        {
            0 => (null, null),
            1 => (rows[0].Values.GetValueOrDefault(valueField.Key), null),
            _ => (null, MessageRef.Of(MessageText.EventLookupDuplicate, run.Event.NameI18n, source.NameI18n))
        };
    }
}
