using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.AppService.Integrations;

/// <summary>
/// 登記的 id 指到的是不是它說的那個東西（#578）。<see cref="IntegrationRegistry.Read"/> 不查資料庫，只看得出 id 是正數、沒有重複；
/// 兩個 id 對調時兩份都完整，照著它讀會讀到別的模組的欄位，守衛就把「有連動」看成「沒有」。所以靠登記的 id 決定放不放行、刪哪一個的地方都要先問這裡。
/// <para>id 已經不在的不算指錯：客戶可以刪掉整合的欄位、轉換，也可以用同代號自建，那由各處原本的判斷處理。</para>
/// </summary>
public static class IntegrationIdentity
{
    /// <summary>有欄位的 id 實際上屬於別的模組。<paramref name="loaded"/>：手上已經載入的欄位，沒有的才查。</summary>
    public static async Task<bool> FieldsMisplacedAsync(
        App owner, IntegrationItems items, IModuleRepository modules, CancellationToken ct, IReadOnlyDictionary<long, Field>? loaded = null)
    {
        foreach (var group in items.Fields.GroupBy(f => f.Module))
        {
            var expected = owner.Modules.FirstOrDefault(m => m.Code == group.Key)?.ModuleId;
            var rest = group.Where(f => loaded?.TryGetValue(f.FieldId, out var known) != true || known!.ModuleId != expected).ToList();
            if (rest.Count == 0) continue;
            var own = expected is { } id && await modules.GetByIdAsync(id, includeChildren: true, ct) is { } module
                ? module.Blocks.SelectMany(b => b.Fields).Select(f => f.Id).ToHashSet() : [];
            foreach (var f in rest.Where(f => !own.Contains(f.FieldId)))
                if (await modules.GetByFieldIdAsync(f.FieldId, ct) is not null) return true;
        }
        return false;
    }

    /// <summary>開啟或最近一次升級時的套件原文裡，這個整合的宣告；沒有原文、或原文已經沒有這個整合回 null。只用來判斷歸屬，不拿來執行。</summary>
    public static async Task<AppIntegrationDecl?> PackagedAsync(IAppRepository apps, App app, string code, CancellationToken ct) =>
        await apps.GetBaselineAsync(app.Id, ct) is { } baseline
            ? AppJson.Parse(System.Text.Encoding.UTF8.GetBytes(baseline.PackageJson)).V2?.Integrations.FirstOrDefault(d => d.Code == code) : null;

    /// <summary>
    /// 宣告不可信的整合會不會宣告過這個自動動作或轉換：登記裡沒有它證明不了什麼，要套件原文裡這個整合沒有它、壞掉的宣告裡也找不到這個代號，才確定不是
    /// （積木包自己的、客戶自建的都照常用）。沒有套件原文可以對照時當成可能是。
    /// </summary>
    public static async Task<bool> MayDeclareAsync(
        IAppRepository apps, App app, string integration, Func<AppIntegrationDecl, IEnumerable<string>> codes, string key, CancellationToken ct) =>
        IntegrationRegistry.Mentions(app, key) || await PackagedAsync(apps, app, integration, ct) is not { } packaged || codes(packaged).Contains(key);

    /// <summary>
    /// 登記的轉換 id 指錯了，而不是客戶刪掉後用同代號自建（#179、#196）：自建的話，登記的那個已經不在，現在這個也一定比它新。
    /// </summary>
    public static bool ConversionMisplaced(IntegrationItems items, Conversion existing, IEnumerable<Conversion> all) =>
        items.Conversions.Contains(existing.Key) && items.ConversionIds.TryGetValue(existing.Key, out var known) && known != existing.Id
        && (known > existing.Id || all.Any(c => c.Id == known));
}
