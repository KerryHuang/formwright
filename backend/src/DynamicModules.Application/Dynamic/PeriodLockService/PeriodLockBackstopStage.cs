using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Behaviors;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.PeriodLocks;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.PeriodLockService;

/// <summary>
/// 一個請求內自動轉移寫的狀態（s3b 設計 §4.5、D-05，同 <c>ApprovalWriteContext</c> 的做法）：<c>AutoTransitionExecutor</c> 在呼叫寫入前後記下
/// 寫入日誌的序號範圍，後盾只放行這段範圍內、那筆記錄的狀態欄位變動（主控裁決 U-06）。scoped；寫入日誌換代（Demo 產生器每步）就清掉，
/// 舊的序號範圍不會套到新請求。
/// </summary>
public sealed class PeriodLockWriteContext(IWriteJournal journal)
{
    private readonly List<(long RecordId, string StatusKey, int From, int To)> _auto = [];
    private int _generation = -1;

    public void AutoTransition(long recordId, string statusKey, int fromSeqExclusive, int toSeqInclusive)
    {
        Sync();
        if (toSeqInclusive > fromSeqExclusive) _auto.Add((recordId, statusKey, fromSeqExclusive, toSeqInclusive));
    }

    public bool IsAutoTransition(long recordId, int seq, string key)
    {
        Sync();
        return _auto.Any(a => a.RecordId == recordId && a.StatusKey == key && seq > a.From && seq <= a.To);
    }

    private void Sync()
    {
        if (_generation == journal.Generation) return;
        _auto.Clear();
        _generation = journal.Generation;
    }
}

/// <summary>
/// 期間鎖定的寫入後盾（s3b 設計 §4.5 第二道、D-02）：Order 11，事件、履約重算、自動轉移都在它之前。讀寫入日誌的合併結果，
/// 動到鎖定期間的記錄（修改前或修改後任一邊、明細看最上層表頭）有新增、軟刪除，或計算欄位以外的值被改 → 409 整筆回滾。
/// 放行（主控裁決 U-06）：公式、彙總、履約欄位（人工履約輸入除外，fl1 審查 N2）；靜默項目；自動轉移寫的狀態。不依賴各 handler 記得檢查，之後新增的寫入路徑
/// 只要是 <c>IRecordWriteRequest</c> 就受保護。鎖定日在取得鎖定組的共享列鎖之後重新讀（D-06）；沒有任何成員模組被動到時不多查。
/// </summary>
public sealed class PeriodLockBackstopStage(
    IWriteJournal journal, IModuleRepository modules, IRecordRepository records, PeriodLockIndex index, PeriodLockWriteContext context,
    IPeriodLockRowLocks rowLocks, TraceService.TraceTotalSnapshot traces, References.ErrorAudience audience) : IWriteStage
{
    public int Order => 11;

    public async Task<ServiceResult?> RunAsync(CancellationToken ct)
    {
        var merged = JournalView.Merge(journal.Entries);
        if (merged.Count == 0) return null;
        var snapshot = await index.SnapshotAsync(ct);
        if (snapshot.Members.Count == 0) return null;

        var moduleCache = new Dictionary<long, Module?>();
        async Task<Module?> ModuleOf(long id)
        {
            if (!moduleCache.TryGetValue(id, out var m)) moduleCache[id] = m = await modules.GetByIdAsync(id, includeChildren: true, ct);
            return m;
        }

        // 先找出被動到的成員模組（明細看最上層表頭）；沒有就結束，不取列鎖
        var roots = new Dictionary<long, Module>();
        foreach (var e in merged)
            if (await ModuleOf(e.ModuleId) is { } m && await index.RootOfAsync(m, ct) is { } root) roots[m.Id] = root;
        var memberModuleIds = snapshot.Members.Select(x => x.ModuleId).ToHashSet();
        var touchedGroups = snapshot.Members.Where(x => roots.Values.Any(r => r.Id == x.ModuleId)).Select(x => x.GroupId).ToHashSet();
        if (touchedGroups.Count == 0) return null;

        // 所有寫入之後才讀鎖定日（同一交易，D-06）：PostgreSQL 先取共享列鎖，鎖定中的交易提交後才讀得到
        await rowLocks.ShareAsync(touchedGroups, ct);
        await index.ReloadAsync(ct);

        var latest = merged.ToDictionary(e => e.RecordId);
        // 人工履約輸入（改了基準量）的列：履約欄位平常算計算欄位放行，但這是使用者這次的輸入，不是系統重算（fl1 審查 N2）
        var manualTrace = (await traces.GetAsync(ct)).Rows.Where(r => r.HasInput && r.BaseAfter != r.BaseBefore).Select(r => r.RowId).ToHashSet();
        foreach (var e in merged)
        {
            if (e.Kind == JournalKind.Added && e.AfterDeleted) continue;   // 同一請求建了又刪，沒有留下任何東西
            if (await ModuleOf(e.ModuleId) is not { } module || !roots.TryGetValue(module.Id, out var root)
                || !memberModuleIds.Contains(root.Id)) continue;

            if (root.Id == module.Id)
            {
                var before = e.BeforeValues is null ? null : RecordValueProcessor.Parse(e.BeforeValues);
                var after = RecordValueProcessor.Parse(e.AfterValues);
                foreach (var (group, member) in await index.MembershipsAsync(module.Id, ct))
                {
                    if (PeriodLockIndex.FieldOf(module, member.DateFieldId) is not { } field) continue;
                    var (b, a) = (before is null ? null : PeriodLockRules.DateOf(field, before, index.BusinessOffset),
                        PeriodLockRules.DateOf(field, after, index.BusinessOffset));
                    if (!PeriodLockRules.Touches(b, a, group.LockedThrough, e.Kind == JournalKind.Added)) continue;
                    if (!Violates(e, module, field.Key, manualTrace)) continue;
                    var date = PeriodLockRules.IsLocked(b, group.LockedThrough) ? b!.Value : a!.Value;
                    return await RejectAsync(e, group, module, audience.OfOperator(module, e), field, e.Kind == JournalKind.Added
                        ? PeriodLockMessages.DateLocked(field, date, group) : PeriodLockMessages.RecordLocked(field, date, group), ct);
                }
                continue;
            }

            // 明細列：寫入前後兩個表頭（換表頭時兩邊都算），各自看最上層表頭寫入前後的值
            foreach (var (headerValues, headerId) in await RootValuesAsync(e, module, latest, ModuleOf, ct))
                foreach (var (group, member) in await index.MembershipsAsync(root.Id, ct))
                {
                    if (PeriodLockIndex.FieldOf(root, member.DateFieldId) is not { } field
                        || !PeriodLockRules.IsLocked(PeriodLockRules.DateOf(field, headerValues, index.BusinessOffset), group.LockedThrough)
                        || !Violates(e, module, null, manualTrace)) continue;
                    var reading = latest.TryGetValue(headerId, out var header) ? audience.OfOperator(root, header) : audience.OfOperator(root, headerId);
                    return await RejectAsync(e, group, module, reading, field, PeriodLockMessages.HeaderLocked(root.NameI18n, group), ct);
                }
        }
        return null;
    }

    /// <summary>
    /// 輸入界線以前的是這次請求自己的寫入（含轉換、匯入、簽核動作），之後是事件效果（訊息指出連動寫入的模組）。
    /// 看不到依據日期欄位的人兩種都只得到通用結果（#637）。
    /// </summary>
    private async Task<ServiceResult> RejectAsync(
        JournalEntry e, PeriodLockGroup group, Module module, References.ErrorReader reading, Field dateField, MessageRef direct, CancellationToken ct) =>
        !await reading.SeesAsync(dateField, ct) ? HiddenReason.Conflict()
        : ServiceResult.Conflict(e.Seq > journal.InputSeqEnd ? PeriodLockMessages.EffectBlocked(group, module.NameI18n) : direct, PeriodLockGuard.Code);

    /// <summary>
    /// 新增、軟刪除，或逐筆看原始日誌：非靜默、非自動轉移狀態的項目改了計算欄位以外的值。
    /// 入帳後仍可補的註記欄位（fl1 Q1）同計算欄位放行，但不含這個鎖定組的依據日期欄位 <paramref name="dateKey"/>（改日期會把單據移出鎖定期間）。
    /// </summary>
    private bool Violates(JournalEntry merged, Module module, string? dateKey, IReadOnlySet<long> manualTrace)
    {
        if (merged.Kind == JournalKind.Added) return true;
        if (manualTrace.Contains(merged.RecordId)) return true;
        if (merged.AfterDeleted && !merged.BeforeDeleted) return true;
        var computed = module.Blocks.SelectMany(b => b.Fields).Where(IsComputed).Select(f => f.Key).ToHashSet();
        computed.UnionWith(EventService.EventFactLock.AnnotationKeysOf(module).Where(k => k != dateKey));
        foreach (var raw in journal.Entries.Where(x => x.RecordId == merged.RecordId && x.Kind == JournalKind.Modified && x.BeforeValues is not null && !x.Silent))
        {
            if (raw.AfterDeleted != raw.BeforeDeleted) return true;
            var before = RecordValueProcessor.Parse(raw.BeforeValues!);
            var after = RecordValueProcessor.Parse(raw.AfterValues);
            if (before.Keys.Union(after.Keys).Any(k => !computed.Contains(k) && Raw(before, k) != Raw(after, k)
                    && !context.IsAutoTransition(raw.RecordId, raw.Seq, k)))
                return true;
        }
        return false;
    }

    /// <summary>系統算出的欄位：公式、彙總、履約欄位（同簽核後盾 <c>IsComputed</c>）。</summary>
    private static bool IsComputed(Field f) => f.Type is FieldType.Formula or FieldType.Rollup || f.Config.TraceTotal is not null;

    /// <summary>
    /// 明細列所屬最上層表頭的值：本列寫入前、寫入後指向的表頭（同簽核後盾的 <c>headersOf</c>），每個表頭再取它在這次請求寫入前與寫入後的值
    /// （沒被動到就讀目前保存的值）。明細的明細往上走到最上層。
    /// </summary>
    private async Task<List<(IReadOnlyDictionary<string, JsonElement?> Values, long Id)>> RootValuesAsync(
        JournalEntry e, Module module, IReadOnlyDictionary<long, JournalEntry> latest, Func<long, Task<Module?>> moduleOf, CancellationToken ct)
    {
        var level = new List<(IReadOnlyDictionary<string, JsonElement?> Values, long Id)>();
        if (e.BeforeValues is not null) level.Add((RecordValueProcessor.Parse(e.BeforeValues), e.RecordId));
        level.Add((RecordValueProcessor.Parse(e.AfterValues), e.RecordId));
        var current = module;
        for (var depth = 0; depth < 5 && ModuleRelations.DetailFieldOf(current) is { } parentField; depth++)
        {
            var next = new List<(IReadOnlyDictionary<string, JsonElement?>, long)>();
            foreach (var id in level.Select(l => PeriodLockIndex.HeaderIdOf(l.Values, parentField.Key)).OfType<long>().Distinct())
            {
                if (latest.TryGetValue(id, out var he))
                {
                    if (he.BeforeValues is not null) next.Add((RecordValueProcessor.Parse(he.BeforeValues), id));
                    next.Add((RecordValueProcessor.Parse(he.AfterValues), id));
                }
                else if (await records.GetAsync(id, ct) is { } header) next.Add((RecordValueProcessor.Parse(header.ValuesJson), id));
            }
            if (parentField.Config.RefTarget?.Key is not { } key || await modules.GetByKeyAsync(key, includeChildren: true, ct) is not { } parent) return [];
            current = (await moduleOf(parent.Id)) ?? parent;
            level = next;
        }
        return level;
    }

    private static string? Raw(IReadOnlyDictionary<string, JsonElement?> d, string key) =>
        d.TryGetValue(key, out var v) && v is { ValueKind: not JsonValueKind.Null } e ? e.GetRawText() : null;
}
