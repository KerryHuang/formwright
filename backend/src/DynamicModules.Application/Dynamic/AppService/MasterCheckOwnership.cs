using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.AppService;

/// <summary>
/// 應用程式裝在共用主檔模組上的檢查屬於誰：檢查本身不記應用程式，以開啟基準（<see cref="AppBaseline"/>）裡宣告的代號認。
/// 匯出（擁有者帶走、主檔不帶）、刪除盤點與刪除共用這一份判斷；客戶自己在主檔上建的不在任何基準裡，照一般外部引用處理。
/// </summary>
public sealed class MasterCheckOwnership(IAppRepository apps, ICheckRepository checks, ISharedMasterRepository shared, AppPackageSource packages)
{
    /// <summary>這個應用程式裝在這些主檔模組上的檢查。</summary>
    public async Task<List<ModuleCheck>> OwnedAsync(long appId, IEnumerable<long> masterModuleIds, CancellationToken ct)
    {
        var candidates = await OnAsync(masterModuleIds, ct);
        if (candidates.Count == 0) return [];
        var codes = await DeclaredAsync(appId, ct);
        return candidates.Where(c => codes.Contains(c.Key)).ToList();
    }

    /// <summary>主檔模組上由使用它的應用程式裝的檢查代號：不屬於主檔。</summary>
    public async Task<HashSet<string>> ForeignKeysAsync(long masterAppId, IEnumerable<long> memberIds, CancellationToken ct)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        var candidates = await OnAsync(memberIds, ct);
        if (candidates.Count == 0) return result;
        var own = await DeclaredAsync(masterAppId, ct);
        candidates.RemoveAll(c => own.Contains(c.Key));
        if (candidates.Count == 0) return result;
        foreach (var user in (await shared.ListUsesAsync(ct)).Where(u => u.MasterAppId == masterAppId).Select(u => u.AppId).Distinct())
            result.UnionWith(await DeclaredAsync(user, ct));
        result.IntersectWith(candidates.Select(c => c.Key));
        return result;
    }

    private async Task<List<ModuleCheck>> OnAsync(IEnumerable<long> moduleIds, CancellationToken ct)
    {
        var ids = moduleIds.ToHashSet();
        return ids.Count == 0 ? [] : (await checks.ListAsync(ct)).Where(c => ids.Contains(c.ModuleId)).ToList();
    }

    private async Task<HashSet<string>> DeclaredAsync(long appId, CancellationToken ct) =>
        await apps.GetBaselineAsync(appId, ct) is { } row && (await packages.ReadAsync(row.PackageJson, ct)).Package is { } package
            ? package.Checks.Select(c => c.Code).ToHashSet(StringComparer.Ordinal) : [];
}
