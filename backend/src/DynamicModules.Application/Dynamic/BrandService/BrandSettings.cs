using System.Security.Cryptography;
using System.Text;
using DynamicModules.Domain.Branding;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.BrandService;

/// <summary>
/// 客戶的 Logo 與主色（階段 5 設計 §11）。<paramref name="Version"/> 隨 Logo 改變，前端放進圖片網址避開舊快取；
/// 是附件 id 的雜湊，不外露 id。
/// </summary>
public sealed record BrandResponse(bool HasLogoLight, bool HasLogoDark, string? PrimaryColor, string Version);

/// <summary>
/// 品牌設定的讀取。Logo 的檔案放附件儲存，id 記在 <see cref="SystemSetting"/>（附件沒有自己的資料表，「擁有者」就是誰引用它，
/// 風險 R-05），所以清孤兒附件時要把 <see cref="LogoFileIdsAsync"/> 算成被引用。
/// </summary>
public static class BrandSettings
{
    public const string Light = "light", Dark = "dark";

    /// <summary>只認這兩種；其他值回 null，不會組出別的設定鍵。</summary>
    public static string? LogoKey(string? variant) => variant switch
    {
        Light => SystemSetting.BrandLogoLight,
        Dark => SystemSetting.BrandLogoDark,
        _ => null,
    };

    /// <summary>都沒設時回 null，外觀的回應和沒有這個功能時一樣。</summary>
    public static async Task<BrandResponse?> ReadAsync(ISystemSettingRepository settings, CancellationToken ct)
    {
        var light = await settings.GetValueAsync(SystemSetting.BrandLogoLight, ct);
        var dark = await settings.GetValueAsync(SystemSetting.BrandLogoDark, ct);
        var color = BrandColor.Normalize(await settings.GetValueAsync(SystemSetting.BrandPrimaryColor, ct));
        return light is null && dark is null && color is null ? null : new(light is not null, dark is not null, color, Fingerprint($"{light}|{dark}"));
    }

    public static async Task<IReadOnlyList<string>> LogoFileIdsAsync(ISystemSettingRepository settings, CancellationToken ct) =>
        [.. new[] { await settings.GetValueAsync(SystemSetting.BrandLogoLight, ct), await settings.GetValueAsync(SystemSetting.BrandLogoDark, ct) }.OfType<string>()];

    /// <summary>附件 id 的不可逆短碼：給 ETag、版本與稽核用。</summary>
    public static string Fingerprint(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant()[..16];
}
