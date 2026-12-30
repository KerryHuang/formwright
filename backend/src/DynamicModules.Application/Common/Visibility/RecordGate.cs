using System.Globalization;
using DynamicModules.Application.Common.Security;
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
}

public enum LookupState { Visible, Restricted, Missing }

/// <summary>以 id 查的結果；只有 <see cref="LookupState.Visible"/> 有記錄。</summary>
public sealed record RecordLookup(LookupState State, VisibleRecord? Record);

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

    private Task<IModuleView?> OpenAsync(Module module, bool forMessage, CancellationToken ct) =>
        reader.ReadAsync<IModuleView>(forMessage, async () =>
        {
            // 呼叫端給的模組可能沒載入欄位：分不出是不是明細，重新載入，不拿它直接當表頭授權
            if (module.Blocks.Count == 0 && await modules.GetByIdAsync(module.Id, includeChildren: true, ct) is { } loaded) module = loaded;
            if (!module.IsReadable()) return null;
            if (await DetailChain.OfAsync(module, async k => await modules.GetByKeyAsync(k, includeChildren: true, ct) is { } m && m.IsReadable() ? m : null)
                is not { } chain) return null;
            return await chain.AuthorizeAsync(
                async m => (await guard.AuthorizeAsync(m, PermissionAction.Read, ct)).Permissions,
                async (parent, m) => (await guard.AuthorizeDetailAsync(parent, m, PermissionAction.Read, ct)).Permissions) is { } layers
                ? new ModuleView(chain, layers, records) : null;
        });
}

internal sealed class ModuleView : IModuleView
{
    private readonly IRecordRepository _records;
    private readonly RecordScope _scope;
    private readonly RecordScope _scopeWithDeletedParents;
    private readonly HashSet<long> _visible;
    private readonly long? _parentLinkId;

    public ModuleView(DetailChain chain, IReadOnlyList<EffectivePermissions> layers, IRecordRepository records)
    {
        _records = records;
        Module = chain.Target;
        var combined = DetailChain.Combined(layers);
        _scope = chain.OnTarget(combined);
        _scopeWithDeletedParents = chain.OnTarget(combined, allowDeletedParent: true);
        Unrestricted = combined.IsAll;
        var visible = Module.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active && layers[^1].CanSee(f)).ToList();
        _visible = visible.Select(f => f.Id).ToHashSet();
        VisibleKeys = visible.Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
        TitleVisible = Module.TitleVisibleTo(layers[^1]);
        StatusVisible = chain.Root.Workflow is { } wf
            && chain.Root.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == wf.StatusFieldId) is { } status && layers[0].CanSee(status);
        _parentLinkId = ModuleRelations.DetailFieldOf(Module)?.Id;
    }

    public Module Module { get; }
    public bool TitleVisible { get; }
    public bool StatusVisible { get; }
    public bool Unrestricted { get; }
    public IReadOnlySet<string> VisibleKeys { get; }

    public bool CanSee(Field field) => _visible.Contains(field.Id);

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
        if (refField.Id != _parentLinkId && !CanSee(refField)) return new VisibleRows([], true);
        var found = await _records.ListByRefInScopeAsync(refField.Id, refId.ToString(CultureInfo.InvariantCulture), _scope, ct);
        return new VisibleRows(found.Rows.Where(r => r.ModuleId == Module.Id).Select(r => new VisibleRecord(this, r)).ToList(), found.AnyOutside);
    }
}
