using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes.Handlers;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.AllocationService;

/// <summary>
/// 到期標示（s2g5 §10.5，最終審查 F前2）：餘額分錄的排除條件宣告了 <see cref="LedgerExclude.Before"/> 時，它指向的模組（候選模組）的記錄
/// 依那個日期欄位標「已過期」（早於營運時區今天）；有 <see cref="LedgerExclude.SoonDays"/> 時，剩餘天數不超過門檻標「快到期」。
/// 自動分配的子表列（<see cref="LedgerFill.DimFieldId"/> 所在模組）帶它指向的候選記錄的標示。查詢時計算，不存。
/// 揭露以目前使用者判斷（fail closed）：候選記錄讀不到、日期或成立前提／門檻的參照欄位看不到時不標；
/// 成立前提的值看不到時不標；門檻看不到時只標「已過期」（它不依門檻）。
/// 一批記錄一起算：候選記錄、成立前提與門檻各一次查回，查詢數不隨列數成長（#594）。
/// </summary>
public class DueMarks(ILedgerRepository ledgers, IModuleRepository modules, IRecordRepository records, EventService.MatchDisclosure disclosure, IBusinessTime time)
{
    public const string Expired = "expired", Soon = "soon";

    private sealed record Marker(Module Target, LedgerExclude Rule);

    private Dictionary<long, Marker>? _byTarget;
    /// <summary>子表模組 Id → （子表上指向候選記錄的欄位, 候選模組 Id）。</summary>
    private Dictionary<long, (Field Dim, long TargetId)>? _byFillModule;
    private readonly Dictionary<long, EffectivePermissions?> _views = [];
    private readonly Dictionary<long, string?> _states = [];

    private async Task LoadAsync(CancellationToken ct)
    {
        if (_byTarget is not null) return;
        _byTarget = [];
        _byFillModule = [];
        foreach (var ledger in await ledgers.ListAsync(ct))
        {
            if (ledger.Definition.Balance is not { } balance) continue;
            if (await modules.GetByIdAsync(ledger.ModuleId, includeChildren: true, ct) is not { } own) continue;
            var ownFields = own.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id);
            foreach (var rule in balance.Exclude.Where(x => x.Before is not null))
                if (ownFields.GetValueOrDefault(rule.ViaFieldId)?.Config.RefTarget?.Key is { } key
                    && await modules.GetByKeyAsync(key, includeChildren: true, ct) is { } target)
                    _byTarget.TryAdd(target.Id, new Marker(target, rule));
            foreach (var fill in balance.Suggest?.Fill ?? [])
                if (await modules.GetByFieldIdAsync(fill.DimFieldId, ct) is { } sub
                    && sub.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == fill.DimFieldId) is { Config.RefTarget.Key: { } dimKey } dim
                    && await modules.GetByKeyAsync(dimKey, includeChildren: false, ct) is { } dimTarget)
                    _byFillModule.TryAdd(sub.Id, (dim, dimTarget.Id));
        }
    }

    /// <summary>這批記錄（同一個模組）的標示：記錄 Id → expired／soon；沒有標示的不列。<paramref name="hidden"/> 是讀者在這個模組看不到的欄位。</summary>
    public async Task<IReadOnlyDictionary<long, string>> ForAsync(Module module, IReadOnlyList<Record> rows, IReadOnlySet<long> hidden, CancellationToken ct)
    {
        var result = new Dictionary<long, string>();
        if (rows.Count == 0) return result;
        await LoadAsync(ct);
        if (_byTarget!.ContainsKey(module.Id))
        {
            await StatesAsync(module.Id, rows, ct);
            foreach (var r in rows)
                if (_states[r.Id] is { } s) result[r.Id] = s;
        }
        else if (_byFillModule!.TryGetValue(module.Id, out var fill) && !hidden.Contains(fill.Dim.Id) && _byTarget.ContainsKey(fill.TargetId))
        {
            var dims = rows.Select(r => (r.Id, Target: RefId(RecordValueProcessor.Parse(r.ValuesJson), fill.Dim.Key))).Where(x => x.Target is not null).ToList();
            var targets = dims.Select(x => x.Target!.Value).Distinct().ToList();
            if (targets.Count > 0) await StatesAsync(fill.TargetId, await records.ListByIdsAsync(fill.TargetId, targets, ct), ct);
            foreach (var (id, target) in dims)
                if (_states.GetValueOrDefault(target!.Value) is { } s) result[id] = s;
        }
        return result;
    }

    /// <summary>候選記錄（例：建議回應的維度）的標示；模組沒有到期設定或讀者不能看時 null。</summary>
    public async Task<string?> OfAsync(long recordId, CancellationToken ct)
    {
        await LoadAsync(ct);
        if (_byTarget!.Count == 0 || await records.GetAsync(recordId, ct) is not { } r || !_byTarget.ContainsKey(r.ModuleId)) return null;
        await StatesAsync(r.ModuleId, [r], ct);
        return _states[r.Id];
    }

    /// <summary>算這批候選記錄（同一個模組）的標示，記在 <see cref="_states"/>；算過的不重算。</summary>
    private async Task StatesAsync(long moduleId, IReadOnlyList<Record> located, CancellationToken ct)
    {
        var rows = located.Where(r => !_states.ContainsKey(r.Id)).DistinctBy(r => r.Id).ToList();
        foreach (var r in rows) _states[r.Id] = null;
        if (rows.Count == 0) return;
        var (target, rule) = _byTarget![moduleId];
        if (await ViewAsync(target, ct) is not { } view || view.HiddenFieldIds.Contains(rule.FieldId)
            || (rule.OnlyIf is not null && view.HiddenFieldIds.Contains(rule.OnlyIf.RefFieldId))) return;
        var fields = target.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id);
        if (!fields.TryGetValue(rule.FieldId, out var dateField)) return;
        // 範圍有限制時值取自範圍判斷的那一次查詢（#539），傳入的那筆只用來定位；範圍不限就用手上那筆（同 RecordScopeCheck.ReadInScopeAsync）
        var seen = view.Records.IsAll ? rows : await records.ListInScopeAsync(moduleId, rows.Select(r => r.Id).ToList(), view.Records, ct);
        var dated = seen.Where(r => !r.DeleteFlag).Select(r => (r.Id, Values: RecordValueProcessor.Parse(r.ValuesJson)))
            .Select(r => (r.Id, r.Values, Date: DateOf(r.Values.GetValueOrDefault(dateField.Key)))).Where(r => r.Date is not null).ToList();
        if (rule.OnlyIf is { } onlyIf)
        {
            // 成立前提：參照的記錄讀得到、欄位看得到、值相等才成立（看不到一律不成立，不標）
            var actual = await ReferencedValuesAsync(fields, dated.Select(r => r.Values), onlyIf.RefFieldId, onlyIf.FieldId, ct);
            var expected = onlyIf.EqualsValue.GetRawText();
            dated = dated.Where(r => actual(r.Values)?.GetRawText() == expected).ToList();
        }
        var today = time.Today.DayNumber;
        var coming = dated.Where(r => r.Date!.Value.DayNumber >= today).ToList();
        foreach (var r in dated.Except(coming)) _states[r.Id] = Expired;
        if (rule.SoonDays is not { } soon || view.HiddenFieldIds.Contains(soon.RefFieldId)) return;
        var days = await ReferencedValuesAsync(fields, coming.Select(r => r.Values), soon.RefFieldId, soon.FieldId, ct);
        foreach (var r in coming)
            if (days(r.Values) is { ValueKind: JsonValueKind.Number } n && n.TryGetDecimal(out var limit) && r.Date!.Value.DayNumber - today <= limit)
                _states[r.Id] = Soon;
    }

    /// <summary>
    /// 這些列的 <paramref name="refFieldId"/> 指向的記錄上，<paramref name="fieldId"/> 的值：一次查回，回依列取值的函式。
    /// 指向的記錄讀者看不到、已刪除，或欄位看不到時是 null；範圍判斷與取值同一次查詢（#539）。
    /// </summary>
    private async Task<Func<IReadOnlyDictionary<string, JsonElement?>, JsonElement?>> ReferencedValuesAsync(
        Dictionary<long, Field> fields, IEnumerable<IReadOnlyDictionary<string, JsonElement?>> rows, long refFieldId, long fieldId, CancellationToken ct)
    {
        if (fields.GetValueOrDefault(refFieldId) is not { Config.RefTarget: { Kind: ReferenceTarget.ModuleKind, Key: var key } } refField) return _ => null;
        var ids = rows.Select(v => RefId(v, refField.Key)).OfType<long>().Distinct().ToList();
        if (ids.Count == 0 || await modules.GetByKeyAsync(key, includeChildren: true, ct) is not { } next
            || next.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == fieldId) is not { } field
            || await ViewAsync(next, ct) is not { } view || view.HiddenFieldIds.Contains(fieldId)) return _ => null;
        var values = (await records.ListInScopeAsync(next.Id, ids, view.Records, ct)).Where(r => !r.DeleteFlag)
            .ToDictionary(r => r.Id, r => RecordValueProcessor.Parse(r.ValuesJson).GetValueOrDefault(field.Key));
        return v => RefId(v, refField.Key) is { } id ? values.GetValueOrDefault(id) : null;
    }

    /// <summary>讀者對這個模組的有效權限；整個請求只查一次。看不到回 null。</summary>
    private async Task<EffectivePermissions?> ViewAsync(Module module, CancellationToken ct)
    {
        if (!_views.TryGetValue(module.Id, out var view)) _views[module.Id] = view = await disclosure.ModuleViewAsync(module, ct);
        return view;
    }

    private static long? RefId(IReadOnlyDictionary<string, JsonElement?> values, string key) =>
        values.GetValueOrDefault(key) is { ValueKind: JsonValueKind.Number or JsonValueKind.String } v
        && long.TryParse(ReferenceHandler.KeyOf(v), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    private static DateOnly? DateOf(JsonElement? v) =>
        v is { ValueKind: JsonValueKind.String } s && DateOnly.TryParse(s.GetString()?[..Math.Min(10, s.GetString()!.Length)], CultureInfo.InvariantCulture, out var d) ? d : null;
}
