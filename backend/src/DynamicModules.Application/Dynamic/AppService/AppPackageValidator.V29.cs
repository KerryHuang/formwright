using DynamicModules.Application.Dynamic.TemplateService.Data;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 29（v1，階段 5 設計 §6.6）：檢視的 display 與 board（記錄看板）；28 以下帶了整份拒絕。形狀與引用由 TemplateValidator 檢查。
public static partial class AppPackageValidator
{
    public const int BoardViewFormatVersion = 29;

    private static void BoardViewKeys(string at, TemplateView v, int formatVersion, List<string> errors)
    {
        if (formatVersion >= BoardViewFormatVersion) return;
        if (v.Display is not null) errors.Add($"{at}.views: formatVersion {BoardViewFormatVersion} 才支援 display");
        if (v.Board is not null) errors.Add($"{at}.views: formatVersion {BoardViewFormatVersion} 才支援 board");
    }
}
