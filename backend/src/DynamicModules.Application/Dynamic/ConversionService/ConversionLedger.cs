using System.Text.Json;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.ConversionService;

/// <summary>
/// 由目標單據即時算出每個來源明細列已轉多少，不另存計數器，所以目標單據改量、刪除、取消都自動反映。佔量的目標表頭：未刪除、不在目標狀態機的取消類狀態。
/// 兩條路徑依目標明細的追溯欄位決定（pb1 設計 TD-05）：
/// - 整數追溯：目標表頭（表頭追溯＝來源表頭、佔量）→ 目標明細（未刪除）→ 追溯欄位等於來源明細列 Id 的列，加總數量。
/// - 明細追溯（lineTrace 參照）：以參照索引直接查追溯欄位等於來源明細列 Id 的目標明細（未刪除），再過濾表頭佔量；不比對表頭追溯。
/// <see cref="ConvertedAsync"/> 與 <see cref="ConvertedForLinesAsync"/> 在同一種追溯下走同一條路徑，結果一致（pb1 計畫 Task 2、4）。
/// </summary>
public class ConversionLedger(IRecordRepository records, IModuleRepository modules)
{
    /// <summary>來源表頭已轉出的目標表頭（未刪除，依 Id 遞增），含取消類的；<see cref="ActiveTargetsOfAsync"/> 由它再排除取消類。</summary>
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

    /// <summary>
    /// 讀者看得到的佔量目標表頭（#538）：候選取自 <see cref="TargetsOfAsync"/>，範圍判斷與取值同一次查詢（<see cref="IRecordRepository.ListInScopeAsync"/>），
    /// 刪除與取消類狀態也依那次查到的值判斷；不用第一次不帶範圍讀到的值回應讀者。依 Id 遞增。
    /// </summary>
    public async Task<IReadOnlyList<Record>> VisibleActiveTargetsOfAsync(
        Conversion conversion, Module targetModule, long sourceId, RecordScope scope, CancellationToken ct)
    {
        var ids = (await TargetsOfAsync(conversion, sourceId, ct)).Select(r => r.Id).ToList();
        return (await records.ListInScopeAsync(targetModule.Id, ids, scope, ct))
            .Where(r => !r.DeleteFlag && targetModule.Workflow?.IsCancelled(RecordValueProcessor.Parse(r.ValuesJson)) != true)
            .OrderBy(r => r.Id).ToList();
    }

    /// <summary>目標明細的追溯欄位是明細追溯參照（lineTrace）時走參照索引（TD-05）；否則是整數追溯。</summary>
    public static bool IsLineTrace(Conversion conversion, Module targetLineModule) =>
        targetLineModule.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == conversion.Definition.Lines?.SourceLineFieldId)
            is { Type: FieldType.Reference, Config.Relation: ReferenceRelation.LineTrace };

    /// <summary>每個來源明細列 Id → 已轉數量（沒轉過的不在字典裡）；只算佔量的目標（<see cref="ActiveTargetsOfAsync"/>）。</summary>
    public async Task<Dictionary<long, decimal>> ConvertedAsync(
        Conversion conversion, Module targetModule, Module targetLineModule, long sourceId, CancellationToken ct)
    {
        var lines = conversion.Definition.Lines!;
        if (IsLineTrace(conversion, targetLineModule))
        {
            var sourceLineModule = await modules.GetByKeyAsync(lines.SourceModuleKey, includeChildren: true, ct);
            if (sourceLineModule is null || ModuleRelations.DetailFieldOf(sourceLineModule) is not { } sourceParent) return [];
            var sourceLines = (await records.ListByRefAsync(sourceParent.Id, sourceId.ToString(), ct)).Select(r => r.Id).ToList();
            return await LineTraceConvertedAsync(conversion, targetModule, targetLineModule, sourceLines, ct);
        }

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
    /// 整數追溯時，來源列（一次批次讀）→ 它們的來源表頭（明細的表頭參照）→ 每個表頭一次 <see cref="ConvertedAsync"/> → 只取要的列；
    /// 明細追溯時直接查參照索引。已刪除或找不到表頭的來源列不在結果裡。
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
        var live = await records.ListByIdsAsync(sourceLineModule.Id, wanted, ct);
        if (IsLineTrace(conversion, targetLineModule))
            return await LineTraceConvertedAsync(conversion, targetModule, targetLineModule, live.Select(l => l.Id).ToList(), ct);

        var headers = new SortedSet<long>();
        foreach (var line in live)
            if (NumberOf(RecordValueProcessor.Parse(line.ValuesJson), parentField.Key) is { } header) headers.Add((long)header);
        foreach (var header in headers)
            foreach (var (lineId, qty) in await ConvertedAsync(conversion, targetModule, targetLineModule, header, ct))
                if (wanted.Contains(lineId)) result[lineId] = qty;
        return result;
    }

    /// <summary>明細追溯：追溯欄位等於這些來源列的目標明細（未刪除），表頭佔量才算（表頭一次批次讀）。</summary>
    private async Task<Dictionary<long, decimal>> LineTraceConvertedAsync(
        Conversion conversion, Module targetModule, Module targetLineModule, IReadOnlyCollection<long> sourceLineIds, CancellationToken ct)
    {
        var converted = new Dictionary<long, decimal>();
        if (sourceLineIds.Count == 0 || ModuleRelations.DetailFieldOf(targetLineModule) is not { } detailField) return converted;
        var lines = conversion.Definition.Lines!;
        var fromKey = $"f_{lines.SourceLineFieldId}";
        var qtyKey = $"f_{lines.Quantity.To}";
        var rows = (await records.ListByRefKeysAsync(lines.SourceLineFieldId, sourceLineIds.Select(id => id.ToString()).ToList(), ct))
            .Select(r => RecordValueProcessor.Parse(r.ValuesJson)).ToList();
        var headerIds = rows.Select(v => NumberOf(v, detailField.Key)).OfType<decimal>().Select(h => (long)h).ToHashSet();
        var occupying = (await records.ListByIdsAsync(targetModule.Id, headerIds, ct))
            .Where(h => targetModule.Workflow?.IsCancelled(RecordValueProcessor.Parse(h.ValuesJson)) != true)
            .Select(h => h.Id).ToHashSet();
        foreach (var values in rows)
        {
            if (NumberOf(values, fromKey) is not { } from || NumberOf(values, detailField.Key) is not { } header
                || !occupying.Contains((long)header)) continue;
            converted[(long)from] = converted.GetValueOrDefault((long)from) + (NumberOf(values, qtyKey) ?? 0);
        }
        return converted;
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
