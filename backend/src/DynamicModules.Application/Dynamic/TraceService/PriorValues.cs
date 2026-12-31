using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.ConversionService;
using DynamicModules.Application.Dynamic.FieldService.Data;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.Rollups;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Formulas;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.Rollups;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.TraceService;

/// <summary>
/// 升級這一版才新增（或重新啟用，停用期間值沒有更新）的欄位，套在升級前的資料上會是多少（ac2r 設計 §18）：重算後判斷「有沒有比升級前更不合規則」時，
/// 升級前沒有這些欄位，當成 0 會把原本就超出的資料看成這次才變差。履約、彙總、公式照新的定義用寫入前的來源值算；
/// 一般欄位沒有舊值可推，視同升級前就是現在的值。既有欄位一律用升級前的存值，不重算——公式改了造成的差異就是要看出來。
/// </summary>
public sealed class PriorValues(
    ITraceTotalRepository repo, IModuleRepository modules, IRecordRepository records, TraceTotalCalculator calculator, RollupRecalc rollups,
    FrozenRecordsLoader frozenLoader, FieldTypeRegistry registry, Common.Time.IBusinessTime time)
{
    private sealed record Added(Module Module, List<long> Ids, HashSet<long> Totals, List<(Field Rollup, Field Link, Module Source)> Rollups, HashSet<long> Formulas,
        Module? Header, Dictionary<long, HashSet<string>> Blank)
    {
        /// <summary>金額位數只依參照與整數欄位，不隨各輪計算改變，每筆只解析一次。</summary>
        public Dictionary<long, Dictionary<string, int>?> Scales { get; } = [];
    }

    /// <summary>
    /// 把 <paramref name="merged"/>（合併後的寫入）的寫入前值補上這次新增的欄位；<paramref name="existing"/> 是升級開始前就啟用中的欄位 Id。
    /// 擁有者關閉中的模組不寫回履約值，<paramref name="closedToo"/> 為 false 時照樣不補，前後才比得起來。
    /// </summary>
    public async Task<Dictionary<long, JournalEntry>> FillAsync(
        IEnumerable<JournalEntry> merged, IReadOnlySet<long> existing, bool closedToo, CancellationToken ct)
    {
        var work = merged.ToDictionary(e => e.RecordId);
        var plans = new List<Added>();
        foreach (var group in work.Values.Where(e => e.BeforeValues is not null).GroupBy(e => e.ModuleId).ToList())
            if (await PlanAsync(group.Key, [.. group], existing, closedToo, work, ct) is { } plan) plans.Add(plan);
        if (plans.Count == 0) return work;

        var sources = new List<TraceSource>();
        var totals = plans.SelectMany(p => p.Totals).ToHashSet();
        foreach (var target in (await repo.ListSourcesAsync(ct)).Where(s => totals.Contains(s.TargetFieldId)).GroupBy(s => s.TargetModuleId))
        {
            var resolved = new List<TraceSource>();
            foreach (var row in target)
                if ((await calculator.ResolveAsync(row, ct)).Source is { } source) resolved.Add(source);
            if (resolved.Count == target.Count()) sources.AddRange(resolved);   // 有依賴失效的目標整個不寫回，新欄位沒有值，前值也不補
        }

        // 新欄位之間會互相引用（公式 → 履約 → 公式 → 彙總），一輪推進一層，直到不再變動；引用沒有循環，輪數不超過新欄位數
        for (var round = plans.Sum(p => p.Totals.Count + p.Rollups.Count + p.Formulas.Count); round >= 0; round--)
        {
            var changed = false;
            foreach (var plan in plans) changed |= await StepAsync(plan, sources, work, ct);
            if (!changed) break;
        }
        return work;
    }

    /// <summary>找出一個模組新增的欄位，一般欄位直接補好；沒有要計算的欄位回 null。</summary>
    private async Task<Added?> PlanAsync(long moduleId, List<JournalEntry> entries, IReadOnlySet<long> existing, bool closedToo,
        Dictionary<long, JournalEntry> work, CancellationToken ct)
    {
        if (await modules.GetByIdAsync(moduleId, includeChildren: true, ct) is not { } module) return null;
        var added = module.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active && !existing.Contains(f.Id)).ToList();
        if (added.Count == 0) return null;
        var totals = TraceTotalSnapshot.TraceFields(module).Where(f => !existing.Contains(f.Id)).Select(f => f.Id).ToHashSet();
        var formulas = added.Where(f => f.Type == FieldType.Formula).ToList();
        var links = new List<(Field, Field, Module)>();
        foreach (var rollup in added.Where(f => f is { Type: FieldType.Rollup, Config.Rollup: not null }))
            if (await modules.GetByFieldIdAsync(rollup.Config.Rollup!.SourceFieldId, ct) is { } source
                && source.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == rollup.Config.Rollup.SourceFieldId) is { } link)
                links.Add((rollup, link, source));

        var plain = added.Where(f => !totals.Contains(f.Id) && f.Type is not (FieldType.Formula or FieldType.Rollup)).ToList();
        // 固定的記錄（已記帳、簽核中、鎖定期間）不補算新增的公式與彙總，現在是空白的，寫入前也留空白；重新啟用的保留停用前的存值，寫入前也用它。履約衍生的公式照算（同 FormulaRecalc）
        var derived = FormulaGraph.TraceDerived(module);
        var late = formulas.Where(f => !derived.Contains(f.Id)).Concat(links.Select(x => x.Item1)).ToList();
        var missing = new Dictionary<long, HashSet<string>>();
        foreach (var entry in entries)
        {
            var (before, after) = (RecordValueProcessor.Parse(entry.BeforeValues!), RecordValueProcessor.Parse(entry.AfterValues));
            foreach (var field in plain)
                if (after.TryGetValue(field.Key, out var value)) before[field.Key] = value;
            work[entry.RecordId] = entry with { BeforeValues = RecordValueProcessor.Serialize(before) };
            if (late.Where(f => !after.ContainsKey(f.Key) || before.ContainsKey(f.Key)).Select(f => f.Key).ToHashSet() is { Count: > 0 } keys) missing[entry.RecordId] = keys;
        }
        if (!closedToo && !module.IsWritable()) totals.Clear();
        if (totals.Count + links.Count + formulas.Count == 0) return null;
        var blank = new Dictionary<long, HashSet<string>>();
        if (missing.Count > 0)
        {
            var rows = await records.ListByIdsAsync(module.Id, missing.Keys, ct);
            var frozen = await frozenLoader.LoadAsync(module, [.. rows], ct);
            foreach (var row in rows.Where(frozen.Contains)) blank[row.Id] = missing[row.Id];
        }
        var header = formulas.Any(f => FormulaReferences.HasParent(f.Config.Formula)) ? await FieldRules.FormulaParentAsync(module, modules, ct) : null;
        return new Added(module, [.. entries.Select(e => e.RecordId)], totals, links, [.. formulas.Select(f => f.Id)], header, blank);
    }

    /// <summary>用目前的寫入前值把一個模組的新欄位算一次；有任何一筆改變回 true。</summary>
    private async Task<bool> StepAsync(Added plan, List<TraceSource> sources, Dictionary<long, JournalEntry> work, CancellationToken ct)
    {
        var rows = plan.Ids.ToDictionary(id => id, id => RecordValueProcessor.Parse(work[id].BeforeValues!));
        foreach (var bySource in sources.Where(s => plan.Totals.Contains(s.Row.TargetFieldId)).GroupBy(s => s.Row.TargetFieldId))
        {
            var sums = plan.Ids.ToDictionary(id => id, _ => 0m);
            foreach (var source in bySource)
                foreach (var (id, sum) in (await calculator.SumsAsync(source, plan.Ids, work, ct)).Before) sums[id] += sum;
            var key = plan.Module.Blocks.SelectMany(b => b.Fields).Single(f => f.Id == bySource.Key).Key;
            foreach (var (id, sum) in sums)
                if (sum == 0) rows[id].Remove(key);   // 同寫回：算出 0 不存
                else rows[id][key] = JsonSerializer.SerializeToElement(sum);
        }

        IReadOnlySet<string> userIds = plan.Rollups.Count > 0 ? await modules.ListUserIdsAsync(ct) : new HashSet<string>();
        foreach (var (rollup, link, source) in plan.Rollups)
        {
            var children = await ChildrenAsync(link, source, plan.Ids, work, ct);
            foreach (var (id, values) in rows.Where(r => !Blank(r.Key, rollup)))
                if (RollupCalculator.Compute(rollup, source, children[id], time.Today, userIds, registry) is { } v)
                    values[rollup.Key] = await rollups.Scales.ResolveAsync(plan.Module, rollup, values, null, ct) is { } limit
                        ? References.ScaleFromResolver.Round(v, limit.Scale) : v;
                else values.Remove(rollup.Key);
        }

        if (plan.Formulas.Count > 0)
        {
            var env = await rollups.Envs.ForAsync(plan.Module, ct);
            var kept = plan.Module.Blocks.SelectMany(b => b.Fields).Where(f => f.Type == FieldType.Formula && !plan.Formulas.Contains(f.Id)).Select(f => f.Id).ToHashSet();
            var own = plan.Module.Blocks.SelectMany(b => b.Fields).Where(f => plan.Formulas.Contains(f.Id)).ToList();
            var headers = await HeadersAsync(plan, rows, work, ct);
            foreach (var (id, values) in rows)
            {
                if (!plan.Scales.TryGetValue(id, out var scales))
                    plan.Scales[id] = scales = await rollups.Scales.FormulaOverridesAsync(plan.Module, values, null, ct);
                var keep = plan.Blank.ContainsKey(id) ? [.. kept, .. own.Where(f => Blank(id, f)).Select(f => f.Id)] : kept;
                RecordValueProcessor.ApplyFormulas(plan.Module, values,
                    headers.TryGetValue(id, out var header) ? env with { Parent = new FormulaParent(plan.Header!, header) } : env, keep: keep, scaleOverrides: scales);
            }
        }

        var changed = false;
        foreach (var (id, values) in rows)
        {
            var json = RecordValueProcessor.Serialize(values);
            if (json == work[id].BeforeValues) continue;
            work[id] = work[id] with { BeforeValues = json };
            changed = true;
        }
        return changed;

        bool Blank(long id, Field field) => plan.Blank.TryGetValue(id, out var keys) && keys.Contains(field.Key);
    }

    /// <summary>各父記錄在寫入前的子記錄（依寫入前的參照值，不含當時已刪除或還沒建立的）。</summary>
    private async Task<ILookup<long, IReadOnlyDictionary<string, JsonElement?>>> ChildrenAsync(
        Field link, Module source, IReadOnlyCollection<long> parentIds, Dictionary<long, JournalEntry> work, CancellationToken ct)
    {
        var rows = (await records.ListByRefKeysAsync(link.Id, [.. parentIds.Select(id => id.ToString())], ct))
            .Where(r => r.ModuleId == source.Id && !work.ContainsKey(r.Id)).Select(r => RecordValueProcessor.Parse(r.ValuesJson))
            .Concat(work.Values.Where(e => e.ModuleId == source.Id && e is { BeforeValues: not null, BeforeDeleted: false })
                .Select(e => RecordValueProcessor.Parse(e.BeforeValues!)));
        return rows.ToLookup(v => (long)(ConversionLedger.NumberOf(v, link.Key) ?? 0), v => (IReadOnlyDictionary<string, JsonElement?>)v);
    }

    /// <summary>新公式引用表頭時，各明細列的表頭在寫入前的值。</summary>
    private async Task<Dictionary<long, IReadOnlyDictionary<string, JsonElement?>>> HeadersAsync(
        Added plan, Dictionary<long, Dictionary<string, JsonElement?>> rows, Dictionary<long, JournalEntry> work, CancellationToken ct)
    {
        var result = new Dictionary<long, IReadOnlyDictionary<string, JsonElement?>>();
        if (plan.Header is null || Domain.Modules.ModuleRelations.DetailFieldOf(plan.Module) is not { } link) return result;
        var ids = rows.Where(r => ConversionLedger.NumberOf(r.Value, link.Key) is not null)
            .ToDictionary(r => r.Key, r => (long)ConversionLedger.NumberOf(r.Value, link.Key)!.Value);
        var stored = (await records.ListByIdsAsync(plan.Header.Id, ids.Values.Distinct().ToList(), ct)).ToDictionary(r => r.Id, r => r.ValuesJson);
        foreach (var (rowId, headerId) in ids)
            if ((work.GetValueOrDefault(headerId)?.BeforeValues ?? stored.GetValueOrDefault(headerId)) is { } json)
                result[rowId] = RecordValueProcessor.Parse(json);
        return result;
    }
}
