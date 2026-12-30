using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Visibility;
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
/// 每個請求一份（scoped），同一請求多列指向同一筆記錄時只讀一次，同一位讀者對同一個 via 模組只授權一次（vg1 設計 §10）；
/// 同一個 scope 換到下一個請求（日誌的 Generation 變了）全部重來；請求途中寫入記錄或回滾（DataVersion 變了）只重讀記錄的值，授權沿用。
/// </summary>
public class ConversionLineFilter(IRecordRepository records, IModuleRepository modules, IDynamicAccessGuard guard, ReaderContext reader,
    ICurrentUser user, ISystemIdentity system, IWriteJournal journal)
{
    private int _generation = -1;
    private int _dataVersion = -1;
    private readonly Dictionary<(string? User, bool System, string Module), (Module Owner, EffectivePermissions Permissions)?> _owners = new();
    private readonly Dictionary<(string Module, long Id), IReadOnlyDictionary<string, JsonElement?>?> _targets = new();
    private readonly Dictionary<(long Module, long Id, RecordScope Scope), (bool InScope, IReadOnlyDictionary<string, JsonElement?>? Values)> _readerTargets = new();

    /// <summary>via 指向的記錄值；null 是判斷不到（找不到、已刪除）。</summary>
    private delegate Task<IReadOnlyDictionary<string, JsonElement?>?> TargetLoader(Field via, long id);

    /// <summary>讀者對轉換明細條件的視角（#525）：每個 via 欄位指向的模組與讀者對它的資料範圍。</summary>
    public sealed record ReaderView(IReadOnlyDictionary<long, (long ModuleId, RecordScope Scope)> Via)
    {
        public static readonly ReaderView NoCondition = new(new Dictionary<long, (long, RecordScope)>());
    }

    /// <summary>
    /// 轉換明細條件（where、anyOf）依賴的欄位讀者是不是都看得到（#525，同分組欄位 K-01 的語意）：明細自己的條件欄位、via 欄位，
    /// via 指向的模組要有讀取權而且看得到條件欄位。任一看不到回 null（記錄頁說明原因、inputs 不評估、轉換 403），
    /// 否則依條件篩列會讓「哪幾列出現、能不能轉」透露隱藏的值。欄位不存在或停用同樣回 null（fail closed；定義重驗會先擋）。
    /// 沒有條件時回空視角。D-11 的系統讀取只剩事件與其他不對讀者回應的用途。
    /// </summary>
    public Task<ReaderView?> ReaderAccessAsync(
        ConversionLines lines, Module sourceLineModule, EffectivePermissions linePerms, CancellationToken ct) =>
        ReaderAccessAsync([.. lines.Where is { } w ? [w] : Array.Empty<ConversionLineWhere>(), .. lines.AnyOf ?? []], sourceLineModule, linePerms.CanSee, ct);

    /// <summary>同上，直接給條件（手選來源明細，vg1 設計 §7.3）；<paramref name="canSee"/> 是讀者看不看得到明細模組的欄位。</summary>
    public async Task<ReaderView?> ReaderAccessAsync(
        IReadOnlyList<ConversionLineWhere> conditions, Module sourceLineModule, Func<Field, bool> canSee, CancellationToken ct)
    {
        var via = new Dictionary<long, (long, RecordScope)>();
        foreach (var where in conditions)
        {
            if (where.ViaFieldId is not { } viaId)
            {
                if (ActiveField(sourceLineModule, where.FieldId) is not { } own || !canSee(own)) return null;
                // 數字條件的比較對象同樣要看得到（ac2r R-01），否則「哪幾列出現」透露隱藏的值
                if (where.CompareFieldId is { } ownCompare && (ActiveField(sourceLineModule, ownCompare) is not { } against || !canSee(against))) return null;
                continue;
            }
            if (ActiveField(sourceLineModule, viaId) is not { Type: FieldType.Reference, Config.RefTarget: { Kind: ReferenceTarget.ModuleKind } target } viaField
                || !canSee(viaField)) return null;
            if (await OwnerAsync(target.Key, ct) is not var (owner, ownerPerms)
                || ActiveField(owner, where.FieldId) is not { } field || !ownerPerms.CanSee(field)) return null;
            if (where.CompareFieldId is { } compare && (ActiveField(owner, compare) is not { } compared || !ownerPerms.CanSee(compared))) return null;
            via[viaId] = (owner.Id, ownerPerms.Records);
        }
        return new ReaderView(via);
    }

    /// <summary>
    /// via 指向的模組與目前讀者對它的讀取權；讀不到回 null。結果依「使用者、是不是系統身分」分開記，不跨讀者也不跨系統身分沿用。
    /// </summary>
    private async Task<(Module Owner, EffectivePermissions Permissions)?> OwnerAsync(string moduleKey, CancellationToken ct)
    {
        Sync();
        var key = (user.UserId, system.Active, moduleKey);
        if (_owners.TryGetValue(key, out var cached)) return cached;
        var owner = await modules.GetByKeyAsync(moduleKey, includeChildren: true, ct);
        (Module, EffectivePermissions)? result = owner.IsReadable()
            && (await guard.AuthorizeAsync(owner, PermissionAction.Read, ct)).Permissions is { } permissions ? (owner, permissions) : null;
        _owners[key] = result;
        return result;
    }

    private void Sync()
    {
        if (_generation != journal.Generation)
        {
            _owners.Clear();
            _generation = journal.Generation;
        }
        if (_dataVersion == journal.DataVersion) return;
        _targets.Clear();
        _readerTargets.Clear();
        _dataVersion = journal.DataVersion;
    }

    /// <summary>
    /// 要逐列判斷很多列之前先呼叫：把各列 via 指向的記錄以讀者的範圍一次讀進來，之後逐列的 <see cref="ViaInScopeAsync"/>、
    /// <c>ReaderMatchesAsync</c> 不再各查一次。結果和逐列查相同。
    /// </summary>
    public async Task PreloadAsync(
        Module sourceLineModule, ReaderView view, IEnumerable<IReadOnlyDictionary<string, JsonElement?>> lines, CancellationToken ct)
    {
        if (view.Via.Count == 0) return;
        Sync();
        var rows = lines as IReadOnlyCollection<IReadOnlyDictionary<string, JsonElement?>> ?? lines.ToList();
        foreach (var (viaId, (moduleId, scope)) in view.Via)
        {
            if (ActiveField(sourceLineModule, viaId) is not { } via) continue;
            var ids = rows.Select(r => RefId(r, via.Key)).OfType<long>().Distinct().Where(id => !_readerTargets.ContainsKey((moduleId, id, scope))).ToList();
            if (ids.Count == 0) continue;
            var found = (await records.ListInScopeAsync(moduleId, ids, scope, ct)).ToDictionary(r => r.Id);
            foreach (var id in ids) _readerTargets[(moduleId, id, scope)] = ReaderTarget(found.GetValueOrDefault(id));
        }
    }

    /// <summary>
    /// 系統讀取版的 <see cref="PreloadAsync"/>（事件的 eachWhere，#589）：各列 via 指向的記錄一次讀進來，之後逐列
    /// <see cref="EvaluateAsync(ConversionLineWhere, Module, IReadOnlyDictionary{string, JsonElement?}, CancellationToken)"/> 不再各查一次。結果和逐列查相同。
    /// </summary>
    public async Task PreloadSystemAsync(IReadOnlyList<ConversionLineWhere> conditions, Module sourceLineModule,
        IReadOnlyList<IReadOnlyDictionary<string, JsonElement?>> lines, CancellationToken ct)
    {
        Sync();
        foreach (var viaId in conditions.Select(c => c.ViaFieldId).OfType<long>().Distinct())
        {
            if (ActiveField(sourceLineModule, viaId) is not { Type: FieldType.Reference, Config.RefTarget: { Kind: ReferenceTarget.ModuleKind } target } via) continue;
            var ids = lines.Select(r => RefId(r, via.Key)).OfType<long>().Distinct().Where(id => !_targets.ContainsKey((target.Key, id))).ToList();
            if (ids.Count == 0 || await modules.GetByKeyAsync(target.Key, includeChildren: false, ct) is not { } module) continue;
            var found = (await records.ListByIdsAsync(module.Id, ids, ct)).ToDictionary(r => r.Id);
            foreach (var id in ids)
                _targets[(target.Key, id)] = found.TryGetValue(id, out var row) ? RecordValueProcessor.Parse(row.ValuesJson) : null;
        }
    }

    private static (bool InScope, IReadOnlyDictionary<string, JsonElement?>? Values) ReaderTarget(Record? row) =>
        row is null ? (false, null) : (true, row.DeleteFlag ? null : RecordValueProcessor.Parse(row.ValuesJson));

    /// <summary>
    /// 同 <see cref="ReaderAccessAsync(IReadOnlyList{ConversionLineWhere}, Module, Func{Field, bool}, CancellationToken)"/>，但讀者是原操作者
    /// （寫入階段、事件途中可能正以系統身分執行，vg1 設計 §7.4、§7.5）；身分不明回 null。
    /// </summary>
    public Task<ReaderView?> OperatorAccessAsync(
        IReadOnlyList<ConversionLineWhere> conditions, Module sourceLineModule, Func<Field, bool> canSee, bool forMessage, CancellationToken ct) =>
        reader.ReadAsync(forMessage, () => ReaderAccessAsync(conditions, sourceLineModule, canSee, ct));

    /// <summary>這一列每個有值的 via 指向的記錄都在讀者的資料範圍內；不看條件成不成立，也不論那筆記錄是否已刪除。</summary>
    public async Task<bool> ViaInScopeAsync(
        Module sourceLineModule, ReaderView view, IReadOnlyDictionary<string, JsonElement?> lineValues, CancellationToken ct)
    {
        foreach (var (viaId, (moduleId, scope)) in view.Via)
        {
            if (ActiveField(sourceLineModule, viaId) is not { } via || RefId(lineValues, via.Key) is not { } id) continue;
            if (!(await ReaderTargetAsync(moduleId, id, scope, ct)).InScope) return false;
        }
        return true;
    }

    /// <summary>
    /// 依讀者視角判斷一列（#525）：先檢查這一列每個 via 指向的記錄（不論短路，全部條件都查），任一不在讀者的資料範圍時回 null
    /// （呼叫端當看不到：不列、不評估、轉換 403），不論那筆記錄的值符不符合，也不論 onEmpty。範圍判斷與取值是同一次查詢
    /// （<see cref="IRecordRepository.ListInScopeAsync"/>），條件只用那次查到的值判斷，不另外不帶範圍再讀（修正第一輪必修 1）。
    /// 範圍內但已刪除的記錄算判斷不到、照 onEmpty；via 空白同樣照 onEmpty（讀者看得到 via 欄位）。其餘同 <see cref="LineMatchesAsync"/>。
    /// </summary>
    public async Task<bool?> ReaderMatchesAsync(
        ConversionLines lines, Module sourceLineModule, ReaderView view, IReadOnlyDictionary<string, JsonElement?> lineValues, CancellationToken ct)
    {
        if (!await ViaInScopeAsync(sourceLineModule, view, lineValues, ct)) return null;
        return await LineMatchesAsync(lines, sourceLineModule, lineValues, ReaderLoader(view, ct));
    }

    /// <summary>單一條件依讀者視角判斷（手選來源明細）；呼叫端要先以 <see cref="ViaInScopeAsync"/> 確認範圍。</summary>
    public Task<bool> ReaderMatchesAsync(
        ConversionLineWhere where, Module sourceLineModule, ReaderView view, IReadOnlyDictionary<string, JsonElement?> lineValues, CancellationToken ct) =>
        MatchesAsync(where, sourceLineModule, lineValues, ReaderLoader(view, ct));

    private TargetLoader ReaderLoader(ReaderView view, CancellationToken ct) => async (via, id) =>
        view.Via.TryGetValue(via.Id, out var v) && await ReaderTargetAsync(v.ModuleId, id, v.Scope, ct) is { InScope: true } t ? t.Values : null;

    /// <param name="sourceLineModule">來源明細模組（要已載入區塊與欄位）。</param>
    public async Task<bool> MatchesAsync(
        ConversionLineWhere where, Module sourceLineModule, IReadOnlyDictionary<string, JsonElement?> lineValues, CancellationToken ct) =>
        await MatchesAsync(where, sourceLineModule, lineValues, SystemLoader(ct));

    private async Task<bool> MatchesAsync(
        ConversionLineWhere where, Module sourceLineModule, IReadOnlyDictionary<string, JsonElement?> lineValues, TargetLoader load) =>
        await EvaluateAsync(where, sourceLineModule, lineValues, load) ?? where.OnEmpty == ConversionLineWhere.OnEmptyMatch;

    /// <summary>
    /// 轉換明細的條件（s3c K-11）：where（有的話）要成立，anyOf（有的話）至少一條成立；每條判斷不到時依自己的 onEmpty
    /// （match 當符合，省略或 skip 當不符合）。anyOf 是空陣列時沒有一條成立＝不符合（fail closed；存檔與套件驗證都擋空陣列）。
    /// </summary>
    public Task<bool> LineMatchesAsync(
        ConversionLines lines, Module sourceLineModule, IReadOnlyDictionary<string, JsonElement?> lineValues, CancellationToken ct) =>
        LineMatchesAsync(lines, sourceLineModule, lineValues, SystemLoader(ct));

    private async Task<bool> LineMatchesAsync(
        ConversionLines lines, Module sourceLineModule, IReadOnlyDictionary<string, JsonElement?> lineValues, TargetLoader load)
    {
        if (lines.Where is { } where && !await MatchesAsync(where, sourceLineModule, lineValues, load)) return false;
        if (lines.AnyOf is not { } anyOf) return true;
        foreach (var w in anyOf)
            if (await MatchesAsync(w, sourceLineModule, lineValues, load)) return true;
        return false;
    }

    /// <summary>
    /// 三態判斷（事件的 eachWhere 用，s2e §4.10）：true 符合、false 有值但不在選項裡、null 判斷不到（via 空白、指向的記錄已刪除、
    /// 條件欄位沒有值，或 via、條件欄位失效）。<see cref="MatchesAsync"/> 把 null 當不符合（D-10）。
    /// </summary>
    public Task<bool?> EvaluateAsync(
        ConversionLineWhere where, Module sourceLineModule, IReadOnlyDictionary<string, JsonElement?> lineValues, CancellationToken ct) =>
        EvaluateAsync(where, sourceLineModule, lineValues, SystemLoader(ct));

    private async Task<bool?> EvaluateAsync(
        ConversionLineWhere where, Module sourceLineModule, IReadOnlyDictionary<string, JsonElement?> lineValues, TargetLoader load)
    {
        var values = lineValues;
        if (where.ViaFieldId is { } viaId)
        {
            var via = ActiveField(sourceLineModule, viaId);
            if (via is not { Type: FieldType.Reference, Config.RefTarget.Kind: ReferenceTarget.ModuleKind }
                || RefId(lineValues, via.Key) is not { } id) return null;
            if (await load(via, id) is not { } targetValues) return null;
            values = targetValues;
        }
        // 條件欄位所屬模組（明細本身或 via 目標）的欄位狀態由定義重驗負責（ConversionValidator）；這裡只看值
        if (where.Op is not null)   // 數字條件（ac2r R-01）：任一邊沒有值＝判斷不到
        {
            var right = where.CompareFieldId is { } other ? ConversionLedger.NumberOf(values, $"f_{other}") : where.Value;
            return ConversionLedger.NumberOf(values, $"f_{where.FieldId}") is { } left && right is { } limit ? where.Compares(left, limit) : null;
        }
        if (where.Is is { } expected)   // 布林條件（s2g5）：沒有值視同 false
            return (values.GetValueOrDefault($"f_{where.FieldId}") is { ValueKind: JsonValueKind.True }) == expected;
        if (!values.TryGetValue($"f_{where.FieldId}", out var v) || v is not { ValueKind: JsonValueKind.String } option || string.IsNullOrEmpty(option.GetString()))
            return null;
        return where.OptionIds.Any(o => option.GetString() == $"opt_{o}");
    }

    /// <summary>系統讀取（D-11，事件、linePick、履約等不對讀者回應的用途）：不看資料範圍。</summary>
    private TargetLoader SystemLoader(CancellationToken ct) => (via, id) => TargetValuesAsync(via.Config.RefTarget!.Key, id, ct);

    /// <summary>
    /// 讀者讀取（#525）：同一次查詢判斷範圍並取值；不在範圍（含範圍外已刪除）InScope 為 false；範圍內已刪除時 Values 為 null（判斷不到）。
    /// </summary>
    private async Task<(bool InScope, IReadOnlyDictionary<string, JsonElement?>? Values)> ReaderTargetAsync(
        long moduleId, long id, RecordScope scope, CancellationToken ct)
    {
        Sync();
        if (_readerTargets.TryGetValue((moduleId, id, scope), out var cached)) return cached;
        var result = ReaderTarget((await records.ListInScopeAsync(moduleId, [id], scope, ct)).FirstOrDefault());
        _readerTargets[(moduleId, id, scope)] = result;
        return result;
    }

    /// <summary>via 指向的記錄（未刪除、屬於目標模組）的值；找不到時 null。</summary>
    private async Task<IReadOnlyDictionary<string, JsonElement?>?> TargetValuesAsync(string moduleKey, long id, CancellationToken ct)
    {
        Sync();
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
