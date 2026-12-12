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
    /// 有啟用欄位時只比對啟用的記錄（沒有值視同停用）。AsSystem 以系統身分讀；否則照原操作者的讀取權、資料範圍與欄位可見性
    /// （取值、比對、啟用欄位都要看得到），看不到就當查不到。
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
            // 條件的 from 目前驗證時就不准經參照；萬一經參照，asSystem: false 時也照觸發者讀（I-09）
            var raw = m.From is { } from ? await FromValueAsync(run, from, lineModule, lineValues, itemKey, ct, asUser: !lookup.AsSystem) : m.Const;
            if (LookupMatch.KeyOf(raw) is not { } key) return (null, null);
            conditions.Add((m.FieldId, key));
        }

        var perms = lookup.AsSystem ? null : await Disclosure.ModuleViewAsync(source, ct);
        var fields = source.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active).ToDictionary(f => f.Id);
        if (!fields.TryGetValue(lookup.ValueFieldId, out var valueField))
            return (null, $"查表模組「{lookup.ModuleKey}」的取值欄位 {lookup.ValueFieldId} 已不存在");
        // 取值、比對、啟用欄位任一看不到就當查不到（I-09）：只看得到取值欄位時，依隱藏欄位篩選的結果仍會透露隱藏的值
        if (!lookup.AsSystem && (perms is null || UsedFieldIds(lookup).Any(id => !fields.TryGetValue(id, out var f) || !perms.CanSee(f))))
            return (null, null);

        var found = await Lookups.RowsAsync(source, conditions, ct);
        // 資料範圍一律在資料庫判斷（hr1b，RecordScopeCheck）：本部門、記錄主體等範圍不能只比建立者
        var inScope = perms is null || perms.Records.IsAll || found.Count == 0 ? null
            : await Records.ListVisibleIdsAsync(source.Id, found.Select(r => r.Record.Id).ToList(), perms.Records, ct, includeDeleted: true);
        var rows = found
            .Where(r => inScope is null || inScope.Contains(r.Record.Id))
            .Where(r => lookup.ActiveFieldId is not { } active || r.Values.GetValueOrDefault($"f_{active}") is { ValueKind: JsonValueKind.True })
            .ToList();
        return rows.Count switch
        {
            0 => (null, null),
            1 => (rows[0].Values.GetValueOrDefault(valueField.Key), null),
            _ => (null, MessageRef.Of(MessageText.EventLookupDuplicate, run.Event.NameI18n, source.NameI18n))
        };
    }

    private static IEnumerable<long> UsedFieldIds(EventLookup lookup) =>
        lookup.Match.Select(m => m.FieldId).Append(lookup.ValueFieldId).Concat(lookup.ActiveFieldId is { } a ? [a] : []);
}
