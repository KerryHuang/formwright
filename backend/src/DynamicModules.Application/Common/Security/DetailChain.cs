using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Common.Security;

/// <summary>
/// 一個模組往上到根表頭的各層（#539 修正第三輪）：<see cref="Layers"/> 由根表頭（不是明細）往下到目標，目標不是明細時只有它自己一層。
/// 讀者拿明細或子表列的值回應時，授權取自根表頭、範圍以根表頭表達，再經每一層的明細欄位逐層套回目標（<see cref="OnTarget"/>）：
/// 每一層的上層記錄都要屬於預期模組、未刪除，根表頭還要在範圍內。只查一層會讓中間明細代替根表頭判斷範圍。
/// </summary>
public sealed class DetailChain
{
    /// <summary>層數上限：守衛只支援表頭 → 明細 → 子表（<see cref="IDynamicAccessGuard.AuthorizeDetailAsync"/>），更深的一律不成立（fail closed）。</summary>
    public const int MaxLayers = 3;

    private DetailChain(IReadOnlyList<Module> layers) => Layers = layers;

    public IReadOnlyList<Module> Layers { get; }

    public Module Root => Layers[0];

    public Module Target => Layers[^1];

    public bool IsDetail => Layers.Count > 1;

    /// <summary>
    /// 往上找各層；<paramref name="parentOf"/> 依模組鍵載入上層（呼叫端決定停用、唯讀的上層算不算，回 null 就整條不成立）。
    /// 找不到上層或超過 <see cref="MaxLayers"/> 層回 null。
    /// </summary>
    public static async Task<DetailChain?> OfAsync(Module target, Func<string, Task<Module?>> parentOf)
    {
        var layers = new List<Module> { target };
        while (ModuleRelations.ParentKeyOf(layers[0]) is { } key)
        {
            if (layers.Count >= MaxLayers || await parentOf(key) is not { } parent) return null;
            layers.Insert(0, parent);
        }
        return new DetailChain(layers);
    }

    /// <summary>以根表頭表達的範圍套到第 <paramref name="layer"/> 層（0 是根表頭）：逐層經明細欄位回到上一層。</summary>
    public RecordScope At(int layer, RecordScope root, bool allowDeletedParent = false)
    {
        var scope = root;
        for (var i = 1; i <= layer; i++) scope = scope.UnderParent(ModuleRelations.DetailFieldOf(Layers[i])!, allowDeletedParent);
        return scope;
    }

    /// <summary>同 <see cref="At"/>，套到目標那一層。</summary>
    public RecordScope OnTarget(RecordScope root, bool allowDeletedParent = false) => At(Layers.Count - 1, root, allowDeletedParent);

    /// <summary>
    /// 逐層授權：根表頭用 <paramref name="rootAccess"/>，其下每一層用 <paramref name="detailAccess"/>（上一層, 這一層）；任一層讀不到回 null。
    /// 回各層權限（順序同 <see cref="Layers"/>），欄位遮罩用各層自己的；資料範圍都以根表頭表達，交集見 <see cref="Combined"/>。
    /// </summary>
    public async Task<IReadOnlyList<EffectivePermissions>?> AuthorizeAsync(
        Func<Module, Task<EffectivePermissions?>> rootAccess, Func<Module, Module, Task<EffectivePermissions?>> detailAccess)
    {
        var result = new List<EffectivePermissions>();
        for (var i = 0; i < Layers.Count; i++)
        {
            if ((i == 0 ? await rootAccess(Layers[0]) : await detailAccess(Layers[i - 1], Layers[i])) is not { } perms) return null;
            result.Add(perms);
        }
        return result;
    }

    /// <summary>各層權限的資料範圍交集（都以根表頭表達）；各層通常是同一個範圍，相同的子句只留一份。</summary>
    public static RecordScope Combined(IEnumerable<EffectivePermissions> layers) =>
        layers.Aggregate(RecordScope.All, (scope, p) => scope.And(p.Records));

    /// <summary>
    /// 直接查目標模組的列時套的範圍（查表、預設值鏈、報表子模組）：逐層連回未刪除、在範圍內的根表頭；只看建立者的範圍另外要求列自己的建立者也符合。
    /// 這些路徑本來就比對列自己的建立者，加上連回表頭不能反而放寬；正式寫入的明細沿用表頭的建立者，只有直接改資料庫才會不同。
    /// </summary>
    public RecordScope RowsOf(IReadOnlyList<EffectivePermissions> layers)
    {
        var rows = OnTarget(Combined(layers));
        var own = layers[^1].Records;
        return IsDetail && own.Clauses.All(c => c.All(t => t is OwnerIn)) ? rows.And(own) : rows;
    }

    /// <summary>
    /// 目前使用者以 <paramref name="action"/> 讀 <paramref name="target"/>（#547）：載入到根表頭的各層（上層要可讀）、逐層授權。
    /// 任一層不存在、停用或沒有權限回 null（fail closed）。讀者關卡、查表、預設值鏈與報表目錄共用這一份。
    /// </summary>
    public static async Task<DetailAccess?> AuthorizedAsync(
        Module target, IModuleRepository modules, IDynamicAccessGuard guard, PermissionAction action, CancellationToken ct)
    {
        if (await OfAsync(target, async k => await modules.GetByKeyAsync(k, includeChildren: true, ct) is { } m && m.IsReadable() ? m : null) is not { } chain)
            return null;
        return await chain.AuthorizeAsync(
            async m => (await guard.AuthorizeAsync(m, action, ct)).Permissions,
            async (parent, m) => (await guard.AuthorizeDetailAsync(parent, m, action, ct)).Permissions) is { } layers
            ? new DetailAccess(chain, layers) : null;
    }

    /// <summary>
    /// 匯出、列印時給人看的參照標題用（vg1 U4）：每一層都要讀得到；同時有列印匯出權時，範圍與欄位取兩個動作的交集（<see cref="EffectivePermissions.Within"/>），
    /// 標題才不會帶出列印匯出範圍外的記錄。目標模組完全沒有列印匯出權時只看讀取：能讀單據、能匯出單據的人，單據上的品項、幣別照舊印得出來。
    /// </summary>
    public static async Task<DetailAccess?> AuthorizedForExportAsync(Module target, IModuleRepository modules, IDynamicAccessGuard guard, CancellationToken ct)
    {
        if (await OfAsync(target, async k => await modules.GetByKeyAsync(k, includeChildren: true, ct) is { } m && m.IsReadable() ? m : null) is not { } chain)
            return null;
        var layers = new List<(EffectivePermissions Read, EffectivePermissions? Export)>();
        for (var i = 0; i < chain.Layers.Count; i++)
        {
            var (read, export) = await guard.AuthorizeReadAndExportAsync(i == 0 ? null : chain.Layers[i - 1], chain.Layers[i], ct);
            if (read is null) return null;
            layers.Add((read, export));
        }
        return new DetailAccess(chain, layers.Select(l => ReadForExport(l.Read, l.Export)).ToList());
    }

    /// <summary>有列印匯出權時取交集，沒有時只看讀取（<see cref="AuthorizedForExportAsync"/>）。</summary>
    public static EffectivePermissions ReadForExport(EffectivePermissions read, EffectivePermissions? export) => export is null ? read : read.Within(export);
}

/// <summary>逐層授權過的一條（<see cref="DetailChain.AuthorizedAsync"/>）：欄位看目標那一層，列的範圍逐層連回未刪除的根表頭。</summary>
/// <param name="Own">一般參照指向明細時，明細模組自己的授權：列與欄位都和整條鏈取交集。明細追溯只看鏈，是 null。</param>
public sealed record DetailAccess(DetailChain Chain, IReadOnlyList<EffectivePermissions> Layers, EffectivePermissions? Own = null)
{
    /// <summary>目標那一層的權限（動作與欄位）。它的 <see cref="EffectivePermissions.Records"/> 以根表頭表達，套在列上要用 <see cref="Rows"/>。</summary>
    public EffectivePermissions Perms => Own is null ? Layers[^1] : Layers[^1].Within(Own);

    /// <summary>套在目標記錄上的範圍（<see cref="DetailChain.RowsOf"/>）；目標是表頭時就是它自己的範圍。</summary>
    public RecordScope Rows => Own is null ? Chain.RowsOf(Layers) : Chain.OnTarget(DetailChain.Combined(Layers)).And(Own.Records);
}
