using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes.Handlers;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.AllocationService;

/// <summary>
/// 到期標示（s2g5 §10.5，最終審查 F前2）：餘額分錄的排除條件宣告了 <see cref="LedgerExclude.Before"/> 時，它指向的模組（候選模組）的記錄
/// 依那個日期欄位標「已過期」（早於營運時區今天）；有 <see cref="LedgerExclude.SoonDays"/> 時，剩餘天數不超過門檻標「快到期」。
/// 自動分配的子表列（<see cref="LedgerFill.DimFieldId"/> 所在模組）帶它指向的候選記錄的標示。查詢時計算，不存。
/// 揭露以目前使用者判斷（fail closed）：候選記錄讀不到、日期或成立前提／門檻的參照欄位看不到時不標；
/// 成立前提的值看不到時不標；門檻看不到時只標「已過期」（它不依門檻）。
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
            foreach (var r in rows)
                if (await StateAsync(module.Id, r, ct) is { } s) result[r.Id] = s;
        }
        else if (_byFillModule!.TryGetValue(module.Id, out var fill) && !hidden.Contains(fill.Dim.Id) && _byTarget.ContainsKey(fill.TargetId))
        {
            foreach (var r in rows)
                if (RefId(RecordValueProcessor.Parse(r.ValuesJson), fill.Dim.Key) is { } id
                    && await records.GetAsync(id, ct) is { } target && await StateAsync(fill.TargetId, target, ct) is { } s)
                    result[r.Id] = s;
        }
        return result;
    }

    /// <summary>候選記錄（例：建議回應的維度）的標示；模組沒有到期設定或讀者不能看時 null。</summary>
    public async Task<string?> OfAsync(long recordId, CancellationToken ct)
    {
        await LoadAsync(ct);
        if (_byTarget!.Count == 0 || await records.GetAsync(recordId, ct) is not { } r || !_byTarget.ContainsKey(r.ModuleId)) return null;
        return await StateAsync(r.ModuleId, r, ct);
    }

    private async Task<string?> StateAsync(long moduleId, Record record, CancellationToken ct)
    {
        if (_states.TryGetValue(record.Id, out var known)) return known;
        var (target, rule) = _byTarget![moduleId];
        string? state = null;
        if (await SeenAsync(target, record, ct) is { } seen && seen.View is var view && !view.HiddenFieldIds.Contains(rule.FieldId)
            && (rule.OnlyIf is null || !view.HiddenFieldIds.Contains(rule.OnlyIf.RefFieldId)))
        {
            var values = RecordValueProcessor.Parse(seen.Record.ValuesJson);
            var fields = target.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id);
            if (fields.TryGetValue(rule.FieldId, out var dateField) && DateOf(values.GetValueOrDefault(dateField.Key)) is { } date
                && await OnlyIfHoldsAsync(rule.OnlyIf, fields, values, ct))
            {
                var left = date.DayNumber - time.Today.DayNumber;
                if (left < 0) state = Expired;
                else if (rule.SoonDays is { } soon && !view.HiddenFieldIds.Contains(soon.RefFieldId)
                         && await NumberViaAsync(fields, values, soon.RefFieldId, soon.FieldId, ct) is { } days && left <= days)
                    state = Soon;
            }
        }
        return _states[record.Id] = state;
    }

    /// <summary>成立前提：參照的記錄讀得到、欄位看得到、值相等才成立（看不到一律不成立，不標）。</summary>
    private async Task<bool> OnlyIfHoldsAsync(LedgerOnlyIf? onlyIf, Dictionary<long, Field> fields, Dictionary<string, JsonElement?> values, CancellationToken ct)
    {
        if (onlyIf is null) return true;
        return await ReferencedValueAsync(fields, values, onlyIf.RefFieldId, onlyIf.FieldId, ct) is { } v && v.GetRawText() == onlyIf.EqualsValue.GetRawText();
    }

    private async Task<decimal?> NumberViaAsync(Dictionary<long, Field> fields, Dictionary<string, JsonElement?> values, long refFieldId, long fieldId, CancellationToken ct) =>
        await ReferencedValueAsync(fields, values, refFieldId, fieldId, ct) is { ValueKind: JsonValueKind.Number } n && n.TryGetDecimal(out var d) ? d : null;

    private async Task<JsonElement?> ReferencedValueAsync(Dictionary<long, Field> fields, Dictionary<string, JsonElement?> values, long refFieldId, long fieldId, CancellationToken ct)
    {
        if (!fields.TryGetValue(refFieldId, out var refField) || RefId(values, refField.Key) is not { } id
            || await records.GetAsync(id, ct) is not { } next
            || await modules.GetByIdAsync(next.ModuleId, includeChildren: true, ct) is not { } nextModule
            || await SeenAsync(nextModule, next, ct) is not { } seen || seen.View.HiddenFieldIds.Contains(fieldId)
            || nextModule.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == fieldId) is not { } field) return null;
        return RecordValueProcessor.Parse(seen.Record.ValuesJson).GetValueOrDefault(field.Key);
    }

    /// <summary>
    /// 讀者看得到這筆時回模組層級權限與範圍判斷那一次查詢讀到的記錄（#539）；標示只依回傳的記錄判斷，
    /// 傳入的那筆（可能是不帶範圍讀到的）只用來定位。看不到回 null。
    /// </summary>
    private async Task<(EffectivePermissions View, Record Record)?> SeenAsync(Module module, Record record, CancellationToken ct)
    {
        if (!_views.TryGetValue(module.Id, out var view)) _views[module.Id] = view = await disclosure.ModuleViewAsync(module, ct);
        return view is not null && !record.DeleteFlag && await records.ReadInScopeAsync(view, record, ct) is { } seen ? (view, seen) : null;
    }

    private static long? RefId(IReadOnlyDictionary<string, JsonElement?> values, string key) =>
        values.GetValueOrDefault(key) is { ValueKind: JsonValueKind.Number or JsonValueKind.String } v
        && long.TryParse(ReferenceHandler.KeyOf(v), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    private static DateOnly? DateOf(JsonElement? v) =>
        v is { ValueKind: JsonValueKind.String } s && DateOnly.TryParse(s.GetString()?[..Math.Min(10, s.GetString()!.Length)], CultureInfo.InvariantCulture, out var d) ? d : null;
}
