using System.Text.Json;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.RecordService;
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

/// <summary>
/// 讀取時解析記錄上的參照欄位：依目標分組，每個目標一次查詢。標題一律從讀者關卡拿（vg1 U4），範圍判斷與取值是同一次查詢；
/// 目標是明細或子表時照根表頭授權、逐層連回未刪除的根表頭（#547）。
/// </summary>
public class ReferenceResolver(IModuleRepository modules, IRecordGate gate, ReferenceProviderRegistry providers)
{
    /// <summary>目標模組的視圖；null＝讀者讀不到這個模組。</summary>
    private delegate Task<IModuleView?> ViewOf(Module target, ReferenceRelation? relation);

    /// <summary>鍵是記錄 Id，內層鍵是參照欄位 key；只含使用者看得到且有值的參照欄位。目標以讀取權判斷。</summary>
    public Task<IReadOnlyDictionary<long, Dictionary<string, ReferenceInfo>>> ResolveAsync(
        Module module, EffectivePermissions perms, IReadOnlyList<Record> rows, CancellationToken ct) =>
        ResolveCoreAsync(module, perms.CanSee, ValuesOf(rows), (target, relation) => gate.OpenReferencedAsync(target, relation == ReferenceRelation.LineTrace, false, ct), true, ct);

    /// <summary>同上，記錄來自關卡：欄位的可見性取自它們的視圖，停用但有權看的參照欄位也解析。</summary>
    /// <param name="forExport">匯出與列印：標題同樣不能超出列印匯出的範圍（<see cref="IRecordGate.OpenReferencedAsync"/>）。</param>
    public Task<IReadOnlyDictionary<long, Dictionary<string, ReferenceInfo>>> ResolveAsync(
        IModuleView view, IReadOnlyList<VisibleRecord> rows, CancellationToken ct, bool forExport = false) =>
        ResolveCoreAsync(view.Module, f => rows.Count > 0 && rows[0].Perms.CanSee(f), ValuesOf(rows), (target, relation) =>
            relation == ReferenceRelation.Detail ? gate.OpenUpperAsync(view, target, forExport, ct)
                : gate.OpenReferencedAsync(target, relation == ReferenceRelation.LineTrace, forExport, ct), true, ct);

    /// <summary>
    /// 同上，但每個目標模組（一般參照與明細追溯都算）用呼叫端逐層授權的結果，不在這裡重新以 Read 授權；回 null＝看不到。
    /// 給報表用：匯出時要同時符合列印匯出的範圍，而且標題、條件與帶出欄位要用同一份授權。
    /// <paramref name="access"/> 的第二個參數：這一欄是不是明細追溯；同一個明細模組的兩種參照判準不同。
    /// </summary>
    public Task<IReadOnlyDictionary<long, Dictionary<string, ReferenceInfo>>> ResolveAsync(
        Module module, EffectivePermissions perms, IReadOnlyList<Record> rows, Func<Module, bool, Task<DetailAccess?>> access, CancellationToken ct) =>
        ResolveCoreAsync(module, perms.CanSee, ValuesOf(rows), Within(access), true, ct);

    /// <summary>
    /// 同上，但被參照模組的讀取權由呼叫端判斷（回 null＝沒有讀取權）：給不能用目前使用者判斷的路徑，
    /// 例如通知節點以收件人的身分判斷（fg5 U-f）。Restricted 的規則不變。
    /// </summary>
    /// <remarks>
    /// 明細追溯（lineTrace）在這條路徑一律 Restricted：呼叫端只判斷模組讀取權，判斷不了對來源明細的權限（fail closed）。
    /// </remarks>
    public Task<IReadOnlyDictionary<long, Dictionary<string, ReferenceInfo>>> ResolveAsync(
        Module module, EffectivePermissions perms, IReadOnlyList<Record> rows,
        Func<Module, CancellationToken, Task<EffectivePermissions?>> readAccess, CancellationToken ct) =>
        ResolveCoreAsync(module, perms.CanSee, ValuesOf(rows), With(readAccess, ct), false, ct);

    private ViewOf Within(Func<Module, bool, Task<DetailAccess?>> access) =>
        async (target, relation) => await access(target, relation == ReferenceRelation.LineTrace) is { } granted ? gate.With(granted) : null;

    private ViewOf With(Func<Module, CancellationToken, Task<EffectivePermissions?>> readAccess, CancellationToken ct) =>
        (target, _) => gate.OpenReferencedAsync(target, readAccess, ct);

    private static IEnumerable<(long Id, IReadOnlyDictionary<string, JsonElement?> Values)> ValuesOf(IEnumerable<Record> rows) =>
        rows.Select(r => (r.Id, (IReadOnlyDictionary<string, JsonElement?>)RecordValueProcessor.Parse(r.ValuesJson)));

    private static IEnumerable<(long Id, IReadOnlyDictionary<string, JsonElement?> Values)> ValuesOf(IEnumerable<VisibleRecord> rows) =>
        rows.Select(r => (r.Id, r.ReferenceValues()));

    /// <param name="lineTraces">解析得了明細追溯；false 時明細追溯一律 Restricted。</param>
    private async Task<IReadOnlyDictionary<long, Dictionary<string, ReferenceInfo>>> ResolveCoreAsync(
        Module module, Func<Field, bool> canSee, IEnumerable<(long Id, IReadOnlyDictionary<string, JsonElement?> Values)> rows,
        ViewOf viewOf, bool lineTraces, CancellationToken ct)
    {
        var result = new Dictionary<long, Dictionary<string, ReferenceInfo>>();
        var fields = module.Blocks.SelectMany(b => b.Fields)
            .Where(f => f is { Type: FieldType.Reference, Config.RefTarget: not null } && canSee(f)).ToList();
        if (fields.Count == 0) return result;

        // (目標, 關係, 記錄, 欄位 key, 參照鍵)：明細追溯與連回上層明細的欄位各有自己的判準，其他關係一視同仁
        var refs = new List<(ReferenceTarget Target, ReferenceRelation? Relation, long RecordId, string FieldKey, string Key)>();
        foreach (var (id, values) in rows)
            foreach (var f in fields)
                if (values.TryGetValue(f.Key, out var v) && v is { ValueKind: not JsonValueKind.Null } value
                    && ReferenceHandler.KeyOf(value) is { } key)
                    refs.Add((f.Config.RefTarget!, f.Config.Relation is ReferenceRelation.LineTrace or ReferenceRelation.Detail ? f.Config.Relation : null, id, f.Key, key));

        foreach (var group in refs.GroupBy(r => (r.Target, r.Relation)))
        {
            var keys = group.Select(r => r.Key).Distinct().ToList();
            var infos = group.Key.Target.Kind == ReferenceTarget.EntityKind
                ? await ResolveEntityAsync(group.Key.Target.Key, keys, ct)
                : group.Key.Relation == ReferenceRelation.LineTrace && !lineTraces
                    ? keys.ToDictionary(k => k, Restricted)
                    : await ResolveModuleAsync(group.Key.Target.Key, group.Key.Relation, keys, viewOf, ct);
            foreach (var r in group)
            {
                if (!result.TryGetValue(r.RecordId, out var map)) result[r.RecordId] = map = new();
                map[r.FieldKey] = infos[r.Key];
            }
        }
        return result;
    }

    private static ReferenceInfo Restricted(string key) => new(key, null, ReferenceInfo.Restricted);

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
    /// 目標是動態模組：模組不可讀、沒有讀取權或標題看不到時整組 Restricted；否則逐筆照關卡的狀態。
    /// 明細追溯（pb1 設計 D-17）的標題是「來源表頭標題 #列次 · 列標題」，列次見 <see cref="RecordAutoNumbers.LineNoOf(Module, VisibleRecord)"/>，
    /// 所以上一層的標題也要看得到；列或它的任一層上層已刪除是 Missing。來源是子表時「表頭」是上一層明細。
    /// 列與它們的上層各一次批次讀，都套同一個範圍（各層交集，逐層連回根表頭）。
    /// </summary>
    private async Task<Dictionary<string, ReferenceInfo>> ResolveModuleAsync(
        string moduleKey, ReferenceRelation? relation, List<string> keys, ViewOf viewOf, CancellationToken ct)
    {
        var lineTrace = relation == ReferenceRelation.LineTrace;
        var target = await modules.GetByKeyAsync(moduleKey, includeChildren: true, ct);
        if (!target.IsReadable() || lineTrace && !ModuleRelations.IsDetail(target!)
            || await viewOf(target!, relation) is not { TitleVisible: true } view || lineTrace && view.Parent is not { TitleVisible: true })
            return keys.ToDictionary(k => k, Restricted);

        var found = await view.ByIdsAsync(keys.Select(IdOf).OfType<long>().ToList(), ct);
        var parents = lineTrace
            ? await view.Parent!.ByIdsAsync(found.Values.Select(f => f.Record?.ParentId).OfType<long>().ToList(), ct)
            : new Dictionary<long, RecordLookup>();
        return keys.ToDictionary(k => k, k =>
        {
            if (IdOf(k) is not { } id) return new ReferenceInfo(k, null, ReferenceInfo.Missing);
            var hit = found[id];
            if (hit.Record is not { } row) return new ReferenceInfo(k, null, StateOf(hit.State));
            if (!lineTrace) return new ReferenceInfo(k, row.Title, ReferenceInfo.Ok);
            if (row.ParentId is not { } parentId) return new ReferenceInfo(k, null, ReferenceInfo.Missing);
            var parent = parents[parentId];
            return parent.Record is { } header
                ? new ReferenceInfo(k, $"{header.Title} #{RecordAutoNumbers.LineNoOf(target!, row)} · {row.Title}", ReferenceInfo.Ok)
                : new ReferenceInfo(k, null, StateOf(parent.State));
        });

        static long? IdOf(string key) => long.TryParse(key, out var id) ? id : null;
        static string StateOf(LookupState state) => state == LookupState.Restricted ? ReferenceInfo.Restricted : ReferenceInfo.Missing;
    }
}
