using System.Globalization;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Common.Visibility;

/// <summary>
/// 讀者關卡（vg1 設計 §5.2）：記錄的值與標題要給人看，一律從這裡拿。讀者是原操作者（<see cref="ReaderContext"/>），
/// 讀不到權限輸入、沒有 Read、模組不可讀、身分不明都是 null（fail closed）。執行端照舊直接用 repository。
/// </summary>
public interface IRecordGate
{
    /// <summary>給讀者看資料用。</summary>
    Task<IModuleView?> OpenAsync(Module module, CancellationToken ct);

    /// <summary>組訊息用；和 <see cref="OpenAsync"/> 只差在排程的內部執行回完整可見的視圖。</summary>
    Task<IModuleView?> OpenForMessageAsync(Module module, CancellationToken ct);

    /// <summary>組訊息用：以手上的記錄定位，重新以讀者的範圍讀一次；範圍外、已刪除、讀不到都是 null。明細列一樣適用。</summary>
    /// <param name="includeDeleted">這次寫入剛軟刪的記錄也算看得到（後盾要說明的就是這筆刪除），上層同時已刪除也算，範圍照查；分不出是不是這次刪的，id 必須來自本次寫入日誌。其他地方一律用預設值。</param>
    Task<VisibleRecord?> SeeForMessageAsync(Module module, Record located, CancellationToken ct, bool includeDeleted = false);

    /// <summary>
    /// 以 id 進入的定位（#15）：記錄存在、未刪除、模組可讀、是表頭；否則 null，呼叫端回和不存在相同的 404。不看權限，
    /// 交出的只是定位，值要再經 <see cref="IModuleView.ReadAsync"/>。只要「看得到這筆」就用 <see cref="FindAsync"/>。
    /// </summary>
    Task<LocatedRecord?> LocateAsync(long recordId, CancellationToken ct);

    /// <summary>讀者看得到的這筆表頭（Read 且在範圍內）；不存在、已刪除、是明細、沒有 Read、範圍外都是 null，分不出哪一種。</summary>
    Task<VisibleRecord?> FindAsync(long recordId, CancellationToken ct);

    /// <summary>
    /// 呼叫端已取得的表頭權限（要回 403 的讀取、讀取與列印匯出的交集、簽核人對一筆的臨時讀取）建的視圖；範圍取自 <paramref name="perms"/>。
    /// 明細模組要從表頭的視圖往下開（<see cref="IModuleView.Child"/>），直接傳進來一筆都讀不到。
    /// </summary>
    IModuleView With(Module header, EffectivePermissions perms);

    /// <summary>
    /// 寫入者剛寫的這筆，組新增、修改的回應用：欄位照 <paramref name="perms"/>（寫入者自己這個動作的權限）遮蔽，
    /// 不查範圍——寫入前已判過，值是同一個交易裡剛寫、可能還沒存檔的。子層視圖讀到的也是這次寫的列。
    /// </summary>
    VisibleRecord Written(Module header, EffectivePermissions perms, Record record);
}

/// <summary>讀者對一個模組的視圖：明細模組已逐層授權到根表頭，範圍取交集並逐層連回未刪除的根表頭。</summary>
public interface IModuleView
{
    Module Module { get; }

    /// <summary>欄位屬於這個模組、啟用中、而且沒對讀者隱藏。</summary>
    bool CanSee(Field field);

    bool TitleVisible { get; }

    /// <summary>根表頭的流程狀態欄位看得到；沒有流程為 false。</summary>
    bool StatusVisible { get; }

    /// <summary>資料範圍不限。</summary>
    bool Unrestricted { get; }

    Task<IReadOnlyDictionary<long, RecordLookup>> ByIdsAsync(IReadOnlyCollection<long> ids, CancellationToken ct);

    /// <summary>
    /// 讀者範圍內的記錄，已刪除的也回（階段 5 v3 已刪除記錄：回收區清單、預覽與還原的原因）；上層同時已刪除也算，範圍照查。查不到的不在結果裡。
    /// </summary>
    Task<IReadOnlyDictionary<long, VisibleRecord>> ByIdsWithDeletedAsync(IReadOnlyCollection<long> ids, CancellationToken ct);

    /// <summary>
    /// 參照欄位指向 <paramref name="refId"/> 的列。參照欄位讀者看不到時不能拿來查（列數就會透露值），當成有列在範圍外；
    /// 例外是明細指向表頭的關係欄位（結構，不是資料）。
    /// </summary>
    Task<VisibleRows> ByRefAsync(Field refField, long refId, CancellationToken ct);

    /// <summary>定位到的這筆在範圍內時回範圍判斷那一次查詢讀到的值；範圍不限時直接用定位那次讀到的（#539）。</summary>
    Task<VisibleRecord?> ReadAsync(LocatedRecord located, CancellationToken ct);

    /// <summary>簽核臨時讀取放行後用（#539）：重讀一次，版本和定位時相同才回；授權判斷前後版本變了回 null。</summary>
    Task<VisibleRecord?> SameVersionAsync(LocatedRecord located, CancellationToken ct);

    /// <summary>整份回應組好之後再確認（#539）：仍未刪除、仍在範圍內，<paramref name="sameVersion"/> 時版本也要相同。</summary>
    Task<bool> StillReadableAsync(VisibleRecord output, bool sameVersion, CancellationToken ct);

    /// <summary>擴充模組：掛在 <paramref name="hostKey"/> 上、讀者看得到的那筆。</summary>
    Task<VisibleRecord?> ByHostAsync(string hostKey, CancellationToken ct);

    /// <summary>一頁記錄。查詢的模組必須就是這個視圖的模組；不論查詢自己帶什麼範圍，一律再套上視圖的範圍。</summary>
    Task<VisiblePage> PageAsync(RecordQuery query, CancellationToken ct);

    /// <summary>參照欄位指向 <paramref name="refId"/> 的一頁記錄（反向關聯）；欄位看不到時是空的。</summary>
    Task<VisiblePage> ByRefPageAsync(Field refField, long refId, int page, int size, CancellationToken ct);

    /// <summary>依欄位值分組的筆數（看板的欄），範圍同 <see cref="PageAsync"/>；分組欄位看不到時沒有任何組。</summary>
    Task<IReadOnlyList<GroupCount>> GroupCountAsync(RecordQuery query, Field groupBy, CancellationToken ct);

    /// <summary>這批資料目前的版本指紋，範圍同 <see cref="PageAsync"/>。</summary>
    Task<RecordSetVersion> VersionAsync(RecordQuery query, CancellationToken ct);

    /// <summary>這筆（可以是已刪除的）在不在範圍內；範圍不限時不查。只回能不能，不交出值。</summary>
    Task<bool> InScopeAsync(LocatedRecord located, CancellationToken ct);

    /// <summary>這些 id 裡在範圍內的；只回 id。</summary>
    Task<IReadOnlySet<long>> InScopeIdsAsync(IReadOnlyCollection<long> ids, CancellationToken ct);

    /// <summary>
    /// 下一層明細模組的視圖：欄位照 <paramref name="perms"/>（守衛對這一層的授權，動作與範圍取自根表頭），
    /// 列經明細欄位逐層連回這個視圖的範圍。模組不是這一層的明細時丟例外。
    /// </summary>
    IModuleView Child(Module child, EffectivePermissions perms);

    /// <summary>明細視圖用：這些上層列底下的列，歸屬照索引；上層一次給齊，查詢次數不隨上層列數成長（#589）。</summary>
    Task<VisibleChildren> ByParentsAsync(IReadOnlyCollection<long> parentIds, CancellationToken ct);
}

public enum LookupState { Visible, Restricted, Missing }

/// <summary>以 id 查的結果；只有 <see cref="LookupState.Visible"/> 有記錄。</summary>
public sealed record RecordLookup(LookupState State, VisibleRecord? Record);

/// <summary>一頁看得到的記錄與總筆數。</summary>
public sealed record VisiblePage(IReadOnlyList<VisibleRecord> Rows, int Total);

/// <summary>看得到的明細列與它所屬的上層列；<see cref="AnyOutside"/> 同 <see cref="VisibleRows"/>。</summary>
public sealed record VisibleChildren(IReadOnlyList<VisibleChild> Rows, bool AnyOutside);

public sealed record VisibleChild(long ParentId, VisibleRecord Row);

/// <summary>看得到的列；<see cref="AnyOutside"/> 表示查詢當下有列不在範圍內，呼叫端要當成讀不到，不能當成真的沒有列。</summary>
public sealed record VisibleRows(IReadOnlyList<VisibleRecord> Rows, bool AnyOutside);

public sealed class RecordGate(IModuleRepository modules, IRecordRepository records, IDynamicAccessGuard guard, ReaderContext reader) : IRecordGate
{
    public Task<IModuleView?> OpenAsync(Module module, CancellationToken ct) => OpenAsync(module, false, ct);

    public Task<IModuleView?> OpenForMessageAsync(Module module, CancellationToken ct) => OpenAsync(module, true, ct);

    public async Task<VisibleRecord?> SeeForMessageAsync(Module module, Record located, CancellationToken ct, bool includeDeleted = false)
    {
        if (located.ModuleId != module.Id || await OpenForMessageAsync(module, ct) is not ModuleView view) return null;
        return await view.OneAsync(located.Id, includeDeleted, ct);
    }

    public async Task<LocatedRecord?> LocateAsync(long recordId, CancellationToken ct) =>
        await RecordReadGate.LoadAsync(recordId, records, modules, ct) is var (record, module) ? new LocatedRecord(module, record) : null;

    public async Task<VisibleRecord?> FindAsync(long recordId, CancellationToken ct) =>
        await LocateAsync(recordId, ct) is { } located && await OpenAsync(located.Module, ct) is ModuleView view
            ? await view.OneAsync(recordId, false, ct) : null;

    public IModuleView With(Module header, EffectivePermissions perms) => ModuleView.Of(header, perms, records, written: false);

    public VisibleRecord Written(Module header, EffectivePermissions perms, Record record) =>
        record.ModuleId == header.Id ? new VisibleRecord(ModuleView.Of(header, perms, records, written: true), record)
            : throw new InvalidOperationException($"記錄 {record.Id} 不屬於模組 {header.Key}");

    private Task<IModuleView?> OpenAsync(Module module, bool forMessage, CancellationToken ct) =>
        reader.ReadAsync<IModuleView>(forMessage, async () =>
        {
            // 呼叫端給的模組可能沒載入欄位：分不出是不是明細，重新載入，不拿它直接當表頭授權
            if (module.Blocks.Count == 0 && await modules.GetByIdAsync(module.Id, includeChildren: true, ct) is { } loaded) module = loaded;
            if (!module.IsReadable()) return null;
            return await DetailChain.AuthorizedAsync(module, modules, guard, PermissionAction.Read, ct) is { } access
                ? new ModuleView(access.Chain, access.Layers, records) : null;
        });
}

internal sealed class ModuleView : IModuleView
{
    private readonly IRecordRepository _records;
    /// <summary>以根表頭表達的範圍，與從根表頭往下到這個模組的各層明細欄位；<see cref="_scope"/> 由兩者算出，開下一層時重算。</summary>
    private readonly RecordScope _root;
    private readonly IReadOnlyList<Field> _links;
    private readonly RecordScope _scope;
    private readonly RecordScope _scopeWithDeletedParents;
    private readonly HashSet<long> _visible;
    private readonly Field? _parentLink;
    /// <summary>寫入者剛寫的內容（<see cref="IRecordGate.Written"/>）：不套範圍。</summary>
    private readonly bool _written;

    public ModuleView(DetailChain chain, IReadOnlyList<EffectivePermissions> layers, IRecordRepository records)
        : this(chain.Target, layers[^1], DetailChain.Combined(layers), chain.Layers.Skip(1).Select(m => ModuleRelations.DetailFieldOf(m)!).ToList(),
            SeesStatus(chain.Root, layers[0]), records, false) { }

    private ModuleView(Module module, EffectivePermissions perms, RecordScope root, IReadOnlyList<Field> links, bool statusVisible,
        IRecordRepository records, bool written)
    {
        (_records, _root, _links, _written) = (records, root, links, written);
        _scope = links.Aggregate(root, (scope, link) => scope.UnderParent(link));
        _scopeWithDeletedParents = links.Aggregate(root, (scope, link) => scope.UnderParent(link, allowDeletedParent: true));
        (Module, Perms, Unrestricted, StatusVisible) = (module, perms, root.IsAll, statusVisible);
        var visible = Module.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active && perms.CanSee(f)).ToList();
        _visible = visible.Select(f => f.Id).ToHashSet();
        VisibleKeys = visible.Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
        TitleVisible = Module.TitleVisibleTo(perms);
        _parentLink = ModuleRelations.DetailFieldOf(Module);
    }

    /// <summary>呼叫端已授權的表頭；傳明細模組進來範圍是空的（<see cref="RecordScopeCheck.HeaderScope"/>）。</summary>
    public static ModuleView Of(Module header, EffectivePermissions perms, IRecordRepository records, bool written) =>
        new(header, perms, perms.HeaderScope(header), [], SeesStatus(header, perms), records, written);

    private static bool SeesStatus(Module root, EffectivePermissions perms) =>
        root.Workflow is { } wf && root.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == wf.StatusFieldId) is { } status && perms.CanSee(status);

    public Module Module { get; }
    /// <summary>這個模組的有效權限；只給組回應的地方用（<see cref="VisibleRecord.SourceRow"/>）。</summary>
    public EffectivePermissions Perms { get; }
    public bool TitleVisible { get; }
    public bool StatusVisible { get; }
    public bool Unrestricted { get; }
    public IReadOnlySet<string> VisibleKeys { get; }

    public bool CanSee(Field field) => _visible.Contains(field.Id);

    internal bool Covers(ModuleView other) => Module.Id == other.Module.Id && _scope.Canonical() == other._scope.Canonical();

    internal async Task<VisibleRecord?> OneAsync(long id, bool includeDeleted, CancellationToken ct)
    {
        var row = await FindAsync(_scope);
        // 上層同一次一起刪（刪明細列連帶刪子表列）時照樣說明；只限這筆本身也已刪除，資料範圍照查
        if (row is null && includeDeleted) row = await FindAsync(_scopeWithDeletedParents) is { DeleteFlag: true } gone ? gone : null;
        return row is not null && (includeDeleted || !row.DeleteFlag) ? new VisibleRecord(this, row) : null;

        async Task<Record?> FindAsync(RecordScope scope) => (await _records.ListInScopeAsync(Module.Id, [id], scope, ct)).FirstOrDefault(r => r.Id == id);
    }

    public async Task<IReadOnlyDictionary<long, RecordLookup>> ByIdsAsync(IReadOnlyCollection<long> ids, CancellationToken ct)
    {
        var wanted = ids.Distinct().ToList();
        var seen = wanted.Count == 0 ? [] : (await _records.ListInScopeAsync(Module.Id, wanted, _scope, ct)).ToDictionary(r => r.Id);
        var rest = wanted.Where(id => !seen.ContainsKey(id)).ToList();
        var outside = rest.Count == 0 ? [] : (await _records.ListExistingAsync(Module.Id, rest, ct)).Select(s => s.Id).ToHashSet();
        return wanted.ToDictionary(id => id, id =>
            seen.TryGetValue(id, out var row) && !row.DeleteFlag ? new RecordLookup(LookupState.Visible, new VisibleRecord(this, row))
            : new RecordLookup(outside.Contains(id) ? LookupState.Restricted : LookupState.Missing, null));
    }

    public async Task<IReadOnlyDictionary<long, VisibleRecord>> ByIdsWithDeletedAsync(IReadOnlyCollection<long> ids, CancellationToken ct) =>
        ids.Count == 0 ? new Dictionary<long, VisibleRecord>()
            : (await _records.ListInScopeAsync(Module.Id, ids.Distinct().ToList(), _scopeWithDeletedParents, ct)).ToDictionary(r => r.Id, r => new VisibleRecord(this, r));

    public async Task<VisibleRows> ByRefAsync(Field refField, long refId, CancellationToken ct)
    {
        if (refField.Id != _parentLink?.Id && !CanSee(refField)) return new VisibleRows([], true);
        var found = await _records.ListByRefInScopeAsync(refField.Id, refId.ToString(CultureInfo.InvariantCulture), _scope, ct);
        return new VisibleRows(found.Rows.Where(r => r.ModuleId == Module.Id).Select(r => new VisibleRecord(this, r)).ToList(), found.AnyOutside);
    }

    public async Task<VisibleRecord?> ReadAsync(LocatedRecord located, CancellationToken ct) =>
        located.Module.Id == Module.Id && await _records.ReadInScopeAsync(_scope, located.SourceRow, ct) is { } seen ? new VisibleRecord(this, seen) : null;

    public async Task<VisibleRecord?> SameVersionAsync(LocatedRecord located, CancellationToken ct) =>
        located.Module.Id == Module.Id && await _records.SameVersionAsync(located.SourceRow, ct) is { } current ? new VisibleRecord(this, current) : null;

    public async Task<bool> StillReadableAsync(VisibleRecord output, bool sameVersion, CancellationToken ct) =>
        output.ModuleId == Module.Id && await _records.StillReadableAsync(output.SourceRow, _scope, sameVersion, ct);

    public async Task<VisibleRecord?> ByHostAsync(string hostKey, CancellationToken ct) =>
        await _records.GetByHostAsync(Module.Id, hostKey, ct) is { } located ? await ReadAsync(new LocatedRecord(Module, located), ct) : null;

    /// <summary>查詢套上視圖的範圍；查詢別的模組就是程式錯誤，不猜。</summary>
    private RecordQuery Bound(RecordQuery query) => query.ModuleId == Module.Id
        ? query with { Scope = (query.Scope ?? RecordScope.All).And(_scope) }
        : throw new InvalidOperationException($"查詢的模組不是 {Module.Key}");

    public async Task<VisiblePage> PageAsync(RecordQuery query, CancellationToken ct)
    {
        var (items, total) = await _records.QueryAsync(Bound(query), ct);
        return new VisiblePage(items.Select(r => new VisibleRecord(this, r)).ToList(), total);
    }

    public async Task<VisiblePage> ByRefPageAsync(Field refField, long refId, int page, int size, CancellationToken ct)
    {
        if (!CanSee(refField)) return new VisiblePage([], 0);
        var (items, total) = await _records.QueryByRefAsync(refField.Id, refId.ToString(CultureInfo.InvariantCulture), _scope, page, size, ct);
        return new VisiblePage(items.Select(r => new VisibleRecord(this, r)).ToList(), total);
    }

    public async Task<IReadOnlyList<GroupCount>> GroupCountAsync(RecordQuery query, Field groupBy, CancellationToken ct) =>
        CanSee(groupBy) ? await _records.GroupCountAsync(Bound(query), groupBy, ct) : [];

    public Task<RecordSetVersion> VersionAsync(RecordQuery query, CancellationToken ct) => _records.VersionAsync(Bound(query), ct);

    public async Task<bool> InScopeAsync(LocatedRecord located, CancellationToken ct) =>
        located.Module.Id == Module.Id && await _records.InScopeAsync(_scope, Module.Id, located.Id, ct);

    public Task<IReadOnlySet<long>> InScopeIdsAsync(IReadOnlyCollection<long> ids, CancellationToken ct) =>
        _records.ListVisibleIdsAsync(Module.Id, ids, _scope, ct);

    public IModuleView Child(Module child, EffectivePermissions perms)
    {
        if (ModuleRelations.DetailFieldOf(child) is not { } link || ModuleRelations.ParentKeyOf(child) != Module.Key)
            throw new InvalidOperationException($"{child.Key} 不是 {Module.Key} 的明細");
        // 這一層是另外授權的：讀取途中管理員收窄了資料範圍，新範圍要和上層的一起成立，不能照上層開視圖時的舊範圍輸出明細
        return new ModuleView(child, perms, _root.And(perms.Records), [.. _links, link], StatusVisible, _records, _written);
    }

    public async Task<VisibleChildren> ByParentsAsync(IReadOnlyCollection<long> parentIds, CancellationToken ct)
    {
        if (_parentLink is not { } link) throw new InvalidOperationException($"{Module.Key} 不是明細");
        var keys = parentIds.Select(id => id.ToString(CultureInfo.InvariantCulture)).ToList();
        // 單一上層用單鍵查詢
        var found = keys switch
        {
            [var only] when _written => new ScopedMatches(Under(only, await _records.ListByRefAsync(link.Id, only, ct)), false),
            _ when _written => new ScopedMatches(await _records.ListByRefKeyMatchesAsync(link.Id, keys, ct), false),
            [var only] => await _records.ListByRefInScopeAsync(link.Id, only, _scope, ct) is var one ? new ScopedMatches(Under(only, one.Rows), one.AnyOutside) : null!,
            _ => await _records.ListByRefKeysInScopeAsync(link.Id, keys, _scope, ct),
        };
        return new VisibleChildren(found.Matches.Select(m => new VisibleChild(long.Parse(m.RefKey, CultureInfo.InvariantCulture), new VisibleRecord(this, m.Record))).ToList(),
            found.AnyOutside);

        static List<RefMatch> Under(string key, IReadOnlyList<Record> rows) => rows.Select(r => new RefMatch(r, key)).ToList();
    }
}
