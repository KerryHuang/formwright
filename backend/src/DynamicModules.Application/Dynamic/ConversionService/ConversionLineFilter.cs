using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes.Handlers;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.ConversionService;

/// <summary>
/// 明細條件 <c>lines.where</c> 的單列判斷（pb1 D-09～D-11）。有 via 時用系統讀取 via 指向的記錄（不經權限 guard，同 refGuard），
/// 讀者對它沒有 Read 也照樣過濾；過濾只會讓可轉的列變少，不放寬權限。轉換對讀者回應的三處（記錄頁、inputs、執行）
/// 另外先經 <see cref="ReaderAccessAsync"/>／<see cref="ReaderMatchesAsync"/> 確認讀者看得到條件依賴的欄位與記錄（#525）。
/// 判斷不到一律不符合（D-10）：via 或條件欄位不存在、停用、型別不對，via 空白、指向的記錄已刪除，條件欄位沒有值、不在選項裡。
/// 每個請求一份（scoped），同一請求多列指向同一筆記錄時只讀一次。
/// </summary>
public class ConversionLineFilter(IRecordRepository records, IModuleRepository modules, IDynamicAccessGuard guard)
{
    private readonly Dictionary<(string Module, long Id), IReadOnlyDictionary<string, JsonElement?>?> _targets = new();
    private readonly Dictionary<(long Module, long Id), bool> _visible = new();

    /// <summary>讀者對轉換明細條件的視角（#525）：每個 via 欄位指向的模組與讀者對它的資料範圍。</summary>
    public sealed record ReaderView(IReadOnlyDictionary<long, (long ModuleId, RecordScope Scope)> Via);

    /// <summary>
    /// 轉換明細條件（where、anyOf）依賴的欄位讀者是不是都看得到（#525，同分組欄位 K-01 的語意）：明細自己的條件欄位、via 欄位，
    /// via 指向的模組要有讀取權而且看得到條件欄位。任一看不到回 null（記錄頁說明原因、inputs 不評估、轉換 403），
    /// 否則依條件篩列會讓「哪幾列出現、能不能轉」透露隱藏的值。欄位不存在或停用同樣回 null（fail closed；定義重驗會先擋）。
    /// 沒有條件時回空視角。D-11 的系統讀取只剩事件與其他不對讀者回應的用途。
    /// </summary>
    public async Task<ReaderView?> ReaderAccessAsync(
        ConversionLines lines, Module sourceLineModule, EffectivePermissions linePerms, CancellationToken ct)
    {
        var via = new Dictionary<long, (long, RecordScope)>();
        foreach (var where in (lines.Where is { } w ? [w] : Array.Empty<ConversionLineWhere>()).Concat(lines.AnyOf ?? []))
        {
            if (where.ViaFieldId is not { } viaId)
            {
                if (ActiveField(sourceLineModule, where.FieldId) is not { } own || !linePerms.CanSee(own)) return null;
                continue;
            }
            if (ActiveField(sourceLineModule, viaId) is not { Type: FieldType.Reference, Config.RefTarget: { Kind: ReferenceTarget.ModuleKind } target } viaField
                || !linePerms.CanSee(viaField)) return null;
            var owner = await modules.GetByKeyAsync(target.Key, includeChildren: true, ct);
            if (!owner.IsReadable()
                || (await guard.AuthorizeAsync(owner, PermissionAction.Read, ct)).Permissions is not { } ownerPerms
                || ActiveField(owner, where.FieldId) is not { } field || !ownerPerms.CanSee(field)) return null;
            via[viaId] = (owner.Id, ownerPerms.Records);
        }
        return new ReaderView(via);
    }

    /// <summary>
    /// 依讀者視角判斷一列（#525）：via 指向的記錄不在讀者的資料範圍時回 null（呼叫端當看不到：不列、不評估、轉換 403），
    /// 不論那筆記錄的值符不符合；via 空白照 onEmpty 判斷（讀者看得到 via 欄位）。其餘同 <see cref="LineMatchesAsync"/>。
    /// </summary>
    public async Task<bool?> ReaderMatchesAsync(
        ConversionLines lines, Module sourceLineModule, ReaderView view, IReadOnlyDictionary<string, JsonElement?> lineValues, CancellationToken ct)
    {
        foreach (var (viaId, (moduleId, scope)) in view.Via)
        {
            if (scope.IsAll || ActiveField(sourceLineModule, viaId) is not { } via || RefId(lineValues, via.Key) is not { } id) continue;
            if (!_visible.TryGetValue((moduleId, id), out var visible))
                _visible[(moduleId, id)] = visible = (await records.ListVisibleIdsAsync(moduleId, [id], scope, ct, includeDeleted: true)).Contains(id);
            if (!visible) return null;
        }
        return await LineMatchesAsync(lines, sourceLineModule, lineValues, ct);
    }

    /// <param name="sourceLineModule">來源明細模組（要已載入區塊與欄位）。</param>
    public async Task<bool> MatchesAsync(
        ConversionLineWhere where, Module sourceLineModule, IReadOnlyDictionary<string, JsonElement?> lineValues, CancellationToken ct) =>
        await EvaluateAsync(where, sourceLineModule, lineValues, ct) ?? where.OnEmpty == ConversionLineWhere.OnEmptyMatch;

    /// <summary>
    /// 轉換明細的條件（s3c K-11）：where（有的話）要成立，anyOf（有的話）至少一條成立；每條判斷不到時依自己的 onEmpty
    /// （match 當符合，省略或 skip 當不符合）。anyOf 是空陣列時沒有一條成立＝不符合（fail closed；存檔與套件驗證都擋空陣列）。
    /// </summary>
    public async Task<bool> LineMatchesAsync(
        ConversionLines lines, Module sourceLineModule, IReadOnlyDictionary<string, JsonElement?> lineValues, CancellationToken ct)
    {
        if (lines.Where is { } where && !await MatchesAsync(where, sourceLineModule, lineValues, ct)) return false;
        if (lines.AnyOf is not { } anyOf) return true;
        foreach (var w in anyOf)
            if (await MatchesAsync(w, sourceLineModule, lineValues, ct)) return true;
        return false;
    }

    /// <summary>
    /// 三態判斷（事件的 eachWhere 用，s2e §4.10）：true 符合、false 有值但不在選項裡、null 判斷不到（via 空白、指向的記錄已刪除、
    /// 條件欄位沒有值，或 via、條件欄位失效）。<see cref="MatchesAsync"/> 把 null 當不符合（D-10）。
    /// </summary>
    public async Task<bool?> EvaluateAsync(
        ConversionLineWhere where, Module sourceLineModule, IReadOnlyDictionary<string, JsonElement?> lineValues, CancellationToken ct)
    {
        var values = lineValues;
        if (where.ViaFieldId is { } viaId)
        {
            var via = ActiveField(sourceLineModule, viaId);
            if (via is not { Type: FieldType.Reference, Config.RefTarget: { Kind: ReferenceTarget.ModuleKind } target }
                || RefId(lineValues, via.Key) is not { } id) return null;
            if (await TargetValuesAsync(target.Key, id, ct) is not { } targetValues) return null;
            values = targetValues;
        }
        // 條件欄位所屬模組（明細本身或 via 目標）的欄位狀態由定義重驗負責（ConversionValidator）；這裡只看值
        if (where.Is is { } expected)   // 布林條件（s2g5）：沒有值視同 false
            return (values.GetValueOrDefault($"f_{where.FieldId}") is { ValueKind: JsonValueKind.True }) == expected;
        if (!values.TryGetValue($"f_{where.FieldId}", out var v) || v is not { ValueKind: JsonValueKind.String } option || string.IsNullOrEmpty(option.GetString()))
            return null;
        return where.OptionIds.Any(o => option.GetString() == $"opt_{o}");
    }

    /// <summary>via 指向的記錄（未刪除、屬於目標模組）的值；找不到時 null。</summary>
    private async Task<IReadOnlyDictionary<string, JsonElement?>?> TargetValuesAsync(string moduleKey, long id, CancellationToken ct)
    {
        if (_targets.TryGetValue((moduleKey, id), out var cached)) return cached;
        IReadOnlyDictionary<string, JsonElement?>? result = null;
        if (await modules.GetByKeyAsync(moduleKey, includeChildren: false, ct) is { } module
            && (await records.ListByIdsAsync(module.Id, [id], ct)) is [var row])
            result = RecordValueProcessor.Parse(row.ValuesJson);
        _targets[(moduleKey, id)] = result;
        return result;
    }

    /// <summary>參照欄位的值轉成記錄 Id；空白或不是數字回 null。</summary>
    private static long? RefId(IReadOnlyDictionary<string, JsonElement?> values, string key) =>
        values.TryGetValue(key, out var raw) && raw is { ValueKind: not JsonValueKind.Null } value
        && ReferenceHandler.KeyOf(value) is { } text && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    private static Field? ActiveField(Module module, long id) =>
        module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == id && f.Status == FieldStatus.Active);
}
