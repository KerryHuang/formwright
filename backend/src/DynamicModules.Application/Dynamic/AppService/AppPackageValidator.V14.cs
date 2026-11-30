using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.ConversionService;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 14（#184 轉換超轉容許）：一般與整合轉換的 lines.tolerancePercent（允許超轉比例）。13 以下帶了整份拒絕（TD-03），
// 範圍與設計器存檔共用 ConversionTolerance.IsValid 與同一句訊息（D-03）。
public static partial class AppPackageValidator
{
    private const int ToleranceFormatVersion = 14;

    private static void Format14Structure(AppPackageData p, List<string> errors)
    {
        void Check(AppConversion? c, string at)
        {
            if (c?.Lines?.TolerancePercent is not { } percent) return;
            if (p.FormatVersion < ToleranceFormatVersion)
                errors.Add($"{at}.lines.tolerancePercent: formatVersion {ToleranceFormatVersion} 才支援 lines.tolerancePercent");
            else if (!ConversionTolerance.IsValid(percent))
                errors.Add($"{at}.lines.tolerancePercent: {ConversionMessages.ToleranceOutOfRange}");
        }
        for (var i = 0; i < p.Conversions.Count; i++) Check(p.Conversions[i], $"conversions[{i}]");
        for (var i = 0; i < p.Integrations.Count; i++)
        {
            var list = p.Integrations[i]?.Conversions ?? [];
            for (var j = 0; j < list.Count; j++) Check(list[j], $"integrations[{i}].conversions[{j}]");
        }
    }
}
