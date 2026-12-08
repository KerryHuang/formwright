using DynamicModules.Application.Dynamic.OpsService.Center;

namespace DynamicModules.WebAPI.Ops;

/// <summary>
/// 前端建置產出的資產清單（審查 M1 r2）：發行版把 <c>frontend/dist/spa</c> 放進 <c>wwwroot</c>（Dockerfile），
/// 這裡列 <c>wwwroot/assets</c> 第一層的 <c>.js</c>、<c>.mjs</c> 檔名。建置產物在行程存活期間不變，第一次用到時讀一次。
/// 沒有 wwwroot 或讀不到（開發模式、目錄權限）就是空集合：呼叫框一律不存。
/// </summary>
public sealed class ClientAssetCatalog(string? webRoot) : IClientAssetCatalog
{
    private readonly Lazy<IReadOnlySet<string>> files = new(() => Load(webRoot));

    public IReadOnlySet<string> Files => files.Value;

    private static IReadOnlySet<string> Load(string? webRoot)
    {
        if (string.IsNullOrEmpty(webRoot)) return new HashSet<string>();
        var dir = Path.Combine(webRoot, "assets");
        try
        {
            if (!Directory.Exists(dir)) return new HashSet<string>();
            return Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly)
                .Select(Path.GetFileName).OfType<string>()
                .Where(f => f.EndsWith(".js", StringComparison.Ordinal) || f.EndsWith(".mjs", StringComparison.Ordinal))
                .ToHashSet(StringComparer.Ordinal);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new HashSet<string>();
        }
    }
}
