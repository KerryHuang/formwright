using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.PeriodLocks;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.PeriodLockService;

/// <summary>一筆記錄落在哪個鎖定組的鎖定期間：鎖定組、依據欄位與那個日期。</summary>
public sealed record PeriodLockHit(PeriodLockGroup Group, Field DateField, DateOnly Date);

/// <summary>
/// 一個請求內的期間鎖定對照（scoped，s3b 設計 §4.5「快取」）：鎖定組、成員、授權只讀一次，和 <see cref="PeriodLockAccess"/> 的群組一起換代
/// （<see cref="GrantEpoch"/>，#638）——只換其中一份會拿新的群組比舊的授權。讀不到（例外）就讓呼叫端失敗，不當成「沒有鎖定」（§4.7 不 fail-open）。
/// </summary>
public sealed class PeriodLockIndex(
    IPeriodLockRepository repository, IModuleRepository modules, IRecordRepository records, CachedSystemPolicy system, GrantEpoch epoch)
{
    private PeriodLockSnapshot? _snapshot;
    private (int, int)? _seen;

    public TimeSpan BusinessOffset => system.BusinessOffset;

    public async Task<PeriodLockSnapshot> SnapshotAsync(CancellationToken ct)
    {
        if (epoch.Moved(ref _seen)) _snapshot = null;
        return _snapshot ??= await repository.LoadAsync(ct);
    }

    /// <summary>重新讀（鎖定、解鎖、改定義之後，或後盾取得列鎖之後要看最新提交值）。</summary>
    public async Task<PeriodLockSnapshot> ReloadAsync(CancellationToken ct)
    {
        _snapshot = null;
        return await SnapshotAsync(ct);
    }

    /// <summary>模組在哪些鎖定組（依鎖定組 Id 排序）。</summary>
    public async Task<IReadOnlyList<(PeriodLockGroup Group, PeriodLockMember Member)>> MembershipsAsync(long moduleId, CancellationToken ct)
    {
        var s = await SnapshotAsync(ct);
        if (s.Members.Count == 0) return [];
        var groups = s.Groups.ToDictionary(g => g.Id);
        return s.Members.Where(m => m.ModuleId == moduleId && groups.ContainsKey(m.GroupId))
            .OrderBy(m => m.GroupId).Select(m => (groups[m.GroupId], m)).ToList();
    }

    /// <summary>
    /// 非明細模組的一組值是否落在鎖定期間：逐組判斷，回第一個成立的組（§4.3 第 6 點）。依據欄位找不到（定義被破壞）時當成鎖定的反面不安全，
    /// 守衛保證它存在；這裡找不到就略過該成員（成員定義由完整性守衛維持）。
    /// </summary>
    public async Task<PeriodLockHit?> HitAsync(Module module, IReadOnlyDictionary<string, JsonElement?>? values, CancellationToken ct)
    {
        if (values is null) return null;
        foreach (var (group, member) in await MembershipsAsync(module.Id, ct))
        {
            if (FieldOf(module, member.DateFieldId) is not { } field) continue;
            var date = PeriodLockRules.DateOf(field, values, BusinessOffset);
            if (PeriodLockRules.IsLocked(date, group.LockedThrough)) return new PeriodLockHit(group, field, date!.Value);
        }
        return null;
    }

    /// <summary>某個模組有沒有任何鎖定組成員資格（明細模組看最上層表頭）。</summary>
    public async Task<bool> IsCoveredAsync(Module module, CancellationToken ct)
    {
        var root = await RootOfAsync(module, ct);
        return root is not null && (await MembershipsAsync(root.Id, ct)).Count > 0;
    }

    /// <summary>
    /// 記錄（含明細，明細看最上層表頭目前保存的值）是否已鎖定。明細列的表頭找不到時回 null（沒有期間）。
    /// 回傳 (命中的組, 最上層表頭)：表頭是明細才有。
    /// </summary>
    public async Task<(PeriodLockHit Hit, (Module Module, long RecordId)? Header)?> RecordHitAsync(Module module, IReadOnlyDictionary<string, JsonElement?> values, CancellationToken ct)
    {
        if (!ModuleRelations.IsDetail(module))
            return await HitAsync(module, values, ct) is { } own ? (own, null) : null;
        var current = module;
        var currentValues = values;
        var rootId = 0L;
        // 明細的明細最多兩層（s2g5 C-05）；防呆上限避免壞資料造成無窮迴圈
        for (var depth = 0; depth < 5 && ModuleRelations.DetailFieldOf(current) is { } parentField; depth++)
        {
            if (parentField.Config.RefTarget?.Key is not { } parentKey
                || await modules.GetByKeyAsync(parentKey, includeChildren: true, ct) is not { } parent
                || HeaderIdOf(currentValues, parentField.Key) is not { } headerId
                || await records.GetAsync(headerId, ct) is not { } header) return null;
            (current, rootId) = (parent, headerId);
            currentValues = RecordValueProcessor.Parse(header.ValuesJson);
        }
        return ModuleRelations.IsDetail(current) ? null : await HitAsync(current, currentValues, ct) is { } hit ? (hit, (current, rootId)) : null;
    }

    /// <summary>最上層表頭模組（自己不是明細就是自己）；鏈斷掉回 null。</summary>
    public async Task<Module?> RootOfAsync(Module module, CancellationToken ct)
    {
        var current = module;
        for (var depth = 0; depth < 5 && ModuleRelations.DetailFieldOf(current) is { } parentField; depth++)
        {
            if (parentField.Config.RefTarget?.Key is not { } key || await modules.GetByKeyAsync(key, includeChildren: true, ct) is not { } parent)
                return null;
            current = parent;
        }
        return ModuleRelations.IsDetail(current) ? null : current;
    }

    public static Field? FieldOf(Module module, long fieldId) =>
        module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == fieldId);

    public static long? HeaderIdOf(IReadOnlyDictionary<string, JsonElement?>? values, string key) =>
        values is not null && values.TryGetValue(key, out var raw) && raw is { ValueKind: JsonValueKind.Number } n && n.TryGetInt64(out var id) ? id : null;
}
