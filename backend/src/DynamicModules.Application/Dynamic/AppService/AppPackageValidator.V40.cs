using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 40（s4p3，設計 §12.1）：轉換明細的 limit（K-09）、佔用效果的 locksSource 與 claim 的 inUseHint（K-10）。
// 39 以下帶了整份拒絕、40 起的值型別都在 AppJson.Format40Keys 依原始 JSON 檢查；這裡驗效果種類的搭配。
public static partial class AppPackageValidator
{
    public const int AllocationSourceFormatVersion = 40;

    private static void Format40Structure(AppPackageData p, List<string> errors)
    {
        var events = p.Events.Where(e => e is not null).Select(e => (At: $"events[{e.Code}]", Event: e))
            .Concat(p.Integrations.Where(g => g is not null).SelectMany(g => (g.Events ?? []).Where(e => e is not null).Select(e => (At: $"integrations[{g.Code}].events[{e.Code}]", Event: e))));
        foreach (var (at, e) in events)
            foreach (var fx in e.Effects.Where(x => x is not null))
            {
                var fat = $"{at}.effects[{fx.Code}]";
                if (fx.LocksSource is not null && fx.Kind is not (EventEffect.ClaimKind or EventEffect.ReleaseKind))
                    errors.Add($"{fat}.locksSource: 只能用在 claim、release 效果");
                if (fx.InUseHint is { } hint)
                {
                    if (fx.Kind != EventEffect.ClaimKind) errors.Add($"{fat}.inUseHint: 只能用在 claim 效果");
                    else if (hint.Values.Count == 0 || hint.Values.Values.Any(string.IsNullOrWhiteSpace)) errors.Add($"{fat}.inUseHint: 每個語系都要有文字");
                }
            }
        foreach (var c in p.Conversions.Where(c => c is not null).Concat(p.Integrations.Where(g => g is not null).SelectMany(g => g.Conversions ?? []).Where(c => c is not null)))
            if (c.Lines is { Limit: { } limit } && !ConversionLines.IsValidLimit(limit))
                errors.Add($"conversions[{c.Code}].lines.limit: 只能是 always 或 onConvert");
    }
}
