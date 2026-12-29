using System.Text.Json.Serialization;
using DynamicModules.Application.Dynamic.BrandService;

namespace DynamicModules.Application.Dynamic.ThemeService.Data;

/// <summary>全站外觀預設；<paramref name="SiteName"/> 是公司名稱（登入頁、頁首、寄信、列印），<paramref name="Brand"/> 是客戶 Logo 與主色，沒設為 null。</summary>
public record ThemeDefaultsResponse(string Mode, string Style, string? SiteName = null, BrandResponse? Brand = null);

/// <summary>Mode、Style 是個人設定，null 代表跟隨全站預設；Program 全域略過 null，這裡要明確保留。</summary>
public record MeThemeResponse(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Mode,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Style,
    string EffectiveMode, string EffectiveStyle, string DefaultMode, string DefaultStyle, bool CanSave,
    string? SiteName = null, BrandResponse? Brand = null);
