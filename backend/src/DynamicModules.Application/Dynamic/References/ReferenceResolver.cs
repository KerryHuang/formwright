using DynamicModules.Domain.Authorization;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes.Handlers;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.References;

/// <summary>State 為 ok／missing（目標不存在或已刪）／restricted（存在但看不到，不洩漏標題）。</summary>
/// <remarks>Inactive：目標存在但已停用（核心部門、班別，HRM 設計 §7.1），畫面標「已停用」；其他情況 null、不輸出。</remarks>
public record ReferenceInfo(string Key, string? Title, string State)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? Inactive { get; init; }

    public const string Ok = "ok";
    public const string Missing = "missing";
    public const string Restricted = "restricted";
}

/// <summary>讀取時解析記錄上的參照欄位：依目標分組，每個目標一次查詢。</summary>
public class ReferenceResolver(
    IModuleRepository modules, IRecordRepository records, ReferenceProviderRegistry providers, IDynamicAccessGuard guard)
{
    /// <summary>鍵是 Record.Id，內層鍵是參照欄位 key；只含使用者看得到且有值的參照欄位。</summary>
    public Task<IReadOnlyDictionary<long, Dictionary<string, ReferenceInfo>>> ResolveAsync(
        Module module, EffectivePermissions perms, IReadOnlyList<Record> rows, CancellationToken ct) =>
        ResolveCoreAsync(module, perms, rows, ReadAsync, line => DetailChain.AuthorizedAsync(line, modules, guard, PermissionAction.Read, ct), null, ct);

    /// <summary>
    /// 同上，但目標是明細或子表的參照（不論關聯種類）用呼叫端逐層授權的結果，不在這裡重新以 Read 授權；回 null＝看不到。
    /// 給範圍比讀取更窄的路徑（報表匯出要同時符合列印匯出，vg1 U3 第三輪）。沒有上層的一般參照照舊只看 Read。
    /// </summary>
    public Task<IReadOnlyDictionary<long, Dictionary<string, ReferenceInfo>>> ResolveAsync(
        Module module, EffectivePermissions perms, IReadOnlyList<Record> rows, Func<Module, Task<DetailAccess?>> detailAccess, CancellationToken ct) =>
        ResolveCoreAsync(module, perms, rows, ReadAsync, detailAccess, detailAccess, ct);

    private async Task<EffectivePermissions?> ReadAsync(Module target, CancellationToken ct) =>
        (await guard.AuthorizeAsync(target, PermissionAction.Read, ct)).Permissions;

    /// <summary>
    /// 同上，但被參照模組的讀取權由呼叫端判斷（回 null＝沒有讀取權）：給不能用目前使用者判斷的路徑，
    /// 例如通知節點以收件人的身分判斷（fg5 U-f）。Restricted 的規則不變。
    /// </summary>
    /// <remarks>明細追溯（lineTrace）在這條路徑一律 Restricted：呼叫端只判斷模組讀取權，判斷不了對來源明細的權限（fail closed）。</remarks>
    public Task<IReadOnlyDictionary<long, Dictionary<string, ReferenceInfo>>> ResolveAsync(
        Module module, EffectivePermissions perms, IReadOnlyList<Record> rows,
        Func<Module, CancellationToken, Task<EffectivePermissions?>> readAccess, CancellationToken ct) =>
        ResolveCoreAsync(module, perms, rows, readAccess, null, null, ct);

    /// <param name="lineAccess">明細追溯目標的逐層授權；null 時明細追溯一律 Restricted。</param>
    /// <param name="plainDetailAccess">一般參照指向明細時的逐層授權；null 時照 <paramref name="readAccess"/>。</param>
    private async Task<IReadOnlyDictionary<long, Dictionary<string, ReferenceInfo>>> ResolveCoreAsync(
        Module module, EffectivePermissions perms, IReadOnlyList<Record> rows,
        Func<Module, CancellationToken, Task<EffectivePermissions?>> readAccess,
        Func<Module, Task<DetailAccess?>>? lineAccess, Func<Module, Task<DetailAccess?>>? plainDetailAccess, CancellationToken ct)
    {
        var result = new Dictionary<long, Dictionary<string, ReferenceInfo>>();
        var fields = module.Blocks.SelectMany(b => b.Fields)
            .Where(f => f is { Type: FieldType.Reference, Config.RefTarget: not null } && perms.CanSee(f)).ToList();
        if (fields.Count == 0 || rows.Count == 0) return result;

        // (目標, 是否明細追溯, 記錄, 欄位 key, 參照鍵)
        var refs = new List<(ReferenceTarget Target, bool LineTrace, long RecordId, string FieldKey, string Key)>();
        foreach (var row in rows)
        {
            var values = RecordValueProcessor.Parse(row.ValuesJson);
            foreach (var f in fields)
                if (values.TryGetValue(f.Key, out var v) && v is { ValueKind: not System.Text.Json.JsonValueKind.Null } value
                    && ReferenceHandler.KeyOf(value) is { } key)
                    refs.Add((f.Config.RefTarget!, f.Config.Relation == ReferenceRelation.LineTrace, row.Id, f.Key, key));
        }

        foreach (var group in refs.GroupBy(r => (r.Target, r.LineTrace)))
        {
            var keys = group.Select(r => r.Key).Distinct().ToList();
            var infos = group.Key.Target.Kind == ReferenceTarget.EntityKind
                ? await ResolveEntityAsync(group.Key.Target.Key, keys, ct)
                : group.Key.LineTrace
                    ? await ResolveLineTraceAsync(group.Key.Target.Key, keys, lineAccess, ct)
                    : await ResolveModuleAsync(group.Key.Target.Key, keys, readAccess, plainDetailAccess, ct);
            foreach (var r in group)
            {
                if (!result.TryGetValue(r.RecordId, out var map)) result[r.RecordId] = map = new();
                map[r.FieldKey] = infos[r.Key];
            }
        }
        return result;
    }

    private async Task<Dictionary<string, ReferenceInfo>> ResolveEntityAsync(string entityKey, List<string> keys, CancellationToken ct)
    {
        var p = providers.Get(entityKey);
        var titles = p is null ? new Dictionary<string, string>() : await p.TitlesAsync(keys, ct);
        var inactive = p is null ? new HashSet<string>() : await p.InactiveAsync(keys, ct);
        return keys.ToDictionary(k => k, k => titles.TryGetValue(k, out var t)
            ? new ReferenceInfo(k, t, ReferenceInfo.Ok) { Inactive = inactive.Contains(k) ? true : null }
            : new ReferenceInfo(k, null, ReferenceInfo.Missing));
    }

    /// <summary>
    /// 明細追溯（pb1 設計 D-17）：標題是「來源表頭標題 #列次 · 列標題」，列次見 <see cref="RecordAutoNumbers.LineNoOf"/>。
    /// 讀者對來源表頭模組沒有 Read（或標題看不到）、對來源明細沒有 Read（或標題看不到）、來源表頭在資料範圍外 → Restricted；
    /// 列或它的表頭已刪除 → Missing。列與所有列的表頭各一次批次讀。來源是子表時表頭是上一層明細，授權與範圍取自根表頭（<see cref="DetailChain"/>）。
    /// </summary>
    private async Task<Dictionary<string, ReferenceInfo>> ResolveLineTraceAsync(string lineModuleKey, List<string> keys,
        Func<Module, Task<DetailAccess?>>? lineAccess, CancellationToken ct)
    {
        var restricted = keys.ToDictionary(k => k, k => new ReferenceInfo(k, null, ReferenceInfo.Restricted));
        if (lineAccess is null) return restricted;
        var lineModule = await modules.GetByKeyAsync(lineModuleKey, includeChildren: true, ct);
        if (!lineModule.IsReadable() || ModuleRelations.DetailFieldOf(lineModule!) is not { } parentField) return restricted;
        // 追溯列是子表時「表頭」是上一層明細，授權與範圍一律取自根表頭（#539 修正第三輪）：根表頭與其下每一層都要讀得到，
        // 範圍以各層交集經每一層的明細欄位逐層回到根表頭；任一層不存在或不可讀一律 restricted
        if (await lineAccess(lineModule!) is not { } access) return restricted;
        var (chain, layers) = (access.Chain, access.Layers);
        var (headerModule, headerPerms, linePerms) = (chain.Layers[^2], layers[^2], layers[^1]);
        if (!headerModule.TitleVisibleTo(headerPerms) || !lineModule!.TitleVisibleTo(linePerms)) return restricted;
        var headerLayer = chain.Layers.Count - 2;

        var ids = keys.Select(k => long.TryParse(k, out var id) ? id : (long?)null).OfType<long>().ToList();
        long? HeaderOf(IReadOnlyDictionary<string, System.Text.Json.JsonElement?> values) =>
            values.TryGetValue(parentField.Key, out var v) && v is { } h && ReferenceHandler.KeyOf(h) is { } k && long.TryParse(k, out var id) ? id : null;
        // 各層的讀取範圍（都取自根表頭）都要成立；範圍一律經 SQL 判斷（主控決定 T-02）。列與表頭都只採帶範圍那次查詢的值（#538；
        // 列的部分 #539 修正第一輪）：列以「範圍經各層明細欄位回到根表頭」一次查，表頭標題再以套到表頭那一層的範圍一次查
        var both = DetailChain.Combined(layers);
        var lines = (await records.ListInScopeAsync(lineModule.Id, ids, chain.OnTarget(both), ct)).Where(r => !r.DeleteFlag)
            .ToDictionary(r => r.Id, r => (Record: r, Values: RecordValueProcessor.Parse(r.ValuesJson)));
        // 範圍外的列只用來分辨 restricted（表頭還在）與 missing（列或表頭已刪除），值不回給讀者
        var missed = ids.Where(id => !lines.ContainsKey(id)).Distinct().ToList();
        var missedHeaders = missed.Count == 0 ? new Dictionary<long, long>()
            : (await records.ListByIdsAsync(lineModule.Id, missed, ct)).Select(r => (r.Id, Header: HeaderOf(RecordValueProcessor.Parse(r.ValuesJson))))
                .Where(x => x.Header is not null).ToDictionary(x => x.Id, x => x.Header!.Value);
        var liveHeaders = missedHeaders.Count == 0 ? new HashSet<long>()
            : await records.ListVisibleIdsAsync(headerModule.Id, missedHeaders.Values.Distinct().ToList(), chain.At(headerLayer, RecordScope.All), ct);
        var headerIds = lines.Values.Select(l => HeaderOf(l.Values)).OfType<long>().Distinct().ToList();
        var (headers, outside) = await ReadInScopeAsync(headerModule.Id, headerIds, chain.At(headerLayer, both), ct, chain.At(headerLayer, RecordScope.All));
        return keys.ToDictionary(k => k, k =>
        {
            if (!long.TryParse(k, out var id)) return new ReferenceInfo(k, null, ReferenceInfo.Missing);
            if (!lines.TryGetValue(id, out var line))
                return new ReferenceInfo(k, null, missedHeaders.TryGetValue(id, out var h) && liveHeaders.Contains(h) ? ReferenceInfo.Restricted : ReferenceInfo.Missing);
            if (HeaderOf(line.Values) is not { } headerId) return new ReferenceInfo(k, null, ReferenceInfo.Missing);
            if (!headers.TryGetValue(headerId, out var header))
                return new ReferenceInfo(k, null, outside.Contains(headerId) ? ReferenceInfo.Restricted : ReferenceInfo.Missing);
            var lineNo = RecordAutoNumbers.LineNoOf(lineModule, linePerms, id, line.Values);
            return new ReferenceInfo(k, $"{header.Title} #{lineNo} · {line.Record.Title}", ReferenceInfo.Ok);
        });
    }

    private async Task<Dictionary<string, ReferenceInfo>> ResolveModuleAsync(string moduleKey, List<string> keys,
        Func<Module, CancellationToken, Task<EffectivePermissions?>> readAccess, Func<Module, Task<DetailAccess?>>? plainDetailAccess, CancellationToken ct)
    {
        var restricted = keys.ToDictionary(k => k, k => new ReferenceInfo(k, null, ReferenceInfo.Restricted));
        var target = await modules.GetByKeyAsync(moduleKey, includeChildren: true, ct);
        if (!target.IsReadable()) return restricted;
        var chained = plainDetailAccess is not null && ModuleRelations.IsDetail(target!);
        var detail = chained ? await plainDetailAccess!(target!) : null;
        if ((chained ? detail?.Perms : await readAccess(target!, ct)) is not { } perms || !target!.TitleVisibleTo(perms)) return restricted;

        var ids = keys.Select(k => long.TryParse(k, out var id) ? id : (long?)null).Where(i => i.HasValue).Select(i => i!.Value).ToList();
        var (seen, outside) = await ReadInScopeAsync(target.Id, ids, detail?.Chain.OnTarget(DetailChain.Combined(detail.Layers)) ?? perms.Records, ct,
            detail?.Chain.OnTarget(RecordScope.All));
        return keys.ToDictionary(k => k, k =>
        {
            if (!long.TryParse(k, out var id)) return new ReferenceInfo(k, null, ReferenceInfo.Missing);
            if (seen.TryGetValue(id, out var rec)) return new ReferenceInfo(k, rec.Title, ReferenceInfo.Ok);
            return outside.Contains(id)
                ? new ReferenceInfo(k, null, ReferenceInfo.Restricted)
                : new ReferenceInfo(k, null, ReferenceInfo.Missing);
        });
    }

    /// <summary>
    /// 範圍判斷與取值同一次查詢（#538）：只用帶範圍那次查到、未刪除的記錄回應讀者；不另外不帶範圍取值，
    /// 免得兩次查詢之間記錄改主體、改值時搬出範圍外的值。沒查到的再查存在性（只取 Id、不取任何值），
    /// 分辨 restricted（存在但範圍外）與 missing（不存在或已刪除）。
    /// </summary>
    private async Task<(Dictionary<long, Record> Seen, IReadOnlySet<long> Outside)> ReadInScopeAsync(
        long moduleId, List<long> ids, RecordScope scope, CancellationToken ct, RecordScope? exists = null)
    {
        var hits = await records.ListInScopeAsync(moduleId, ids, scope, ct);
        var seen = hits.Where(r => !r.DeleteFlag).ToDictionary(r => r.Id);
        var hitIds = hits.Select(r => r.Id).ToHashSet();
        var misses = ids.Where(id => !hitIds.Contains(id)).Distinct().ToList();
        var outside = misses.Count == 0 ? new HashSet<long>() : await records.ListVisibleIdsAsync(moduleId, misses, exists ?? RecordScope.All, ct);
        return (seen, outside);
    }
}
