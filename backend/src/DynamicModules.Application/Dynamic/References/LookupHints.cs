using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Lookups;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.References;

/// <summary>
/// 一則欄位提示（tx1a §5.4 第 5 點、§11.2）：Kind 是 <see cref="LookupHints.AsOf"/>（查到的那一列的日期）、
/// <see cref="LookupHints.Stale"/>（查到的日期早於單據日期超過政策天數）或 <see cref="LookupHints.Deviation"/>（目前值和查表值相差超過政策 %）。
/// Params 只放數字與日期，畫面依語系組字。
/// </summary>
public sealed record RecordHint(string Field, string Kind, IReadOnlyDictionary<string, object> Params);

/// <summary>
/// 查表預設的提示：讀時以記錄目前的值重新查一次表（同預設鏈的查表項，照它的 asSystem 與讀者的權限），只提示、不擋存檔。
/// 只看表頭（本模組）欄位；欄位本身、查表條件的來源欄位或日期欄位讀者看不到時不提示（不從提示反推看不到的值）。
/// 提示會說出來源表的日期與查到的值，所以來源表的比對、日期與取值欄位、查到的那一列也都要讀者看得到；以系統身分查的一樣，取值本身不受影響：
/// 系統查表只用來定位來源列，讀者以自己的範圍重讀同一列、版本相同才提示，不一致就不提示，也不改挑另一筆。
/// 基準比較（相等取基準值、不相等才查表）用到的本列欄位、參照與目標欄位同樣都要看得到：出不出提示、提示哪個值，都會透露比較的結果。
/// 門檻是模組層政策 lookup.deviationWarnPercent、lookup.staleWarnDays（0＝不提示）。
/// 取記錄本身的查表（value "$id"，s4p2 C-01 擴充）不提示：值是記錄 Id，不能算偏離；查到的日期是版本的生效日，早於單據日期是常態、不算過期。
/// </summary>
public class LookupHints(LookupReader lookups, IPolicyReader policies, IRecordGate gate)
{
    public const string AsOf = "asOf", Stale = "stale", Deviation = "deviation";

    public async Task<IReadOnlyList<RecordHint>?> ForAsync(
        Module module, IReadOnlyDictionary<string, JsonElement?> values, EffectivePermissions reader, CancellationToken ct)
    {
        var fields = module.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active).ToList();
        var hints = new List<RecordHint>();
        int? percent = null, days = null;
        foreach (var field in fields)
        {
            if (field.Config.DefaultChain?.FirstOrDefault(l => l.Lookup is not null)?.Lookup is not { } lookup || lookup.ValueIsSelf || !reader.CanSee(field)) continue;
            if (!SourcesVisible(lookup, fields, reader) || !await ReferencesInScopeAsync(lookup, fields, values, ct)) continue;
            if (!await SourceTableVisibleAsync(lookup, ct)) continue;
            if (await lookups.HitAsync(module, field, lookup, values, null, null, ct) is not { Value: { ValueKind: JsonValueKind.Number } found } hit)
                continue;
            // 照讀者權限查的，查到的那一列已經套過範圍，值也取自那次查詢
            if (lookup.AsSystem && hit.Row is { } row && !row.Matches(await gate.FindAnyAsync(row.RecordId, ct))) continue;
            if (hit.Baseline is { } compared && !await BaselineVisibleAsync(lookup.Baseline!, compared, fields, ct)) continue;
            if (hit.Date is { } on)
            {
                hints.Add(new RecordHint(field.Key, AsOf, new Dictionary<string, object> { ["date"] = Text(on) }));
                var docDate = DateOf(values.GetValueOrDefault(LookupReader.KeyOfField(lookup.Date!.OnOrBeforeFieldId)));
                days ??= await policies.IntAsync(PolicyCatalog.LookupStaleWarnDays, module.Id, ct);
                if (docDate is { } doc && days > 0 && doc.DayNumber - on.DayNumber > days)
                    hints.Add(new RecordHint(field.Key, Stale, new Dictionary<string, object> { ["date"] = Text(on), ["days"] = doc.DayNumber - on.DayNumber }));
            }
            if (values.GetValueOrDefault(field.Key) is { ValueKind: JsonValueKind.Number } current && found.GetDecimal() is var expected && expected != 0)
            {
                percent ??= await policies.IntAsync(PolicyCatalog.LookupDeviationWarnPercent, module.Id, ct);
                var off = Math.Abs(current.GetDecimal() - expected) / Math.Abs(expected) * 100m;
                if (percent > 0 && off > percent)
                    hints.Add(new RecordHint(field.Key, Deviation, new Dictionary<string, object> { ["expected"] = expected, ["percent"] = Math.Round(off, 2) }));
            }
        }
        return hints.Count == 0 ? null : hints;
    }

    /// <summary>來源表讀得到，而且比對、日期與取值欄位都看得到：依隱藏欄位挑出的那一列，它的日期與值會透露隱藏的值。</summary>
    private async Task<bool> SourceTableVisibleAsync(LookupConfig lookup, CancellationToken ct)
    {
        if (await lookups.ModuleAsync(lookup.ModuleId, ct) is not { } source || !source.IsReadable()
            || await lookups.ReadAccessAsync(source, ct) is not { Perms: var perms }) return false;
        var fields = source.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active).ToDictionary(f => f.Id);
        var used = lookup.Match.Select(m => m.FieldId).Append(lookup.ValueFieldId!.Value);
        if (lookup.Date is { } date) used = used.Append(date.FieldId);
        return used.All(id => fields.TryGetValue(id, out var f) && perms.CanSee(f));
    }

    /// <summary>基準比較讀到的那一筆與它的比較欄位，讀者以參照的判準讀得到，而且和比較時是同一個版本。</summary>
    private async Task<bool> BaselineVisibleAsync(LookupBaseline baseline, LookupSource compared, List<Field> fields, CancellationToken ct) =>
        fields.FirstOrDefault(f => f.Id == baseline.RefFieldId) is { } reference
        && await gate.FindReferencedAsync(reference, compared.RecordId, ct) is { } seen && compared.Matches(seen)
        && seen.View.Module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == baseline.FieldId) is { } field && seen.CanSee(field);

    /// <summary>查表條件、日期與基準比較的本模組來源欄位，讀者都要看得到；有表頭來源（明細列）時不提示。</summary>
    private static bool SourcesVisible(LookupConfig lookup, List<Field> fields, EffectivePermissions reader)
    {
        if (lookup.Date is { Parent: true } || lookup.Match.Any(m => m.EqParent)) return false;
        var ids = lookup.Match.Where(m => m.EqFieldId is not null).Select(m => m.EqFieldId!.Value);
        if (lookup.Date is { } d) ids = ids.Append(d.OnOrBeforeFieldId);
        if (lookup.Baseline is { Value: not null } b) ids = ids.Concat(new[] { b.OnFieldId, b.RefFieldId ?? b.FieldId }.OfType<long>());
        return ids.All(id => fields.FirstOrDefault(f => f.Id == id) is { } f && reader.CanSee(f));
    }

    /// <summary>
    /// 查表條件來源是參照欄位時，參照到的記錄要在讀者的讀取範圍內（同 d7961308 查不到訊息的做法）；
    /// 看不到那筆就不提示，免得從提示反推範圍外記錄的查表值與日期。空值不算看不到。
    /// </summary>
    private async Task<bool> ReferencesInScopeAsync(LookupConfig lookup, List<Field> fields, IReadOnlyDictionary<string, JsonElement?> values, CancellationToken ct)
    {
        foreach (var id in lookup.Match.Where(m => m.EqFieldId is not null).Select(m => m.EqFieldId!.Value))
        {
            if (fields.FirstOrDefault(f => f.Id == id) is not { Type: FieldType.Reference } source) continue;
            if (LookupMatch.KeyOf(values.GetValueOrDefault(source.Key)) is not { } key) continue;
            if (!long.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var refId)) return false;
            if (await gate.FindReferencedAsync(source, refId, ct) is null) return false;
        }
        return true;
    }

    private static string Text(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static DateOnly? DateOf(JsonElement? v) =>
        LookupMatch.KeyOf(v) is { } text && DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date : null;
}
