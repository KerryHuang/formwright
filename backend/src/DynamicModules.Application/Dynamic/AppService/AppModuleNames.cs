using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.AppService;

public static class AppModuleNames
{
    /// <summary>模組 → 所屬積木包名稱，一次查完。一個模組只該屬於一個積木包；資料上對到多個時取 App.Id 最小的。</summary>
    public static async Task<Dictionary<long, I18nText>> ModuleNamesAsync(this IAppRepository apps, CancellationToken ct) =>
        (await apps.ListAsync(ct)).SelectMany(a => a.Modules.Select(am => (am.ModuleId, App: a)))
            .GroupBy(x => x.ModuleId).ToDictionary(g => g.Key, g => g.MinBy(x => x.App.Id).App.NameI18n);
}
