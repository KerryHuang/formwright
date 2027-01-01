using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AllocationService;
using DynamicModules.Application.Dynamic.OpsService.RulePause;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Formulas;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.EventService;

/// <summary>
/// 佔用與釋放效果（s2g4 C-06，設計 §15.3 D-43）。佔用帳只由這兩種效果寫入（人工只能沖銷）：
/// - claim：每一列（或來源記錄）以 amount 算出「這個鍵應有的佔用量」，扣掉鍵上已有的未釋放量就是這次要佔的量（重跑不重複佔）；
///   可用量不足時 onShort partial 佔可用的部分（可用 ≤ 0 就不佔），reject 列出所有不足的列後整筆 409 AllocationShort。
/// - release：依 keyFrom（或列本身）找鍵，依各維度組的未釋放量依序釋放 amount（省略＝全部）；次數量依比例，全部釋放時精確歸零。
/// 兩者都記事件事實（ItemKey＝建出的佔用列），供 C-13 來由與追溯守衛排除（C-15）。
/// </summary>
public partial class EffectApplier
{
    private async Task<ServiceResult?> ClaimAsync(EffectRun run, EventEffect fx, CancellationToken ct)
    {
        if (await AllocationTargetAsync(fx, ct) is not { } setup) return ServiceResult.Conflict(MessageRef.Of(MessageText.EventAllocationTarget), RuleErrorCodes.EffectTargetUnavailable);
        var (lines, failure) = await PlanCreateAsync(run, fx, setup.Allocation, ct);
        if (failure is not null) return failure;
        var reject = fx.OnShort == EventEffect.OnShortReject;
        var shortages = new List<(int Seq, decimal Need, decimal Available)>();
        var seqOf = await LineSeqAsync(run, fx, ct);
        foreach (var (itemKey, lineValues, lineModule) in lines)
        {
            var (values, error) = await BuildValuesAsync(run, fx, setup.Allocation, lineModule, lineValues, ct, itemKey);
            if (error is not null) return ServiceResult.Conflict(error);
            var dims = setup.AllocDims.Select(f => ReferenceId(values.GetValueOrDefault(f.Key))?.ToString(CultureInfo.InvariantCulture)).ToList();
            if (dims[0] is null) continue;   // 第一個維度空白不佔用
            var key = itemKey > 0 ? itemKey : run.SourceRecordId;
            if (await AmountAsync(run, fx, lineModule, lineValues, setup.AllocQty, ct) is not { } wanted)
                return ServiceResult.Conflict(MessageRef.Of(MessageText.AllocationAmountInvalid, run.Event.NameI18n));
            var need = wanted - await OutstandingAsync(setup, fx.KeyFieldId!.Value, key, ct);
            if (need <= 0) continue;
            var available = await Availability.AvailableAsync(setup, dims, ct) ?? 0;
            var claim = Math.Min(need, Math.Max(available, 0));
            if (need > available)
            {
                shortages.Add((seqOf.GetValueOrDefault(key, 1), need, Math.Max(available, 0)));
                if (reject) continue;
            }
            if (claim <= 0) continue;
            var ratio = fx.AltRatio is { } r ? Number((r.Side == "line" ? lineValues : run.Source)?.GetValueOrDefault($"f_{r.FieldId}")) : null;
            var created = await WriteAllocationAsync(run, fx, setup, values, key, claim, setup.AllocAlt is { } alt && ratio is > 0 ? Round(claim / ratio.Value, alt) : null, ct);
            if (created is not null) return created;
        }
        if (!reject || shortages.Count == 0) return null;
        // 不足照真實值擋；來源單的標題確定要拒絕時才查，操作者看得到才帶（vg1 U4）
        object title = (await Common.Visibility.RecordGateMessages.FindForMessageAsync(gate, run.SourceRecordId, ct))?.Title is { Length: > 0 } seen
            ? seen : MessageRef.Of(MessageText.ReferenceOtherRecords);
        return ServiceResult.Conflict(MessageRef.Of(MessageText.AllocationShort, new MessageJoin(MessageText.ListSeparator,
            shortages.Take(TraceService.TraceMessages.MaxListed).Select(s => MessageRef.Of(MessageText.AllocationShortLine,
                MessageRef.Of(MessageText.TraceListItemNoState, title, $"#{s.Seq}"), Format(s.Need), Format(s.Available))).ToList())), MessageText.AllocationShort);
    }

    private async Task<ServiceResult?> ReleaseAsync(EffectRun run, EventEffect fx, CancellationToken ct)
    {
        if (await AllocationTargetAsync(fx, ct) is not { } setup) return ServiceResult.Conflict(MessageRef.Of(MessageText.EventAllocationTarget), RuleErrorCodes.EffectTargetUnavailable);
        var (lines, failure) = await PlanCreateAsync(run, fx, setup.Allocation, ct);
        if (failure is not null) return failure;
        var keyField = fx.KeyFieldId!.Value;
        foreach (var (itemKey, lineValues, lineModule) in lines)
        {
            var key = fx.KeyFrom is { } kf
                ? ReferenceId((kf.Side == "line" ? lineValues : run.Source)?.GetValueOrDefault($"f_{kf.FieldId}"))
                : itemKey > 0 ? itemKey : run.SourceRecordId;
            if (key is not { } keyId) continue;
            decimal? remaining = null;
            if (fx.Amount is not null)
            {
                if (await AmountAsync(run, fx, lineModule, lineValues, setup.AllocQty, ct) is not { } amount)
                    return ServiceResult.Conflict(MessageRef.Of(MessageText.AllocationAmountInvalid, run.Event.NameI18n));
                if (amount <= 0) continue;
                remaining = amount;
            }
            var (values, error) = await BuildValuesAsync(run, fx, setup.Allocation, lineModule, lineValues, ct, itemKey);
            if (error is not null) return ServiceResult.Conflict(error);
            var dimIds = setup.AllocDims.Select(f => f.Id).ToList();
            var keyText = keyId.ToString(CultureInfo.InvariantCulture);
            var qtyGroups = await Records.SumBalanceAsync(new BalanceSumQuery(setup.Allocation.Id, setup.AllocQty.Id, [keyField, .. dimIds], [keyText], []), ct);
            if (qtyGroups.Any(g => g.MissingScaled > 0)) throw new AllocationIndexIncompleteException();
            var altGroups = await AltOutstandingAsync(setup, [keyField, .. dimIds], keyText, ct);
            foreach (var g in qtyGroups)
            {
                var outstanding = AvailabilityCalculator.Scaled(g.ScaledSum, setup.AllocQty);
                if (outstanding <= 0) continue;
                var take = remaining is { } rem ? Math.Min(rem, outstanding) : outstanding;
                if (take <= 0) break;
                var row = new Dictionary<string, JsonElement?>(values);
                for (var k = 0; k < setup.AllocDims.Count; k++)
                    row[setup.AllocDims[k].Key] = g.Keys[k + 1] is { } dk ? JsonSerializer.SerializeToElement(long.Parse(dk, CultureInfo.InvariantCulture)) : null;
                decimal? alt = null;
                if (setup.AllocAlt is { } af && altGroups.TryGetValue(DynamicModules.Domain.Conversions.ConversionGrouping.TupleKey(g.Keys), out var altOutstanding))
                    alt = -(take == outstanding ? altOutstanding : Round(altOutstanding * take / outstanding, af));
                var created = await WriteAllocationAsync(run, fx, setup, row, keyId, -take, alt, ct);
                if (created is not null) return created;
                if (remaining is not null) remaining -= take;
            }
        }
        return null;
    }

    /// <summary>
    /// 變更再確認的佔用調和（s2g4 C-12 resync，設計 §12.2）：在佔用效果照常補足之前，先把每個鍵（變更前後的每一列；沒有 each 時是來源記錄）
    /// 多佔的量釋放掉——列刪除、不再符合 eachWhere、第一個維度空白時全部釋放；維度變了（例：換第一個維度的值）舊維度全部釋放；
    /// 同維度超過新目標量時釋放超出的部分。接著的 claim 把不足的補到目標量（不足依 onShort）。
    /// 釋放列沿用佔用效果的 set，再套 amend.releaseSet 的覆寫（例：類型＝釋放）。
    /// </summary>
    public Task<ServiceResult?> ResyncAsync(EffectRun run, AmendService.ClosedAmendment amendment, CancellationToken ct) =>
        AllocationSafeAsync(() => ResyncCoreAsync(run, amendment, ct));   // 索引不完整回 409，不是未處理例外的 500（#535）

    private async Task<ServiceResult?> ResyncCoreAsync(EffectRun run, AmendService.ClosedAmendment amendment, CancellationToken ct)
    {
        var releaseSet = run.Event.Definition.Amend?.ReleaseSet ?? [];
        foreach (var fx in run.Event.Definition.Effects.Where(x => x.Kind == EventEffect.ClaimKind))
        {
            ForgetViaReads();   // 同 ApplyAsync：前面的自動動作可能改了參照目標（#587）
            if (await AllocationTargetAsync(fx, ct) is not { } setup) return ServiceResult.Conflict(MessageRef.Of(MessageText.EventAllocationTarget), RuleErrorCodes.EffectTargetUnavailable);
            var keyField = fx.KeyFieldId!.Value;
            // 鍵 → （目前的列值或 null、明細模組、變更前的列值）
            var keys = new Dictionary<long, (IReadOnlyDictionary<string, JsonElement?>? Current, Module? LineModule, IReadOnlyDictionary<string, JsonElement?>? Before)>();
            if (string.IsNullOrEmpty(fx.Each)) keys[run.SourceRecordId] = (run.Source, null, amendment.Before.Header);
            else
            {
                var (child, parentField) = (await Modules.ListDetailModulesAsync(run.SourceModule.Key, ct)).FirstOrDefault(d => d.Child.Key == fx.Each);
                if (child is null) return ServiceResult.Conflict($"來源沒有明細模組「{fx.Each}」", RuleErrorCodes.EffectMissingDetail);
                var lineModule = (await Modules.GetByIdAsync(child.Id, includeChildren: true, ct))!;
                foreach (var row in amendment.Before.Details.GetValueOrDefault(fx.Each) ?? []) keys[row.Id] = (null, lineModule, row.Values);
                foreach (var row in (await Records.ListByRefAsync(parentField.Id, run.SourceRecordId.ToString(CultureInfo.InvariantCulture), ct)).Where(r => !r.DeleteFlag))
                    keys[row.Id] = (RecordValueProcessor.Parse(row.ValuesJson), lineModule, keys.GetValueOrDefault(row.Id).Before);
            }
            foreach (var (key, (current, lineModule, before)) in keys.OrderBy(k => k.Key))
            {
                // 新目標：目前的列（或記錄）符合條件時的維度與目標量；不符合就是 null（全部釋放）
                List<string?>? wantDims = null;
                var wanted = 0m;
                if (current is not null && (lineModule is null || await EachWhereAsync(fx.EachWhere, lineModule, current, ct) is EachVerdict.Create))
                {
                    var (values, error) = await BuildValuesAsync(run, fx, setup.Allocation, lineModule, current, ct, lineModule is null ? 0 : key);
                    if (error is not null) return ServiceResult.Conflict(error);
                    var dims = setup.AllocDims.Select(f => ReferenceId(values.GetValueOrDefault(f.Key))?.ToString(CultureInfo.InvariantCulture)).ToList();
                    if (dims[0] is not null)
                    {
                        if (await AmountAsync(run, fx, lineModule, current, setup.AllocQty, ct) is not { } amount)
                            return ServiceResult.Conflict(MessageRef.Of(MessageText.AllocationAmountInvalid, run.Event.NameI18n));
                        (wantDims, wanted) = (dims, Math.Max(amount, 0));
                    }
                }
                var keyText = key.ToString(CultureInfo.InvariantCulture);
                var dimIds = setup.AllocDims.Select(f => f.Id).ToList();
                var groups = await Records.SumBalanceAsync(new BalanceSumQuery(setup.Allocation.Id, setup.AllocQty.Id, [keyField, .. dimIds], [keyText], []), ct);
                if (groups.Any(g => g.MissingScaled > 0)) throw new AllocationIndexIncompleteException();
                var altGroups = await AltOutstandingAsync(setup, [keyField, .. dimIds], keyText, ct);
                // 佔用列的快照（換算率、set 從來源帶入的值，例：單據單位）變了：舊佔用以舊快照完整釋放，接著的 claim 依新快照重佔（審查 B1）
                var resnap = current is not null && before is not null && SnapshotChanged(fx, before, current, amendment.Before.Header, run.Source);
                if (resnap) wantDims = null;
                // 釋放列的其他欄位：目前的列，列刪除或快照變了時用變更前的值
                var baseLine = resnap ? before : current ?? before;
                // 用變更前的列值時，表頭（header 對應、via、表頭公式）也要用變更前的表頭，快照才一致（二次複審 F1）
                var baseRun = baseLine is not null && ReferenceEquals(baseLine, before) ? run with { Source = amendment.Before.Header } : run;
                Dictionary<string, JsonElement?> baseValues = [];
                if (baseLine is not null)
                {
                    var (values, error) = await BuildValuesAsync(baseRun, fx, setup.Allocation, lineModule, baseLine, ct, lineModule is null ? 0 : key);
                    if (error is null) baseValues = values;
                }
                var allocFields = setup.Allocation.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id);
                foreach (var o in releaseSet)
                    if (allocFields.TryGetValue(o.To, out var to)) baseValues[to.Key] = o.Const is { ValueKind: JsonValueKind.String } c && c.GetString() == "today" && to.Type == FieldType.Date
                        ? JsonSerializer.SerializeToElement(Time.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) : o.Const;
                // 列已刪除：釋放列不再指向那一列（參照驗證不收已刪除的記錄）；維度與數量照寫，可用量照樣扣回
                var lineGone = current is null && lineModule is not null;
                if (lineGone)
                    foreach (var f in allocFields.Values.Where(f => f.Type == FieldType.Reference && ReferenceId(baseValues.GetValueOrDefault(f.Key)) == key))
                        baseValues.Remove(f.Key);
                var keep = wanted;
                foreach (var g in groups)
                {
                    var outstanding = AvailabilityCalculator.Scaled(g.ScaledSum, setup.AllocQty);
                    if (outstanding <= 0) continue;
                    var groupDims = g.Keys.Skip(1).ToList();
                    var same = wantDims is not null && groupDims.SequenceEqual(wantDims);
                    var take = same ? Math.Max(outstanding - keep, 0) : outstanding;
                    if (same) keep = Math.Max(keep - outstanding, 0);
                    if (take <= 0) continue;
                    var row = new Dictionary<string, JsonElement?>(baseValues);
                    for (var k = 0; k < setup.AllocDims.Count; k++)
                        row[setup.AllocDims[k].Key] = groupDims[k] is { } dk ? JsonSerializer.SerializeToElement(long.Parse(dk, CultureInfo.InvariantCulture)) : null;
                    decimal? alt = null;
                    if (setup.AllocAlt is { } af && altGroups.TryGetValue(DynamicModules.Domain.Conversions.ConversionGrouping.TupleKey(g.Keys), out var altOutstanding))
                        alt = -(take == outstanding ? altOutstanding : Round(altOutstanding * take / outstanding, af));
                    if (await WriteAllocationAsync(run, fx, setup, row, lineGone ? null : key, -take, alt, ct) is { } failed) return failed;
                }
            }
        }
        return null;
    }

    /// <summary>
    /// 佔用列的快照在變更前後是否不同（審查 B1）：altRatio 的欄位、set 從來源欄位帶入的值（有 via 時比參照欄位）。
    /// 常數、公式、$row 不算（不隨來源變）；line 側比列值、header 側比表頭值。
    /// </summary>
    private static bool SnapshotChanged(EventEffect fx, IReadOnlyDictionary<string, JsonElement?> beforeLine, IReadOnlyDictionary<string, JsonElement?> currentLine,
        IReadOnlyDictionary<string, JsonElement?> beforeHeader, IReadOnlyDictionary<string, JsonElement?> currentHeader)
    {
        bool Differs(string side, long fieldId)
        {
            var (b, c) = side == "line" ? (beforeLine, currentLine) : (beforeHeader, currentHeader);
            return RawOf(b, fieldId) != RawOf(c, fieldId);
        }
        if (fx.AltRatio is { } r && Differs(r.Side, r.FieldId)) return true;
        return (fx.Set ?? []).Any(s => s.From is { Row: false } f && Differs(f.Side, f.ViaFieldId ?? f.FieldId));
    }

    /// <summary>比較用的值：空白為 null；數字比數值（24 與 24.000 相同）。</summary>
    private static string? RawOf(IReadOnlyDictionary<string, JsonElement?> values, long fieldId) =>
        values.TryGetValue($"f_{fieldId}", out var v) && v is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } e
            ? e.ValueKind == JsonValueKind.Number && e.TryGetDecimal(out var d) ? (d / 1.000000000000000000000000000000000m).ToString(CultureInfo.InvariantCulture) : e.GetRawText()
            : null;

    /// <summary>索引不完整或定義失效（審查 R3）：整個效果 409，不當成沒有佔用。</summary>
    private static async Task<ServiceResult?> AllocationSafeAsync(Func<Task<ServiceResult?>> run)
    {
        try { return await run(); }
        catch (AllocationIndexIncompleteException e) { return e.ToResult(); }
    }

    private async Task<AllocationSetup?> AllocationTargetAsync(EventEffect fx, CancellationToken ct) =>
        await Modules.GetByKeyAsync(fx.TargetModuleKey!, includeChildren: true, ct) is { } target && target.IsWritable() && fx.KeyFieldId is not null
            ? await Availability.SetupAsync(target, ct) : null;

    /// <summary>寫一筆佔用列（數量正＝佔用、負＝釋放）並記事實。</summary>
    private async Task<ServiceResult?> WriteAllocationAsync(
        EffectRun run, EventEffect fx, AllocationSetup setup, Dictionary<string, JsonElement?> values, long? key, decimal qty, decimal? alt, CancellationToken ct)
    {
        var keyField = setup.Allocation.Blocks.SelectMany(b => b.Fields).First(f => f.Id == fx.KeyFieldId);
        values[keyField.Key] = key is { } k ? JsonSerializer.SerializeToElement(k) : null;
        values[setup.AllocQty.Key] = JsonSerializer.SerializeToElement(qty);
        if (setup.AllocAlt is { } af) values[af.Key] = alt is { } a ? JsonSerializer.SerializeToElement(a) : null;
        var created = await Writer.CreateAsync(run.OwnerUserId, setup.Allocation.Key, values, null, ct);
        if (!created.IsSuccess) return created;
        var id = ((RecordService.Data.DynamicRecordResponse)created.Data!).Id;
        AddFact(run, fx, id, id);
        await CommitFactsAsync(ct);
        return null;
    }

    /// <summary>鍵上依維度分組、未釋放的次數量（沒有次數量欄位時空字典）；索引不完整丟例外，不能把缺漏當 0 而讓次數量殘留（#535）。</summary>
    private async Task<Dictionary<string, decimal>> AltOutstandingAsync(AllocationSetup setup, List<long> groupFieldIds, string keyText, CancellationToken ct)
    {
        if (setup.AllocAlt is not { } altField) return [];
        var rows = await Records.SumBalanceAsync(new BalanceSumQuery(setup.Allocation.Id, altField.Id, groupFieldIds, [keyText], []), ct);
        if (rows.Any(g => g.MissingScaled > 0)) throw new AllocationIndexIncompleteException();
        return rows.ToDictionary(g => DynamicModules.Domain.Conversions.ConversionGrouping.TupleKey(g.Keys), g => AvailabilityCalculator.Scaled(g.ScaledSum, altField));
    }

    /// <summary>鍵上目前未釋放的佔用量。</summary>
    private async Task<decimal> OutstandingAsync(AllocationSetup setup, long keyFieldId, long key, CancellationToken ct)
    {
        var rows = await Records.SumBalanceAsync(new BalanceSumQuery(setup.Allocation.Id, setup.AllocQty.Id, [keyFieldId],
            [key.ToString(CultureInfo.InvariantCulture)], []), ct);
        if (rows.Any(r => r.MissingScaled > 0)) throw new AllocationIndexIncompleteException();
        return rows.Sum(r => AvailabilityCalculator.Scaled(r.ScaledSum, setup.AllocQty));
    }

    /// <summary>amount 公式的值，依佔用數量欄位的小數位數四捨五入；算不出數字時 null。日曆函式照工作日曆與營運時區算（HRM 設計 §6.3）。</summary>
    private async Task<decimal?> AmountAsync(EffectRun run, EventEffect fx, Module? lineModule, IReadOnlyDictionary<string, JsonElement?>? lineValues, Field qty,
        CancellationToken ct)
    {
        var f = fx.Amount!;
        var module = f.Side == "line" ? lineModule ?? run.SourceModule : run.SourceModule;
        var parsed = FormulaParser.Parse(f.Expr, module);
        if (parsed.Node is null) return null;
        // 數量公式引用的空白數字欄位以 0 計（例：還沒有任何履約的履約量是空的），否則整條公式算不出數字
        var values = new Dictionary<string, JsonElement?>((f.Side == "line" ? lineValues : run.Source) ?? run.Source);
        var fields = module.Blocks.SelectMany(b => b.Fields).ToDictionary(x => x.Id);
        foreach (var id in parsed.FieldRefs)
            if (fields.TryGetValue(id, out var referenced) && referenced.Type is FieldType.Integer or FieldType.Decimal or FieldType.Currency or FieldType.Percent or FieldType.Formula
                && values.GetValueOrDefault(referenced.Key) is null or { ValueKind: JsonValueKind.Null })
                values[referenced.Key] = JsonSerializer.SerializeToElement(0);
        var value = FormulaEvaluator.Evaluate(parsed.Node, module, values, await envs.ForExpressionAsync(f.Expr, ct), ScaledNumber.ScaleOf(qty));
        return Number(value) is { } d ? Round(d, qty) : null;
    }

    /// <summary>明細列的列次（依 Id 遞增，從 1 起），給不足訊息用；沒有 each 時空。</summary>
    private async Task<Dictionary<long, int>> LineSeqAsync(EffectRun run, EventEffect fx, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(fx.Each)) return [];
        var (_, parentField) = (await Modules.ListDetailModulesAsync(run.SourceModule.Key, ct)).FirstOrDefault(d => d.Child.Key == fx.Each);
        if (parentField is null) return [];
        return (await Records.ListByRefAsync(parentField.Id, run.SourceRecordId.ToString(CultureInfo.InvariantCulture), ct))
            .Where(r => !r.DeleteFlag).OrderBy(r => r.Id).Select((r, i) => (r.Id, i + 1)).ToDictionary(x => x.Id, x => x.Item2);
    }

    private static decimal? Number(JsonElement? v) =>
        v is { ValueKind: JsonValueKind.Number } n ? n.GetDecimal()
        : v is { ValueKind: JsonValueKind.String } s && decimal.TryParse(s.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static decimal Round(decimal d, Field f) => Math.Round(d, ScaledNumber.ScaleOf(f), MidpointRounding.AwayFromZero);

    private static string Format(decimal d) => d.ToString("0.############", CultureInfo.InvariantCulture);
}
