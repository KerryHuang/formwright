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
        foreach (var byModule in merged.GroupBy(e => e.ModuleId))
        {
            var active = (await checks.ListActiveByModuleAsync(byModule.Key, ct)).Where(c => c.Definition is { OnEnter: null, Warns: false }).ToList();
            if (active.Count == 0) continue;
            template ??= [.. (await templatePartners.ItemsAsync(ct)).Checks];
            var module = (await modules.GetByIdAsync(byModule.Key, includeChildren: true, ct))!;
            foreach (var check in active.Where(c => !template.Contains(c.Key)))
                if (await WorsenedAsync(module, check, [.. byModule], merged, ct) is { } reason) return reason;
        }
        return null;
    }

    private async Task<MessageRef?> WorsenedAsync(
        Module module, ModuleCheck check, IReadOnlyList<JournalEntry> entries, IReadOnlyList<JournalEntry> merged, CancellationToken ct)
    {
        var (prepared, failure) = await evaluator.PrepareAsync(module, check, ct);
        if (failure is not null) return Reason(failure);
        if (TooLarge(prepared!, entries) is { } big) return MessageRef.Literal(big);

        var def = check.Definition;
        var sum = def.Function == "sum" && def.FieldId is { } sid ? prepared!.Fields[sid] : null;
        decimal Part(IReadOnlyDictionary<string, JsonElement?> values) =>
            sum is not null && values.GetValueOrDefault(sum.Key) is { ValueKind: JsonValueKind.Number } v && ScaledNumber.Of(sum, v) is { } scaled
                ? (decimal)scaled / ScaledNumber.Pow10(ScaledNumber.ScaleOf(sum)) : 0;

        var samples = new Dictionary<string, GroupDelta>();
        var parts = new Dictionary<string, (decimal Before, decimal After, long CountBefore, long CountAfter)>();
        foreach (var entry in entries)
        {
            var after = entry.AfterDeleted ? null : RecordValueProcessor.Parse(entry.AfterValues);
            var before = entry.BeforeValues is null || entry.BeforeDeleted ? null : RecordValueProcessor.Parse(entry.BeforeValues);
            // 表頭取消的列聚合時不計，前後都不算進差額
            var counted = !await CancelledAsync(prepared!, after ?? before, ct);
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
        foreach (var entry in entries.Where(e => e.BeforeValues is not null && !e.BeforeDeleted))
        {
            var before = RecordValueProcessor.Parse(entry.BeforeValues!);
            if (evaluator.GroupOf(prepared!, before, entry.RecordId) is { } left && !sampled.Contains(left.Id))
                samples.TryAdd(left.Id + "\u0000" + LimitKey(def.Assert.Limit, left), new GroupDelta(left, before));
        }

        foreach (var delta in samples.Values)
        {
            var part = parts.GetValueOrDefault(delta.Sample.Id);
            var limitNow = (await evaluator.LimitAsync(def.Assert.Limit, delta.Sample.Source, ct)).Value;
            var limitWas = await LimitBeforeAsync(def.Assert.Limit, delta, merged, limitNow, ct);
            var change = sum is null ? part.CountAfter - part.CountBefore : part.After - part.Before;
            if (change == 0 && part.CountAfter == part.CountBefore && limitNow == limitWas) continue;
            var outcome = await evaluator.EvaluateAsync(prepared!, delta.Sample, ct);
            if (outcome.Failure is not null) return Reason(outcome.Failure);
            if (outcome.Violation is null) continue;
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

    /// <summary>改動前的上限：常數不變；讀自本列用那一列寫入前的值；經參照用被參照記錄寫入前的值（這批沒寫過就是現在的值）。</summary>
    private async Task<decimal?> LimitBeforeAsync(CheckLimit limit, GroupDelta delta, IReadOnlyList<JournalEntry> merged, decimal? now, CancellationToken ct)
    {
        if (limit.Const is not null || limit.Field is not { } field || delta.Before is null) return now;
        if (limit.Via is null) return delta.Before.ContainsKey($"f_{field}") ? CheckEvaluator.NumberOf(delta.Before, field) : now;
        var (value, target) = await evaluator.LimitAsync(limit, delta.Before, ct);
        if (target is null || merged.FirstOrDefault(e => e.RecordId == target.Id) is not { BeforeValues: { } json }) return value;
        var before = RecordValueProcessor.Parse(json);
        return before.ContainsKey($"f_{field}") ? CheckEvaluator.NumberOf(before, field) : value;
    }

    /// <summary>這一列（或子表列的上兩層）的表頭是不是取消類狀態；判斷同聚合用的 <see cref="AggregateCancelledParents"/>。</summary>
    private async Task<bool> CancelledAsync(CheckEvaluator.Prepared prepared, IReadOnlyDictionary<string, JsonElement?>? values, CancellationToken ct)
    {
        if (prepared.CancelledParents is not { } rule || values is null) return false;
        async Task<IReadOnlyDictionary<string, JsonElement?>?> UpAsync(IReadOnlyDictionary<string, JsonElement?> from, long field) =>
            from.GetValueOrDefault($"f_{field}") is { ValueKind: JsonValueKind.Number or JsonValueKind.String } v
            && long.TryParse(Domain.FieldTypes.Handlers.ReferenceHandler.KeyOf(v), NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            && await records.GetAsync(id, ct) is { } parent ? RecordValueProcessor.Parse(parent.ValuesJson) : null;
        var header = await UpAsync(values, rule.DetailFieldId);
        if (header is not null && rule.LineDetailFieldId is { } line) header = await UpAsync(header, line);
        return header?.GetValueOrDefault(rule.StatusFieldKey) is { ValueKind: JsonValueKind.String } status && rule.CancelledValues.Contains(status.GetString()!);
    }

    private static MessageRef Reason(ServiceResult failure) =>
        failure.MessageSource ?? MessageRef.Literal(string.Join("；", failure.Errors.Values.SelectMany(v => v)));
}
