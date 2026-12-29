using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;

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

    /// <summary>各層權限的資料範圍交集（都以根表頭表達）。</summary>
    public static RecordScope Combined(IEnumerable<EffectivePermissions> layers) =>
        layers.Aggregate(RecordScope.All, (scope, p) => scope.And(p.Records));
}
