using System.Text.Json;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.ConversionService;

/// <summary>
/// 由目標單據即時算出每個來源明細列已轉多少，不另存計數器，所以目標單據改量、刪除、取消都自動反映。
/// 路徑：目標表頭（參照來源表頭、未刪除、不在目標狀態機的取消類狀態）→ 目標明細（未刪除）→ 追溯欄位等於來源明細列 Id 的列，加總數量。
/// 已轉量（剩餘量）只有這一條路徑：<see cref="ConvertedForLinesAsync"/> 也是先找回來源表頭再走 <see cref="ConvertedAsync"/>（pb1 計畫 Task 2）。
/// </summary>
public class ConversionLedger(IRecordRepository records, IModuleRepository modules)
{
    /// <summary>來源表頭已轉出的目標表頭（未刪除，依 Id 遞增），含取消類的；升級計數等既有呼叫端用。</summary>
    public async Task<IReadOnlyList<Record>> TargetsOfAsync(Conversion conversion, long sourceId, CancellationToken ct) =>
        (await records.ListByRefAsync(conversion.Definition.Header.SourceFieldId, sourceId.ToString(), ct)).OrderBy(r => r.Id).ToList();

    /// <summary>
    /// 佔量的目標表頭（pb1 設計 D-07）：<see cref="TargetsOfAsync"/> 再排除處於 <paramref name="targetModule"/> 狀態機取消類狀態的；
    /// 目標模組沒有狀態機時兩者相同。
    /// </summary>
    public async Task<IReadOnlyList<Record>> ActiveTargetsOfAsync(Conversion conversion, Module targetModule, long sourceId, CancellationToken ct)
    {
        var targets = await TargetsOfAsync(conversion, sourceId, ct);
        return targetModule.Workflow is not { } wf ? targets
            : targets.Where(r => !wf.IsCancelled(RecordValueProcessor.Parse(r.ValuesJson))).ToList();
    }

    /// <summary>每個來源明細列 Id → 已轉數量（沒轉過的不在字典裡）；只算佔量的目標（<see cref="ActiveTargetsOfAsync"/>）。</summary>
    public async Task<Dictionary<long, decimal>> ConvertedAsync(
        Conversion conversion, Module targetModule, Module targetLineModule, long sourceId, CancellationToken ct)
    {
        var lines = conversion.Definition.Lines!;
        var detailField = ModuleRelations.DetailFieldOf(targetLineModule)!;
        var fromKey = $"f_{lines.SourceLineFieldId}";
        var qtyKey = $"f_{lines.Quantity.To}";
        var converted = new Dictionary<long, decimal>();
        foreach (var header in await ActiveTargetsOfAsync(conversion, targetModule, sourceId, ct))
            foreach (var row in await records.ListByRefAsync(detailField.Id, header.Id.ToString(), ct))
            {
                var values = RecordValueProcessor.Parse(row.ValuesJson);
                if (NumberOf(values, fromKey) is not { } from) continue;
                converted[(long)from] = converted.GetValueOrDefault((long)from) + (NumberOf(values, qtyKey) ?? 0);
            }
        return converted;
    }

    /// <summary>
    /// 指定來源明細列的已轉數量（給寫入時重驗數量上限用，pb1 Task 3）。和 <see cref="ConvertedAsync"/> 同一條路徑：
    /// 來源列 → 它的來源表頭（明細的表頭參照）→ <see cref="ConvertedAsync"/> → 只取要的列。已刪除或找不到表頭的來源列不在結果裡。
    /// virtual：測試以計數版驗證「寫入沒碰到轉換相關模組時不呼叫帳本」。
    /// </summary>
    public virtual async Task<Dictionary<long, decimal>> ConvertedForLinesAsync(
        Conversion conversion, Module targetModule, Module targetLineModule, IReadOnlyCollection<long> sourceLineIds, CancellationToken ct)
    {
        var result = new Dictionary<long, decimal>();
        if (sourceLineIds.Count == 0) return result;
        var sourceLineModule = await modules.GetByKeyAsync(conversion.Definition.Lines!.SourceModuleKey, includeChildren: true, ct);
        if (sourceLineModule is null || ModuleRelations.DetailFieldOf(sourceLineModule) is not { } parentField) return result;
        var wanted = sourceLineIds.ToHashSet();
        var headers = new HashSet<long>();
        foreach (var id in wanted)
            if (await records.GetAsync(id, ct) is { } line && line.ModuleId == sourceLineModule.Id
                && NumberOf(RecordValueProcessor.Parse(line.ValuesJson), parentField.Key) is { } header)
                headers.Add((long)header);
        foreach (var header in headers.Order())
            foreach (var (lineId, qty) in await ConvertedAsync(conversion, targetModule, targetLineModule, header, ct))
                if (wanted.Contains(lineId)) result[lineId] = qty;
        return result;
    }

    /// <summary>
    /// 已轉出的目標表頭數（套件更新設計 T48、§22.2）：目標模組裡表頭追溯欄位有值的未刪除記錄。只判斷有沒有轉出過，
    /// 手動填了參照的單也算進去（偏保守）。追溯欄位是參照，一定有索引，在資料庫端計數（審查 S5）。
    /// </summary>
    public Task<int> ConvertedHeadersAsync(long targetModuleId, long sourceFieldId, CancellationToken ct) =>
        records.CountByRefFieldAsync(targetModuleId, sourceFieldId, ct);

    public static decimal? NumberOf(IReadOnlyDictionary<string, JsonElement?> values, string key) =>
        values.TryGetValue(key, out var v) && v is { ValueKind: JsonValueKind.Number } n && n.TryGetDecimal(out var d) ? d : null;
}
