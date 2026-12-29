using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.AllocationService;

/// <summary>一組佔用設定（s2g4 C-06）：佔用帳與它佔的餘額分錄，維度依序對應。</summary>
public sealed record AllocationSetup(
    Module Allocation, LedgerAllocation Def, Field AllocQty, IReadOnlyList<Field> AllocDims, Field? AllocAlt,
    Module Balance, LedgerBalance BalanceDef, Field BalanceQty, IReadOnlyList<Field> BalanceDims);

/// <summary>某一層維度（前 k 個維度有值）的現量、已佔用、可用。</summary>
public sealed record AvailabilityLevel(int Depth, decimal OnHand, decimal Allocated)
{
    public decimal Available => OnHand - Allocated;
}

/// <summary>
/// 可用量報表的一列：Keys 依餘額維度順序（RefKey，null＝空白）；Excluded 是被排除條件拿掉、不算進 OnHand 的現量。
/// Available 和單點 API 同義（審查 R7，D-62）：從第一層到這一列有值的最深一層，各層（現量－已佔用）取最小值。
/// </summary>
public sealed record AvailabilityRow(IReadOnlyList<string?> Keys, decimal OnHand, decimal Excluded, decimal Allocated, decimal Available);

/// <summary>
/// 可用量（s2g4 C-06，設計 §15.3 D-42）：可用＝餘額（排除啟用中的排除條件）－已佔用；已佔用是佔這本餘額的所有佔用帳合計（D-61，審查 R4）。
/// 排除條件只扣現量、不扣佔用：落在不計入位置的佔用仍是承諾，照算（之後才改成不計入時，報表看得到超額佔用，T-G30）。
/// 指定前 n 個維度時，每一層（只看前 1 個、前 2 個…前 n 個）都要有足夠的可用量，取最小值：只佔上層總量的佔用（深層維度空白）壓在上層。
/// 全部走索引的 ScaledValue 加總；索引不完整丟 <see cref="AllocationIndexIncompleteException"/>（fail closed）。
/// </summary>
public class AvailabilityCalculator(IModuleRepository modules, ILedgerRepository ledgers, IRecordRepository records, Common.Time.IBusinessTime time)
{
    /// <summary>
    /// 佔用帳模組的設定；不是佔用帳時 null。宣告了佔用、定義卻失效（餘額分錄不在、欄位被刪或停用、數量沒有索引、維度數不符）時
    /// 丟 <see cref="AllocationIndexIncompleteException"/>（AllocationDefinitionBroken，審查 R3）：不當成沒有佔用帳而放行。
    /// </summary>
    public async Task<AllocationSetup?> SetupAsync(Module allocation, CancellationToken ct)
    {
        if ((await ledgers.GetByModuleAsync(allocation.Id, ct))?.Definition.Allocation is not { } def) return null;
        if (await modules.GetByIdAsync(def.BalanceModuleId, includeChildren: true, ct) is not { } balance
            || (await ledgers.GetByModuleAsync(balance.Id, ct))?.Definition.Balance is not { } balanceDef) throw AllocationIndexIncompleteException.Broken();
        var af = allocation.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active).ToDictionary(f => f.Id);
        var bf = balance.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active).ToDictionary(f => f.Id);
        if (!af.TryGetValue(def.QtyFieldId, out var aq) || !bf.TryGetValue(balanceDef.QtyFieldId, out var bq)
            || !RecordIndexer.ShouldIndex(aq) || !RecordIndexer.ShouldIndex(bq)
            || def.Dims.Any(d => !af.ContainsKey(d)) || balanceDef.Dims.Any(d => !bf.ContainsKey(d)) || def.Dims.Count == 0 || def.Dims.Count > balanceDef.Dims.Count
            || def.AltFieldId is { } altId && !af.ContainsKey(altId)) throw AllocationIndexIncompleteException.Broken();
        return new AllocationSetup(allocation, def, aq, def.Dims.Select(d => af[d]).ToList(), def.AltFieldId is { } alt ? af.GetValueOrDefault(alt) : null,
            balance, balanceDef, bq, balanceDef.Dims.Select(d => bf[d]).ToList());
    }

    /// <summary>佔這本餘額分錄的佔用設定（守衛用）；沒有時空清單。</summary>
    public async Task<List<AllocationSetup>> SetupsOfBalanceAsync(long balanceModuleId, CancellationToken ct)
    {
        var result = new List<AllocationSetup>();
        foreach (var l in (await ledgers.ListAsync(ct)).Where(l => l.Definition.Allocation?.BalanceModuleId == balanceModuleId))
            if (await modules.GetByIdAsync(l.ModuleId, includeChildren: true, ct) is { } m && await SetupAsync(m, ct) is { } s) result.Add(s);
        return result;
    }

    /// <summary>每一層的現量與佔用；dims 依餘額維度順序（RefKey），遇到第一個空白就停。</summary>
    public async Task<List<AvailabilityLevel>> LevelsAsync(AllocationSetup s, IReadOnlyList<string?> dims, CancellationToken ct)
    {
        var exclude = await ExclusionsAsync(s, ct);
        var shared = await SetupsOfBalanceAsync(s.Balance.Id, ct);
        var levels = new List<AvailabilityLevel>();
        // 佔用帳的維度可以只對應餘額的前幾個（s2g5，例：佔用不綁最後一個維度）：只算到佔用帳的維度數；
        // 共用同一本餘額、維度較少的佔用帳在更深的層不扣（視同深層維度空白，壓在上層）
        for (var depth = 1; depth <= Math.Min(dims.Count, s.AllocDims.Count) && dims[depth - 1] is not null; depth++)
        {
            var prefix = dims.Take(depth).ToList();
            var onHand = Sum(await records.SumBalanceAsync(new BalanceSumQuery(s.Balance.Id, s.BalanceQty.Id,
                s.BalanceDims.Take(depth).Select(f => f.Id).ToList(), prefix, exclude), ct), s.BalanceQty);
            var allocated = 0m;
            foreach (var a in shared.Where(a => a.AllocDims.Count >= depth))
                allocated += Sum(await records.SumBalanceAsync(new BalanceSumQuery(a.Allocation.Id, a.AllocQty.Id,
                    a.AllocDims.Take(depth).Select(f => f.Id).ToList(), prefix, []), ct), a.AllocQty);
            levels.Add(new AvailabilityLevel(depth, onHand, allocated));
        }
        return levels;
    }

    /// <summary>可用量＝各層可用的最小值；第一個維度空白時 null（不算）。</summary>
    public async Task<decimal?> AvailableAsync(AllocationSetup s, IReadOnlyList<string?> dims, CancellationToken ct)
    {
        var levels = await LevelsAsync(s, dims, ct);
        return levels.Count == 0 ? null : levels.Min(l => l.Available);
    }

    /// <summary>可用量報表：依全部維度分組；firstDim 有值時只看那個第一維度（例：單一主檔記錄）。</summary>
    public async Task<List<AvailabilityRow>> ListAsync(AllocationSetup s, string? firstDim, CancellationToken ct)
    {
        var exclude = await ExclusionsAsync(s, ct);
        var prefix = firstDim is null ? new List<string?>() : [firstDim];
        // 依佔用帳的維度數分組（s2g5：餘額可以比佔用多一層，例：報表仍是兩層、更深的維度只用在排除與建議）
        var depth = s.AllocDims.Count;
        var balanceDims = s.BalanceDims.Take(depth).Select(f => f.Id).ToList();
        var onHand = await records.SumBalanceAsync(new BalanceSumQuery(s.Balance.Id, s.BalanceQty.Id, balanceDims, prefix, exclude), ct);
        var all = exclude.Count == 0 ? onHand
            : await records.SumBalanceAsync(new BalanceSumQuery(s.Balance.Id, s.BalanceQty.Id, balanceDims, prefix, []), ct);
        var allocated = new List<(BalanceSumRow Row, Field Qty)>();
        foreach (var a in await SetupsOfBalanceAsync(s.Balance.Id, ct))
            allocated.AddRange((await records.SumBalanceAsync(new BalanceSumQuery(a.Allocation.Id, a.AllocQty.Id, a.AllocDims.Take(depth).Select(f => f.Id).ToList(), prefix, []), ct))
                .Select(r => (r.Keys.Count < depth ? r with { Keys = [.. r.Keys, .. Enumerable.Repeat<string?>(null, depth - r.Keys.Count)] } : r, a.AllocQty)));
        if (onHand.Concat(all).Concat(allocated.Select(x => x.Row)).Any(r => r.MissingScaled > 0)) throw new AllocationIndexIncompleteException();
        var rows = new Dictionary<string, (IReadOnlyList<string?> Keys, decimal OnHand, decimal All, decimal Allocated)>();
        string Key(IReadOnlyList<string?> k) => DynamicModules.Domain.Conversions.ConversionGrouping.TupleKey(k);
        (IReadOnlyList<string?>, decimal, decimal, decimal) Row(IReadOnlyList<string?> keys) => rows.GetValueOrDefault(Key(keys), (keys, 0m, 0m, 0m));
        foreach (var r in onHand) { var e = Row(r.Keys); rows[Key(r.Keys)] = (e.Item1, Scaled(r.ScaledSum, s.BalanceQty), e.Item3, e.Item4); }
        foreach (var r in all) { var e = Row(r.Keys); rows[Key(r.Keys)] = (e.Item1, e.Item2, Scaled(r.ScaledSum, s.BalanceQty), e.Item4); }
        foreach (var (r, qty) in allocated) { var e = Row(r.Keys); rows[Key(r.Keys)] = (e.Item1, e.Item2, e.Item3, e.Item4 + Scaled(r.ScaledSum, qty)); }
        // 各層的（現量－已佔用）：前 d 個維度相同的列加總，和 LevelsAsync 的分組一致
        var levels = new Dictionary<string, decimal>();
        foreach (var r in rows.Values)
            for (var d = 1; d <= r.Keys.Count && r.Keys[d - 1] is not null; d++)
            {
                var k = d + "\u001e" + Key(r.Keys.Take(d).ToList());
                levels[k] = levels.GetValueOrDefault(k) + r.OnHand - r.Allocated;
            }
        decimal Effective(IReadOnlyList<string?> keys)
        {
            var min = decimal.MaxValue;
            for (var d = 1; d <= keys.Count && keys[d - 1] is not null; d++)
                min = Math.Min(min, levels[d + "\u001e" + Key(keys.Take(d).ToList())]);
            return min;
        }
        return rows.Values.Where(r => r.Keys[0] is not null && (r.All != 0 || r.Allocated != 0))
            .Select(r => new AvailabilityRow(r.Keys, r.OnHand, r.All - r.OnHand, r.Allocated, Effective(r.Keys))).ToList();
    }

    /// <summary>
    /// 依序建議（s2g5 C-06）：前面的維度固定為 <paramref name="prefix"/>，最後一個維度的每個值（含空白）是一個候選；
    /// 候選的量＝餘額（排除啟用中的排除條件，例：過期），只取大於 0 的；依 suggest.order 排序（空值排最後、再依記錄 Id，空白候選最後），
    /// 依序填到 <paramref name="need"/> 為止。不夠時只回可用的部分（不足由寫入時的檢查擋）。佔用不綁最後一個維度（§16），這裡不扣佔用。
    /// 沒有宣告 suggest、或 prefix 不是「全部維度扣掉最後一個」時回 null。
    /// </summary>
    public async Task<List<(string? Key, decimal Qty, decimal OnHand)>?> SuggestAsync(
        Module balanceModule, LedgerBalance def, IReadOnlyList<string?> prefix, decimal need, CancellationToken ct)
    {
        if (def.Suggest is not { } suggest || prefix.Count != def.Dims.Count - 1 || prefix.Any(p => p is null)) return null;
        var bf = balanceModule.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active).ToDictionary(f => f.Id);
        if (!bf.TryGetValue(def.QtyFieldId, out var qty) || def.Dims.Any(d => !bf.ContainsKey(d))) throw AllocationIndexIncompleteException.Broken();
        var setup = new AllocationSetup(balanceModule, null!, qty, [], null, balanceModule, def, qty, def.Dims.Select(d => bf[d]).ToList());
        var exclude = await ExclusionsAsync(setup, ct);
        var rows = await records.SumBalanceAsync(new BalanceSumQuery(balanceModule.Id, qty.Id, def.Dims, prefix, exclude), ct);
        if (rows.Any(r => r.MissingScaled > 0)) throw new AllocationIndexIncompleteException();
        var candidates = rows.Select(r => (Key: r.Keys[^1], OnHand: Scaled(r.ScaledSum, qty))).Where(c => c.OnHand > 0).ToList();

        var lastDim = bf[def.Dims[^1]];
        if (lastDim.Config.RefTarget?.Key is not { } targetKey || await modules.GetByKeyAsync(targetKey, includeChildren: true, ct) is not { } target)
            throw AllocationIndexIncompleteException.Broken();
        var keys = suggest.Order.Where(k => k.ViaFieldId == lastDim.Id).ToList();
        // 排序鍵失效（維度不是最後一個、或排序欄位不在候選模組或已停用）：定義已失效，不用殘值排序（s2g5 審查 R12）
        var targetFields = target.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active).Select(f => f.Id).ToHashSet();
        if (keys.Count != suggest.Order.Count || keys.Any(k => !targetFields.Contains(k.FieldId))) throw AllocationIndexIncompleteException.Broken();
        var ids = candidates.Where(c => c.Key is not null).Select(c => long.Parse(c.Key!, CultureInfo.InvariantCulture)).ToList();
        var values = (await records.ListByIdsAsync(target.Id, ids, ct)).ToDictionary(r => r.Id.ToString(CultureInfo.InvariantCulture), r => RecordValueProcessor.Parse(r.ValuesJson));
        // 成立前提（審查 R8）：不成立的候選這個鍵當成空值
        var applies = new Dictionary<LedgerSuggestKey, Func<IReadOnlyDictionary<string, JsonElement?>?, bool>>();
        foreach (var k in keys.Where(k => k.OnlyIf is not null))
            applies[k] = await OnlyIfAsync(target, k.OnlyIf!, values.Values, ct);
        JsonElement? KeyValue(string key, LedgerSuggestKey k)
        {
            var row = values.GetValueOrDefault(key);
            return applies.TryGetValue(k, out var holds) && !holds(row) ? null : row?.GetValueOrDefault($"f_{k.FieldId}");
        }
        int Compare((string? Key, decimal OnHand) a, (string? Key, decimal OnHand) b)
        {
            if (a.Key is null || b.Key is null) return (a.Key is null ? 1 : 0) - (b.Key is null ? 1 : 0);
            foreach (var k in keys)
            {
                var va = Sortable(KeyValue(a.Key, k));
                var vb = Sortable(KeyValue(b.Key, k));
                if (va is null || vb is null) { if ((va is null) != (vb is null)) return va is null ? 1 : -1; continue; }
                var c = va.Value.Number is { } na && vb.Value.Number is { } nb ? na.CompareTo(nb) : string.CompareOrdinal(va.Value.Text, vb.Value.Text);
                if (c != 0) return k.Desc ? -c : c;
            }
            return long.Parse(a.Key, CultureInfo.InvariantCulture).CompareTo(long.Parse(b.Key, CultureInfo.InvariantCulture));
        }
        candidates.Sort(Compare);
        var result = new List<(string? Key, decimal Qty, decimal OnHand)>();
        var remaining = need;
        foreach (var c in candidates)
        {
            if (remaining <= 0) break;
            var take = Math.Min(c.OnHand, remaining);
            result.Add((c.Key, take, c.OnHand));
            remaining -= take;
        }
        return result;
    }

    /// <summary>排序用的值：數字比數值，其他（日期 yyyy-MM-dd、文字、參照鍵）比字串；空白回 null。</summary>
    private static (decimal? Number, string Text)? Sortable(JsonElement? v) => v switch
    {
        null or { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => null,
        { ValueKind: JsonValueKind.Number } n => (n.GetDecimal(), ""),
        { ValueKind: JsonValueKind.String } s when s.GetString() is { Length: > 0 } t => (null, t),
        { ValueKind: JsonValueKind.String } => null,
        { } o => (null, o.GetRawText())
    };

    /// <summary>啟用中的排除條件 → 餘額的排除值（維度指向的記錄裡欄位等於比較值的那些）。</summary>
    public async Task<List<BalanceExclusion>> ExclusionsAsync(AllocationSetup s, CancellationToken ct, DateOnly? on = null)
    {
        var balance = new List<BalanceExclusion>();
        foreach (var x in s.BalanceDef.Exclude.Where(x => x.Active))
        {
            var dim = s.BalanceDims.ToList().FindIndex(f => f.Id == x.ViaFieldId);
            // 排除條件失效（維度或旗標欄位不在、停用）時 fail closed（審查 R3）：略過會把該排除的現量算成可用
            if (dim < 0 || s.BalanceDims[dim].Config.RefTarget?.Key is not { } targetKey
                || await modules.GetByKeyAsync(targetKey, includeChildren: true, ct) is not { } target
                || !target.Blocks.SelectMany(b => b.Fields).Any(f => f.Id == x.FieldId && f.Status == FieldStatus.Active)) throw AllocationIndexIncompleteException.Broken();
            // s2g5：before today（日期早於營運時區今天，例：過期）在查詢時計算；其餘比較值相等
            var today = (on ?? time.Today).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var eq = x.Before is null ? x.EqualsValue.GetRawText() : null;
            bool Hit(JsonElement v) => x.Before is null ? v.GetRawText() == eq
                : v.ValueKind == JsonValueKind.String && v.GetString() is { Length: >= 10 } d && string.CompareOrdinal(d[..10], today) < 0;
            var hits = (await records.ListLiveValuesAsync(target.Id, ct))
                .Select(r => (r.Id, Values: RecordValueProcessor.Parse(r.ValuesJson)))
                .Where(r => r.Values.GetValueOrDefault($"f_{x.FieldId}") is { } v && Hit(v)).ToList();
            // 成立前提（審查 R8）：不成立的記錄不排除（例：品項沒有效期控管，過期批號照常可用）
            if (x.OnlyIf is { } onlyIf)
            {
                var holds = await OnlyIfAsync(target, onlyIf, hits.Select(h => h.Values), ct);
                hits = hits.Where(h => holds(h.Values)).ToList();
            }
            var keys = hits.Select(r => r.Id.ToString(CultureInfo.InvariantCulture)).ToList();
            balance.Add(new BalanceExclusion(s.BalanceDims[dim].Id, keys));
        }
        return balance;
    }

    /// <summary>
    /// 成立前提：回傳「這筆維度記錄的前提是否成立」。前提欄位失效時 fail closed（擲 Broken）；記錄的參照空白或指到的記錄不在時不成立。
    /// 以系統身分讀（政策判斷，不回傳任何值給呼叫端）。
    /// </summary>
    private async Task<Func<IReadOnlyDictionary<string, JsonElement?>?, bool>> OnlyIfAsync(
        Module dimTarget, LedgerOnlyIf onlyIf, IEnumerable<IReadOnlyDictionary<string, JsonElement?>> rows, CancellationToken ct)
    {
        if (dimTarget.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == onlyIf.RefFieldId && f.Status == FieldStatus.Active)
                is not { Type: FieldType.Reference, Config.RefTarget: { Kind: Domain.ValueObjects.ReferenceTarget.ModuleKind } refTarget } refField
            || await modules.GetByKeyAsync(refTarget.Key, includeChildren: true, ct) is not { } next
            || !next.Blocks.SelectMany(b => b.Fields).Any(f => f.Id == onlyIf.FieldId && f.Status == FieldStatus.Active))
            throw AllocationIndexIncompleteException.Broken();
        static long? IdOf(JsonElement? v) =>
            v is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } e && Domain.FieldTypes.Handlers.ReferenceHandler.KeyOf(e) is { } key
            && long.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;
        var ids = rows.Select(r => IdOf(r.GetValueOrDefault(refField.Key))).OfType<long>().Distinct().ToList();
        var eq = onlyIf.EqualsValue.GetRawText();
        var ok = (await records.ListByIdsAsync(next.Id, ids, ct)).Where(r => !r.DeleteFlag)
            .Where(r => RecordValueProcessor.Parse(r.ValuesJson).GetValueOrDefault($"f_{onlyIf.FieldId}") is { } v && v.GetRawText() == eq)
            .Select(r => r.Id).ToHashSet();
        return row => row is not null && IdOf(row.GetValueOrDefault(refField.Key)) is { } id && ok.Contains(id);
    }

    private static decimal Sum(List<BalanceSumRow> rows, Field qty)
    {
        if (rows.Any(r => r.MissingScaled > 0)) throw new AllocationIndexIncompleteException();
        return rows.Sum(r => Scaled(r.ScaledSum, qty));
    }

    public static decimal Scaled(long scaled, Field qty)
    {
        var scale = ScaledNumber.ScaleOf(qty);
        var d = (decimal)scaled;
        for (var i = 0; i < scale; i++) d /= 10m;
        return d;
    }
}

/// <summary>
/// 數量索引不完整（有索引列卻沒有 ScaledValue），或餘額／佔用定義失效（Broken，審查 R3）：呼叫端回 409（訊息鍵即 Message），不放行。
/// </summary>
public sealed class AllocationIndexIncompleteException(string key = MessageText.AllocationIndexIncomplete) : Exception(key)
{
    public static AllocationIndexIncompleteException Broken() => new(MessageText.AllocationDefinitionBroken);

    public ServiceResult ToResult() => ServiceResult.Conflict(MessageRef.Of(Message), Message);
}
