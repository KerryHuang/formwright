using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.CheckService;

/// <summary>
/// 積木包升級改了加總來源公式之後的結果檢查（ac2r 設計 §18）：同一份檢查、同一個求值核心，但只擋這次造成的違規——
/// 升級前就不合、超出的量沒有變多的組放行（規則變嚴不溯及既有資料）。
/// </summary>
public partial class CheckStage
{
    /// <summary>一個組在這批改動前後的差：寫入前後各貢獻的筆數與合計，以及取樣的那一列（上限可能讀自它）。</summary>
    private sealed class GroupDelta(CheckGroup sample, IReadOnlyDictionary<string, JsonElement?>? before)
    {
        public CheckGroup Sample { get; } = sample;
        /// <summary>取樣那一列寫入前的值；沒有（這次新增）是 null。</summary>
        public IReadOnlyDictionary<string, JsonElement?>? Before { get; } = before;
    }

    /// <summary>
    /// <paramref name="merged"/> 是整批（合併後）的寫入；回第一個變得更不合規則的原因，都沒有回 null。
    /// 只看存檔時就會擋的檢查：警告級與「進入狀態時才驗」的不看。檢查本身不可用、索引不完整、數值放不下也算不通過（fail closed）。
    /// 每次寫入的組數上限（<see cref="Domain.Policies.PolicyCatalog.CheckMaxGroupsPerWrite"/>）不套：升級一次會動到整個模組，只查有差異的組。
    /// </summary>
    public async Task<MessageRef?> WorsenedAsync(IReadOnlyList<JournalEntry> merged, CancellationToken ct)
    {
        List<string>? template = null;
        var batch = new Batch(records, merged);
        foreach (var byModule in merged.GroupBy(e => e.ModuleId))
        {
            var active = (await checks.ListActiveByModuleAsync(byModule.Key, ct)).Where(c => c.Definition is { OnEnter: null, Warns: false }).ToList();
            if (active.Count == 0) continue;
            template ??= [.. (await templatePartners.ItemsAsync(ct)).Checks];
            var module = (await modules.GetByIdAsync(byModule.Key, includeChildren: true, ct))!;
            foreach (var check in active.Where(c => !template.Contains(c.Key)))
                if (await WorsenedAsync(module, check, [.. byModule], batch, ct) is { } reason) return reason;
        }
        return null;
    }

    private async Task<MessageRef?> WorsenedAsync(
        Module module, ModuleCheck check, IReadOnlyList<JournalEntry> entries, Batch batch, CancellationToken ct)
    {
        var (prepared, failure) = await evaluator.PrepareAsync(module, check, ct);
        if (failure is not null) return Reason(failure);
        if (await TooLargeAsync(module, prepared!, entries, ct) is { } big)
            return big.Visible ? MessageRef.Literal(big.Text) : MessageRef.Of(MessageText.RecordReadOnly);

        var def = check.Definition;
        var sum = def.Function == "sum" && def.FieldId is { } sid ? prepared!.Fields[sid] : null;
        decimal Part(IReadOnlyDictionary<string, JsonElement?> values) =>
            sum is not null && values.GetValueOrDefault(sum.Key) is { ValueKind: JsonValueKind.Number } v && ScaledNumber.Of(sum, v) is { } scaled
                ? (decimal)scaled / ScaledNumber.Pow10(ScaledNumber.ScaleOf(sum)) : 0;

        var parsed = entries.Select(e => (Entry: e, After: e.AfterDeleted ? null : RecordValueProcessor.Parse(e.AfterValues),
            Before: e.BeforeValues is null || e.BeforeDeleted ? null : RecordValueProcessor.Parse(e.BeforeValues))).ToList();
        await LoadHeadersAsync(prepared!, parsed.Select(x => x.After ?? x.Before), batch, ct);
        var limitOwner = module;
        if (def.Assert.Limit.Via is { } via)
        {
            // 參照的模組找不到時就是讀不到上限（照缺上限處理），不是略過
            var to = module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == via)?.Config.RefTarget;
            limitOwner = to?.Kind == Domain.ValueObjects.ReferenceTarget.ModuleKind ? await modules.GetByKeyAsync(to.Key, includeChildren: true, ct) : null;
            await batch.LoadAsync(limitOwner?.Id ?? 0, parsed.SelectMany(x => new[] { IdOf(x.After, via), IdOf(x.Before, via) }), ct);
        }
        // 上限是履約欄位時算出 0 不存值：讀得到那筆記錄、沒有值就是 0，前後同一個算法
        var zeroLimit = limitOwner?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == def.Assert.Limit.Field)?.Config.TraceTotal is not null;

        var samples = new Dictionary<string, GroupDelta>();
        var parts = new Dictionary<string, (decimal Before, decimal After, long CountBefore, long CountAfter)>();
        foreach (var (entry, after, before) in parsed)
        {
            // 表頭取消的列聚合時不計，前後都不算進差額
            var counted = !Cancelled(prepared!, after ?? before, batch);
            foreach (var (values, isAfter) in new[] { (after, true), (before, false) })
            {
                if (values is null || evaluator.GroupOf(prepared!, values, entry.RecordId) is not { } group) continue;
                // 上限讀自各列時，同組不同上限各自判斷（同存檔時）；寫入後的列先收，寫入前的列只在組裡沒有別的取樣時當樣本
                if (isAfter) samples.TryAdd(group.Id + "\u0000" + LimitKey(def.Assert.Limit, group), new GroupDelta(group, before));
                if (!counted) continue;
                var p = parts.GetValueOrDefault(group.Id);
                parts[group.Id] = isAfter ? p with { After = p.After + Part(values), CountAfter = p.CountAfter + 1 }
                    : p with { Before = p.Before + Part(values), CountBefore = p.CountBefore + 1 };
            }
        }
        var sampled = samples.Values.Select(s => s.Sample.Id).ToHashSet();
        foreach (var (entry, _, before) in parsed)
            if (before is not null && evaluator.GroupOf(prepared!, before, entry.RecordId) is { } left && !sampled.Contains(left.Id))
                samples.TryAdd(left.Id + "\u0000" + LimitKey(def.Assert.Limit, left), new GroupDelta(left, before));

        foreach (var delta in samples.Values)
        {
            var part = parts.GetValueOrDefault(delta.Sample.Id);
            var (limitNow, limitRow) = await evaluator.LimitAsync(def.Assert.Limit, delta.Sample.Source, ct, batch.Read);
            if (zeroLimit && (def.Assert.Limit.Via is null || limitRow is not null)) limitNow ??= 0;
            var limitWas = await LimitBeforeAsync(def.Assert.Limit, zeroLimit, delta, batch, limitNow, ct);
            var change = sum is null ? part.CountAfter - part.CountBefore : part.After - part.Before;
            if (change == 0 && part.CountAfter == part.CountBefore && limitNow == limitWas) continue;
            var outcome = await evaluator.EvaluateAsync(prepared!, delta.Sample, ct);
            if (outcome.Failure is not null) return Reason(outcome.Failure);
            if (outcome.Violation is null || limitNow is { } zeroed && CheckEvaluator.Holds(def.Assert.Op, outcome.Value, zeroed)) continue;   // 後者：評估器把沒存的 0 當讀不到上限
            var valueWas = outcome.Value - change;
            var countWas = outcome.Count - (part.CountAfter - part.CountBefore);
            var op = def.Assert.Op;
            var broken = limitWas is { } was ? !CheckEvaluator.EmptyIsWithinUpper(op, countWas) && !CheckEvaluator.Holds(op, valueWas, was)
                : !CheckEvaluator.EmptyIsWithinUpper(op, countWas);
            if (!broken || (limitNow, limitWas) switch
                {
                    ({ } now, { } old) => Gap(op, outcome.Value, now) > Gap(op, valueWas, old),
                    (null, not null) => true,   // 原本讀得到上限，現在讀不到
                    _ => false
                })
                return MessageRef.Literal(outcome.Violation);
        }
        return null;
    }

    /// <summary>離符合規則還差多少（越大越不合）。</summary>
    private static decimal Gap(string op, decimal value, decimal limit) => op switch
    {
        "gte" or "gt" => limit - value, "lte" or "lt" => value - limit, _ => Math.Abs(value - limit)
    };

    /// <summary>改動前的上限：常數不變；讀自本列用那一列寫入前的值；經參照用被參照記錄寫入前的值（這批沒寫過就是現在的值）。
    /// 那時沒有值以現在的上限比較；<paramref name="zero"/>（上限是履約欄位）時沒有值就是 0。</summary>
    private async Task<decimal?> LimitBeforeAsync(CheckLimit limit, bool zero, GroupDelta delta, Batch batch, decimal? now, CancellationToken ct)
    {
        if (limit.Const is not null || limit.Field is not { } field || delta.Before is null) return now;
        if (limit.Via is null) return Was(delta.Before, now);
        var (value, target) = await evaluator.LimitAsync(limit, delta.Before, ct, batch.Read);
        if (target is null) return value;
        return batch.Written.GetValueOrDefault(target.Id)?.BeforeValues is { } json ? Was(RecordValueProcessor.Parse(json), value) : value ?? (zero ? 0 : null);

        decimal? Was(IReadOnlyDictionary<string, JsonElement?> before, decimal? otherwise) =>
            CheckEvaluator.NumberOf(before, field) ?? (zero ? 0 : before.ContainsKey($"f_{field}") ? null : otherwise);
    }

    /// <summary>這一列（或子表列的上兩層）的表頭是不是取消類狀態；判斷同聚合用的 <see cref="AggregateCancelledParents"/>。</summary>
    private static bool Cancelled(CheckEvaluator.Prepared prepared, IReadOnlyDictionary<string, JsonElement?>? values, Batch batch)
    {
        if (prepared.CancelledParents is not { } rule) return false;
        var header = batch.Values(IdOf(values, rule.DetailFieldId));
        if (rule.LineDetailFieldId is { } line) header = batch.Values(IdOf(header, line));
        return header?.GetValueOrDefault(rule.StatusFieldKey) is { ValueKind: JsonValueKind.String } status && rule.CancelledValues.Contains(status.GetString()!);
    }

    /// <summary><see cref="Cancelled"/> 要看的表頭（子表另有中間的明細列）整批讀好。</summary>
    private async Task LoadHeadersAsync(
        CheckEvaluator.Prepared prepared, IEnumerable<IReadOnlyDictionary<string, JsonElement?>?> rows, Batch batch, CancellationToken ct)
    {
        if (prepared.CancelledParents is not { } rule) return;
        var ids = rows.Select(r => IdOf(r, rule.DetailFieldId)).OfType<long>().ToHashSet();
        if (rule.LineDetailFieldId is { } line && await modules.GetByFieldIdAsync(line, ct) is { } middle)
        {
            await batch.LoadAsync(middle.Id, ids.Cast<long?>(), ct);
            ids = ids.Select(id => IdOf(batch.Values(id), line)).OfType<long>().ToHashSet();
        }
        await batch.LoadAsync(rule.ParentModuleId, ids.Cast<long?>(), ct);
    }

    /// <summary>參照欄位的值（記錄 Id）；空白或不是記錄鍵回 null。</summary>
    private static long? IdOf(IReadOnlyDictionary<string, JsonElement?>? values, long field) =>
        values?.GetValueOrDefault($"f_{field}") is { ValueKind: JsonValueKind.Number or JsonValueKind.String } v
        && long.TryParse(Domain.FieldTypes.Handlers.ReferenceHandler.KeyOf(v), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    /// <summary>
    /// 一次判斷共用的資料：這批的寫入（依記錄 Id），與讀過的表頭、被參照記錄。升級會一次判斷整個模組，又在寫入鎖內，
    /// 記錄一律先整批 <see cref="LoadAsync"/>；沒載入過就 <see cref="Read"/> 是程式錯誤，丟例外，不當成記錄不存在。
    /// </summary>
    private sealed class Batch(IRecordRepository records, IReadOnlyList<JournalEntry> merged)
    {
        private readonly Dictionary<long, Record?> _read = [];
        private readonly Dictionary<long, IReadOnlyDictionary<string, JsonElement?>> _values = [];

        public IReadOnlyDictionary<long, JournalEntry> Written { get; } = merged.ToDictionary(e => e.RecordId);

        public async Task LoadAsync(long moduleId, IEnumerable<long?> ids, CancellationToken ct)
        {
            var missing = ids.OfType<long>().Where(id => !_read.ContainsKey(id)).ToHashSet();
            if (missing.Count == 0) return;
            foreach (var record in await records.ListByIdsAsync(moduleId, missing, ct)) _read[record.Id] = record;
            foreach (var id in missing) _read.TryAdd(id, null);   // 已刪除或不存在
        }

        public Record? Read(long id) => _read.TryGetValue(id, out var record) ? record : throw new InvalidOperationException($"記錄 {id} 沒有先整批載入");

        public IReadOnlyDictionary<string, JsonElement?>? Values(long? id)
        {
            if (id is not { } key || Read(key) is not { } record) return null;
            if (!_values.TryGetValue(key, out var values)) _values[key] = values = RecordValueProcessor.Parse(record.ValuesJson);
            return values;
        }
    }

    private static MessageRef Reason(ServiceResult failure) =>
        failure.MessageSource ?? MessageRef.Literal(string.Join("；", failure.Errors.Values.SelectMany(v => v)));
}
