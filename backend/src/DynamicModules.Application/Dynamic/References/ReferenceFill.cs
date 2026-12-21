using System.Text.Json;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes.Handlers;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.References;

/// <summary>
/// 選參照後帶值（Config.Fill）。在 RecordValueProcessor.Process 之前呼叫：依參照欄位的變動，把目標記錄的欄位值寫進 input，
/// 並回傳這些「由系統填入」的欄位鍵。語意是快照：只在參照被設定或改成另一筆的那一刻複製，之後目標怎麼變都不影響本筆。
/// 複製時用使用者對目標模組的有效權限，看不到的來源欄位當成空值（lock）或略過（default）。
/// </summary>
public class ReferenceFill(IModuleRepository modules, IRecordRepository records, IDynamicAccessGuard guard, ScaleFromResolver scales)
{
    /// <param name="input">呼叫端持有的可變副本；lock 欄位的使用者輸入一律移除，換成帶入的值。</param>
    /// <param name="userCanWrite">使用者自己能不能寫該欄位；參照欄位本身寫不進去（唯讀、唯讀狀態）時不帶值，但 lock 欄位的輸入仍然移除。</param>
    /// <param name="validRefKeys">ReferenceValidator 的結果：有變動且使用者可讀的參照鍵。</param>
    /// <param name="onlyFieldIds">只處理這些參照欄位（預設鏈帶出參照後，接著只跑那幾個欄位的 fill）；null 是全部。</param>
    /// <param name="parentValues">明細列的表頭值，給換算（convert）的 $parent 因數用；表頭模組或不需要時 null。</param>
    public async Task<IReadOnlySet<string>> ApplyAsync(
        Module module, Dictionary<string, JsonElement?> input, IReadOnlyDictionary<string, JsonElement?>? previous,
        IReadOnlyDictionary<long, IReadOnlySet<string>> validRefKeys, Func<Field, bool> userCanWrite, CancellationToken ct,
        IReadOnlySet<string>? manual = null, IReadOnlySet<long>? onlyFieldIds = null, IReadOnlyDictionary<string, JsonElement?>? parentValues = null)
    {
        var systemKeys = new HashSet<string>();
        var fields = module.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active).ToList();
        foreach (var reference in fields.Where(f => f is { Type: FieldType.Reference, Config: { Fill: not null, RefTarget.Kind: ReferenceTarget.ModuleKind } }
                     && (onlyFieldIds is null || onlyFieldIds.Contains(f.Id))))
        {
            var fill = reference.Config.Fill!;
            var maps = fill.Map
                .Select(m => (To: fields.FirstOrDefault(f => f.Id == m.To), m.From, m.Convert))
                .Where(x => x.To is not null).ToList();
            var isLock = fill.Mode == FillConfig.Lock;

            IReadOnlyDictionary<string, JsonElement?>? sourceValues = null;
            Module? sourceModule = null;
            EffectivePermissions? sourcePerms = null;
            var changed = false;
            var cleared = false;
            var refWritable = userCanWrite(reference);

            if (refWritable && validRefKeys.TryGetValue(reference.Id, out var valid)
                && input.TryGetValue(reference.Key, out var raw) && raw is { } rawValue && ReferenceHandler.KeyOf(rawValue) is { } rawKey
                && long.TryParse(rawKey, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var sourceId)
                && valid.Contains(sourceId.ToString()) // "0042" 存成 42，鍵也要用整數的正規形式比對（第三輪 2）
                && sourceId != IdOf(previous, reference.Key)) // 正規化後還是同一筆（42 改送 "0042"）＝參照沒變，保留原快照（#538 修正第二輪）
            {
                sourceModule = await modules.GetByKeyAsync(reference.Config.RefTarget!.Key, includeChildren: true, ct);
                if (sourceModule is { Status: ModuleStatus.Active })
                {
                    var access = await guard.AuthorizeAsync(sourceModule, PermissionAction.Read, ct);
                    sourcePerms = access.Permissions;
                    // 範圍判斷與取值同一次查詢（#538）：驗證參照之後記錄才被改到範圍外時不帶值，不複製範圍外的值
                    var record = sourcePerms is null ? null
                        : (await records.ListInScopeAsync(sourceModule.Id, [sourceId], sourcePerms.Records, ct)).FirstOrDefault(r => !r.DeleteFlag);
                    if (record is not null)
                    {
                        sourceValues = RecordValueProcessor.Parse(record.ValuesJson);
                        changed = true;
                    }
                }
                // 參照已換成另一筆、帶範圍重讀卻沒讀到（驗證後被移出範圍、刪除或模組不可讀）：不帶值，
                // lock 欄位和清空參照一樣寫成空值，不留舊參照的快照；必填驗證照常生效（#538 修正第一輪）
                if (!changed) cleared = true;
            }
            else if (refWritable && input.TryGetValue(reference.Key, out var after) && IsEmpty(after)
                     && previous is not null && previous.TryGetValue(reference.Key, out var before) && !IsEmpty(before))
                cleared = true;

            foreach (var (to, fromId, convert) in maps)
            {
                var toKey = to!.Key;
                if (changed)
                {
                    var from = sourceModule!.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == fromId && f.Status == FieldStatus.Active);
                    JsonElement? value = from is not null && sourcePerms!.CanSee(from) && sourceValues!.TryGetValue(from.Key, out var v) && !IsEmpty(v)
                        ? v : null;
                    if (convert is not null && value is { } source) value = await ConvertAsync(module, input, previous, parentValues, to, convert, source, ct);
                    if (isLock)
                    {
                        input[toKey] = value;
                        systemKeys.Add(toKey);
                    }
                    else if (value is not null)
                    {
                        input.TryGetValue(toKey, out var typed);
                        JsonElement? old = null;
                        var untouched = manual?.Contains(toKey) != true && (IsEmpty(typed) || (previous is not null && previous.TryGetValue(toKey, out old) && Same(typed, old)));
                        if (!untouched) continue;
                        input[toKey] = value;
                        systemKeys.Add(toKey);
                    }
                }
                else if (cleared && isLock)
                {
                    input[toKey] = null;
                    systemKeys.Add(toKey);
                }
                else if (isLock)
                    input.Remove(toKey); // 參照沒變：lock 欄位維持原值，使用者送的值不採用
            }
        }
        return systemKeys;
    }

    /// <summary>
    /// 帶值換算（tx1a §8.5）：來源值 × 乘數 ÷ 除數，依目的欄位位數四捨五入；位數取欄位的位數來源（有的話）否則欄位位數。
    /// 來源不是數字、任一因數空白、不是數字或為 0 時回 null（不帶值）。
    /// </summary>
    private async Task<JsonElement?> ConvertAsync(
        Module module, IReadOnlyDictionary<string, JsonElement?> input, IReadOnlyDictionary<string, JsonElement?>? previous,
        IReadOnlyDictionary<string, JsonElement?>? parentValues, Field to, FillConvert convert, JsonElement source, CancellationToken ct)
    {
        if (source.ValueKind != JsonValueKind.Number || !source.TryGetDecimal(out var value)) return null;
        var own = previous is null ? new Dictionary<string, JsonElement?>() : new Dictionary<string, JsonElement?>(previous);
        foreach (var (key, v) in input) own[key] = v;
        decimal? Factor(FillFactor? factor)
        {
            if (factor is null) return 1m;
            var values = factor.Parent ? parentValues : own;
            return values?.GetValueOrDefault($"f_{factor.FieldId}") is { ValueKind: JsonValueKind.Number } n && n.TryGetDecimal(out var d) && d != 0 ? d : null;
        }
        if (Factor(convert.Multiply) is not { } multiply || Factor(convert.Divide) is not { } divide) return null;
        decimal result;
        try { result = value * multiply / divide; }
        catch (OverflowException) { return null; }
        var scale = (await scales.ResolveAsync(module, to, own, parentValues, ct))?.Scale ?? (to.Type == FieldType.Integer ? 0 : to.Config.Scale ?? 2);
        return ScaleFromResolver.Round(JsonSerializer.SerializeToElement(result), scale);
    }

    /// <summary>既有值裡參照欄位的記錄 Id（正規化成整數）；沒有既有值、空值或不是整數鍵時 null。</summary>
    private static long? IdOf(IReadOnlyDictionary<string, JsonElement?>? values, string key) =>
        values is not null && values.TryGetValue(key, out var v) && v is { } value && ReferenceHandler.KeyOf(value) is { } k
        && long.TryParse(k, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) ? id : null;

    private static bool IsEmpty(JsonElement? v) => v is null || v.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
        || (v.Value.ValueKind == JsonValueKind.String && string.IsNullOrEmpty(v.Value.GetString()));

    /// <summary>以值比較（已存的 JSON 會跳脫非 ASCII 字元，不能比原文）。</summary>
    private static bool Same(JsonElement? a, JsonElement? b)
    {
        if (a is not { } x || b is not { } y || x.ValueKind != y.ValueKind) return false;
        return x.ValueKind switch
        {
            JsonValueKind.String => x.GetString() == y.GetString(),
            JsonValueKind.Number => x.GetDecimal() == y.GetDecimal(),
            JsonValueKind.True or JsonValueKind.False => true,
            _ => x.GetRawText() == y.GetRawText()
        };
    }
}
