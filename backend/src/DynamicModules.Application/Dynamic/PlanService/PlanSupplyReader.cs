using System.Globalization;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AllocationService;
using DynamicModules.Application.Dynamic.ConversionService;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.TraceService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.PlanService;

/// <summary>一個來源的數字：對象 Id → 量（沒有的對象是 0）；Incomplete 是有列算不出數量的對象。</summary>
public sealed record PlanSupply(PlanSource Source, IReadOnlyDictionary<long, decimal> Amounts, IReadOnlySet<long> Incomplete);

/// <summary>
/// 讀各來源的量（s4p 設計 §8.2 第 5 點）：在資料庫端依對象分組加總索引的精確整數，先核對索引與記錄值，再核對履約數量與來源單據；
/// 任何一項對不上就整次不執行，不用不完整的數字算。效期排除用執行日期，不重讀今天。
/// </summary>
public class PlanSupplyReader(
    IPlanRepository plans, IRecordRepository records, ILedgerRepository ledgers, AvailabilityCalculator calculator,
    ITraceTotalRepository traces, TraceTotalCalculator traceCalculator)
{
    private const int Batch = 500;

    public async Task<(List<PlanSupply>? Supply, ServiceResult? Failure)> ReadAsync(
        ResolvedPlan plan, IReadOnlyList<PlanSource> sources, IReadOnlyList<PlanTraceNeed> needs, DateOnly date, CancellationToken ct)
    {
        var result = new List<PlanSupply>();
        foreach (var s in sources)
        {
            try
            {
                var (supply, failure) = s.IsBalance ? await BalanceAsync(plan, s, date, ct) : await DocumentsAsync(s, ct);
                if (failure is not null) return (null, failure);
                result.Add(supply!);
            }
            catch (AggregateOverflowException)
            {
                // 立刻結束：PostgreSQL 的交易已經失效，不能再查，外層會整筆回滾
                return (null, PlanMessages.AmountOverflow(s.Module!.NameI18n));
            }
        }
        foreach (var need in needs)
            if (await OutdatedAsync(need, ct) is { } outdated) return (null, outdated);
        return (result, null);
    }

    private static PlanSourceQuery QueryOf(PlanSource s) => new(
        s.Module!.Id, s.Subject!.Id, s.Qty!.Id, ScaledNumber.ScaleOf(s.Qty), s.Parent?.Id, s.Header!.Id, s.State!.Id,
        s.States.Select(OptionValue).ToList(), s.State.Options.Select(o => OptionValue(o.Id)).ToList());

    public static string OptionValue(long id) => "opt_" + id.ToString(CultureInfo.InvariantCulture);

    private async Task<(PlanSupply?, ServiceResult?)> DocumentsAsync(PlanSource s, CancellationToken ct)
    {
        if (!RecordIndexer.ShouldIndex(s.Qty!) || !RecordIndexer.ShouldIndex(s.Subject!)) return (null, PlanMessages.IndexIncomplete(s.Module!.NameI18n));
        var sums = await plans.SumSourceAsync(QueryOf(s), ct);
        if (sums.Broken > 0) return (null, PlanMessages.IndexIncomplete(s.Module!.NameI18n));
        var amounts = new Dictionary<long, decimal>();
        var incomplete = new HashSet<long>();
        foreach (var row in sums.Rows)
        {
            if (!long.TryParse(row.Subject, NumberStyles.None, CultureInfo.InvariantCulture, out var id)) return (null, PlanMessages.IndexIncomplete(s.Module!.NameI18n));
            amounts[id] = AvailabilityCalculator.Scaled(row.ScaledSum, s.Qty!);
            if (row.MissingQty > 0) incomplete.Add(id);
        }
        return (new PlanSupply(s, amounts, incomplete), null);
    }

    private async Task<(PlanSupply?, ServiceResult?)> BalanceAsync(ResolvedPlan plan, PlanSource s, DateOnly date, CancellationToken ct)
    {
        var module = s.Module!;
        try
        {
            var fields = module.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active).ToDictionary(f => f.Id);
            if ((await ledgers.GetByModuleAsync(module.Id, ct))?.Definition.Balance is not { } def || !fields.TryGetValue(def.QtyFieldId, out var qty)
                || !RecordIndexer.ShouldIndex(qty) || def.Dims.Any(d => !fields.ContainsKey(d))) return (null, PlanMessages.IndexIncomplete(module.NameI18n));
            var dims = def.Dims.Select(d => fields[d]).ToList();
            var at = dims.FindIndex(d => d.Config.RefTarget?.Key == plan.Subject.Key);
            if (at < 0) return (null, PlanMessages.IndexIncomplete(module.NameI18n));
            if (await plans.CountIndexGapsAsync(module.Id, def.Dims, qty.Id, ScaledNumber.ScaleOf(qty), ct) > 0) return (null, PlanMessages.IndexIncomplete(module.NameI18n));
            var available = s.Decl.Measure == PlanMeasures.Available;
            var exclude = available
                ? await calculator.ExclusionsAsync(new AllocationSetup(module, null!, qty, [], null, module, def, qty, dims), ct, date) : [];
            var amounts = new Dictionary<long, decimal>();
            if (await AddAsync(module, qty, dims[at], exclude, 1) is { } broken) return (null, broken);
            if (available)
                foreach (var a in await calculator.SetupsOfBalanceAsync(module.Id, ct))
                {
                    // 佔用帳的維度依序對應餘額的前幾個；沒有對到對象這一維的佔用分不出是誰的，不能當沒有
                    if (a.AllocDims.Count <= at) return (null, PlanMessages.IndexIncomplete(a.Allocation.NameI18n));
                    if (await plans.CountIndexGapsAsync(a.Allocation.Id, a.AllocDims.Select(f => f.Id).ToList(), a.AllocQty.Id, ScaledNumber.ScaleOf(a.AllocQty), ct) > 0)
                        return (null, PlanMessages.IndexIncomplete(a.Allocation.NameI18n));
                    if (await AddAsync(a.Allocation, a.AllocQty, a.AllocDims[at], [], -1) is { } gap) return (null, gap);
                }
            return (new PlanSupply(s, amounts, new HashSet<long>()), null);

            async Task<ServiceResult?> AddAsync(Module m, Field sum, Field dim, IReadOnlyList<BalanceExclusion> without, int sign)
            {
                foreach (var row in await records.SumBalanceAsync(new BalanceSumQuery(m.Id, sum.Id, [dim.Id], [], without), ct))
                {
                    if (row.MissingScaled > 0) return PlanMessages.IndexIncomplete(m.NameI18n);
                    if (row.Keys[0] is not { } key) continue;
                    if (!long.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var id)) return PlanMessages.IndexIncomplete(m.NameI18n);
                    amounts[id] = amounts.GetValueOrDefault(id) + sign * AvailabilityCalculator.Scaled(row.ScaledSum, sum);
                }
                return null;
            }
        }
        catch (AllocationIndexIncompleteException)
        {
            return (null, PlanMessages.IndexIncomplete(module.NameI18n));
        }
    }

    /// <summary>計入的每一列，履約欄位都要等於「基準量＋各來源加總」（同整批重算的算法）；一次查一批。</summary>
    private async Task<ServiceResult?> OutdatedAsync(PlanTraceNeed need, CancellationToken ct)
    {
        var sources = new List<TraceSource>();
        foreach (var row in (await traces.ListSourcesAsync(ct)).Where(r => r.TargetFieldId == need.Field.Id))
        {
            if ((await traceCalculator.ResolveAsync(row, ct)).Source is not { } source) return Outdated(need);
            sources.Add(source);
        }
        if (sources.Count == 0) return null;   // 沒有任何來源：純人工記的數量，沒有可以核對的對象
        foreach (var ids in (await plans.ListSourceRowIdsAsync(QueryOf(need.Source), ct)).Chunk(Batch))
        {
            var expected = ids.ToDictionary(id => id, _ => 0m);
            foreach (var b in await traces.ListBaselinesAsync(ids, [need.Field.Id], ct)) expected[b.RecordId] += b.Qty;
            foreach (var s in sources)
                foreach (var (id, sum) in (await traceCalculator.SumsAsync(s, ids, null, ct)).After) expected[id] += sum;
            foreach (var r in await records.ListByIdsAsync(need.Source.Module!.Id, ids, ct))
                if ((ConversionLedger.NumberOf(RecordValueProcessor.Parse(r.ValuesJson), need.Field.Key) ?? 0) != expected[r.Id]) return Outdated(need);
        }
        return null;
    }

    private static ServiceResult Outdated(PlanTraceNeed need) =>
        PlanMessages.SourceOutdated(need.Source.Module!.NameI18n, need.Declared.FirstOrDefault()?.Owner ?? need.Source.Module.NameI18n);
}
