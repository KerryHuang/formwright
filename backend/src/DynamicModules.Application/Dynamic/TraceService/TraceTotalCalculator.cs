using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.ConversionService;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.TraceService;

/// <summary>一筆記錄某一刻的值；Deleted 為 true 表示已刪除。</summary>
public sealed record TraceSnap(IReadOnlyDictionary<string, JsonElement?> Values, bool Deleted);

/// <summary>解析好的履約來源：來源模組、追溯欄位、合計欄位、狀態判斷所在模組（ParentField 不是 null 時狀態看表頭）。</summary>
public sealed record TraceSource(TraceTotalSource Row, Module Source, Field Trace, Field Sum, Module StateModule, Field? ParentField)
{
    /// <summary>這一刻的值是否計入（只看狀態；刪除、追溯另外判斷）。</summary>
    public bool Eligible(IReadOnlyDictionary<string, JsonElement?> stateValues)
    {
        var wf = StateModule.Workflow;
        return Row.StatesMode == TraceTotalSource.Explicit
            ? wf?.StateOf(stateValues) is { } st && Row.States.Contains(st)
            : wf is null || !wf.IsCancelled(stateValues);
    }
}

/// <summary>
/// 履約欄位的來源合計（s2e 設計 §4.4「值的定義」）：來源模組中追溯指向被追溯列、未刪除、狀態符合的記錄的合計欄位加總，
/// 在 C# 以 decimal 加總、只讀一層追溯。寫入前的值依寫入日誌（第一次寫入前）重建，不讀保存的履約值。
/// </summary>
public sealed class TraceTotalCalculator(IModuleRepository modules, IRecordRepository records)
{
    /// <summary>解析來源；任一依賴不可用回失效原因（依賴失效時 fail closed，§4.4「來源失效」）。</summary>
    public async Task<(TraceSource? Source, TraceBroken? Broken)> ResolveAsync(TraceTotalSource row, CancellationToken ct)
    {
        var source = await modules.GetByIdAsync(row.SourceModuleId, includeChildren: true, ct);
        if (source is null) return (null, TraceBroken.Missing);
        var fields = source.Blocks.SelectMany(b => b.Fields).ToList();
        var trace = fields.FirstOrDefault(f => f.Id == row.TraceFieldId);
        if (trace is not { Status: FieldStatus.Active, Type: FieldType.Reference }) return (null, BrokenField(source, trace));
        var sum = fields.FirstOrDefault(f => f.Id == row.SumFieldId);
        if (sum is null || sum.Status != FieldStatus.Active || !IsNumeric(sum)) return (null, BrokenField(source, sum));
        Field? parent = null;
        var stateModule = source;
        if (row.StateModuleId != source.Id)
        {
            parent = ModuleRelations.DetailFieldOf(source);
            stateModule = await modules.GetByIdAsync(row.StateModuleId, includeChildren: true, ct);
            if (parent is null || stateModule is null || parent.Config.RefTarget?.Key != stateModule.Key)
                return (null, stateModule is null ? TraceBroken.Missing : new TraceBroken(stateModule));
        }
        if (row.StatesMode == TraceTotalSource.Explicit
            && (stateModule.Workflow is not { } wf || row.States.Any(s => wf.States.All(x => x.OptionId != s))))
            return (null, new TraceBroken(stateModule));
        // 適用條件的依賴（s2e §4.12，審查 3）：來源解析、重算、人工寫入與可手記清單都經這裡或 WhereBrokenAsync，同一份判斷
        if (row.Where is { } where)
        {
            if (await modules.GetByIdAsync(row.TargetModuleId, includeChildren: true, ct) is not { } target) return (null, TraceBroken.Missing);
            if (await WhereBrokenAsync(target, where, modules, ct) is { } broken) return (null, broken);
        }
        return (new TraceSource(row, source, trace, sum, stateModule, parent), null);
    }

    /// <summary>
    /// 適用條件引用的東西都還在（s2e §4.12，審查 3）：via 是目標模組啟用中的模組參照（沒有 via 時看目標模組自己）、
    /// 條件欄位是參照對象（或目標模組）啟用中的下拉欄位、in 非空且每個選項都還屬於那個欄位並啟用。失效回原因，fail closed。
    /// </summary>
    public static async Task<TraceBroken?> WhereBrokenAsync(Module target, TraceTotalWhere w, IModuleRepository modules, CancellationToken ct)
    {
        var holder = target;
        if (w.ViaFieldId is { } viaId)
        {
            var via = target.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == viaId);
            if (via is not { Status: FieldStatus.Active, Type: FieldType.Reference, Config.RefTarget: { Kind: ReferenceTarget.ModuleKind } rt })
                return BrokenField(target, via);
            if (await modules.GetByKeyAsync(rt.Key, includeChildren: true, ct) is not { } refModule) return TraceBroken.Missing;
            holder = refModule;
        }
        var field = holder.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == w.FieldId);
        if (field is not { Status: FieldStatus.Active, Type: FieldType.Enum }) return BrokenField(holder, field);
        if (w.In.Count == 0 || w.In.Any(id => field.Options.FirstOrDefault(o => o.Id == id) is not { Active: true })) return BrokenField(holder, field);
        return null;
    }

    private static TraceBroken BrokenField(Module module, Field? field) => field is null ? TraceBroken.Missing : new TraceBroken(module, field);

    public static bool IsNumeric(Field f) =>
        f.Type is FieldType.Integer or FieldType.Decimal or FieldType.Currency or FieldType.Percent or FieldType.Rollup
        || f.Type == FieldType.Formula && f.Config.ResultType is null or "number";

    /// <summary>
    /// 每個被追溯列在寫入前、後的來源合計。<paramref name="journal"/> 是合併後的日誌（依記錄 Id）；null 表示沒有寫入（整批重算），寫入前＝寫入後。
    /// 呼叫端要先把變更刷進資料庫。
    /// </summary>
    public async Task<(Dictionary<long, decimal> Before, Dictionary<long, decimal> After)> SumsAsync(
        TraceSource s, IReadOnlyCollection<long> rowIds, IReadOnlyDictionary<long, JournalEntry>? journal, CancellationToken ct)
    {
        var before = rowIds.ToDictionary(id => id, _ => 0m);
        var after = rowIds.ToDictionary(id => id, _ => 0m);
        if (rowIds.Count == 0) return (before, after);
        var candidates = new Dictionary<long, (TraceSnap? Before, TraceSnap? After)>();
        foreach (var r in await records.ListByRefKeysAsync(s.Trace.Id, rowIds.Select(id => id.ToString()).ToList(), ct))
        {
            if (r.ModuleId != s.Source.Id) continue;
            var now = new TraceSnap(RecordValueProcessor.Parse(r.ValuesJson), r.DeleteFlag);
            candidates[r.Id] = (journal is not null && journal.TryGetValue(r.Id, out var e) ? BeforeOf(e) : now, now);
        }
        if (journal is not null)
            foreach (var e in journal.Values.Where(e => e.ModuleId == s.Source.Id && !candidates.ContainsKey(e.RecordId)))
                candidates[e.RecordId] = (BeforeOf(e), AfterOf(e));

        var headers = s.ParentField is { } link
            ? await HeadersAsync(candidates.Values.SelectMany(c => new[] { c.Before, c.After }).Where(Counts).Select(x => ConversionLedger.NumberOf(x!.Values, link.Key)))
            : [];
        foreach (var (before0, after0) in candidates.Values)
        {
            Add(before0, before, true);
            Add(after0, after, false);
        }
        return (before, after);

        bool Counts(TraceSnap? snap) => snap is { Deleted: false } && ConversionLedger.NumberOf(snap.Values, s.Trace.Key) is { } id && before.ContainsKey((long)id);

        void Add(TraceSnap? snap, Dictionary<long, decimal> into, bool isBefore)
        {
            if (!Counts(snap)) return;
            var stateValues = snap!.Values;
            if (s.ParentField is { } parent)
            {
                if (ConversionLedger.NumberOf(snap.Values, parent.Key) is not { } headerId) return;
                var header = headers[(long)headerId];
                var h = isBefore ? header.Before : header.After;
                if (h is null || h.Deleted) return;
                stateValues = h.Values;
            }
            if (!s.Eligible(stateValues)) return;
            into[(long)ConversionLedger.NumberOf(snap.Values, s.Trace.Key)!.Value] += ConversionLedger.NumberOf(snap.Values, s.Sum.Key) ?? 0;
        }

        // 表頭整批讀：重算會一次算整個模組
        async Task<Dictionary<long, (TraceSnap? Before, TraceSnap? After)>> HeadersAsync(IEnumerable<decimal?> refs)
        {
            var ids = refs.OfType<decimal>().Select(id => (long)id).ToHashSet();
            var rest = ids.Where(id => journal?.ContainsKey(id) != true).ToList();
            var stored = rest.Count == 0 ? [] : (await records.ListByIdsAsync(s.StateModule.Id, rest, ct)).ToDictionary(r => r.Id, r => new TraceSnap(RecordValueProcessor.Parse(r.ValuesJson), false));
            return ids.ToDictionary(id => id, id => journal?.GetValueOrDefault(id) is { } e ? (BeforeOf(e), AfterOf(e)) : (stored.GetValueOrDefault(id), stored.GetValueOrDefault(id)));
        }
    }

    public static TraceSnap? BeforeOf(JournalEntry e) =>
        e.BeforeValues is null ? null : new TraceSnap(RecordValueProcessor.Parse(e.BeforeValues), e.BeforeDeleted);

    public static TraceSnap AfterOf(JournalEntry e) => new(RecordValueProcessor.Parse(e.AfterValues), e.AfterDeleted);

    /// <summary>
    /// 受影響的被追溯列（§4.4「受影響的列」）：日誌中來源模組記錄寫入前後的追溯值；來源是明細、它的表頭狀態改變、刪除或還原時，展開表頭目前的明細。
    /// </summary>
    public async Task<HashSet<long>> AffectedRowsAsync(TraceSource s, IReadOnlyDictionary<long, JournalEntry> journal, CancellationToken ct)
    {
        var rows = new HashSet<long>();
        void Add(TraceSnap? snap)
        {
            if (snap is not null && ConversionLedger.NumberOf(snap.Values, s.Trace.Key) is { } id) rows.Add((long)id);
        }
        foreach (var e in journal.Values.Where(e => e.ModuleId == s.Source.Id))
        {
            Add(BeforeOf(e));
            Add(AfterOf(e));
        }
        if (s.ParentField is not { } parent) return rows;
        foreach (var e in journal.Values.Where(e => e.ModuleId == s.StateModule.Id))
        {
            var b = BeforeOf(e);
            var a = AfterOf(e);
            if (b is not null && b.Deleted == a.Deleted && s.Eligible(b.Values) == s.Eligible(a.Values)) continue;
            foreach (var child in await records.ListByRefAsync(parent.Id, e.RecordId.ToString(), ct))
                if (child.ModuleId == s.Source.Id) Add(new TraceSnap(RecordValueProcessor.Parse(child.ValuesJson), false));
        }
        return rows;
    }
}
