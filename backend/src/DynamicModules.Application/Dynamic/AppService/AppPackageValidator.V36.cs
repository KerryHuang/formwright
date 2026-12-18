using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Domain.Conversions;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 36（s4p1，s4p 設計 §4.1、§12.1）：轉換明細的 groupBy（依欄位分組拆單，1～3 項，或 { row: true } 每列一組）
// 與 headerFromLines（同組各列取 min／max 寫到目標表頭）。35 以下帶了整份拒絕。
// 這裡只驗形狀與欄位所屬模組；型別相同（D-03）等需要欄位定義的規則由開啟時的轉換驗證（ConversionValidator）擋下，設計器存檔同一套。
public static partial class AppPackageValidator
{
    public const int GroupByFormatVersion = 36;

    private static void Format36Structure(AppPackageData p, List<string> errors)
    {
        var conversions = p.Conversions.Select((c, i) => (c, $"conversions[{i}]"))
            .Concat(p.Integrations.Where(g => g is not null).SelectMany(g => (g.Conversions ?? []).Select((c, i) => (c, $"integrations[{g.Code}].conversions[{i}]"))));
        foreach (var (c, at) in conversions)
        {
            if (c?.Lines is not { } lines || (lines.GroupBy is null && lines.HeaderFromLines is null)) continue;
            if (p.FormatVersion < GroupByFormatVersion)
            {
                errors.Add($"{at}.lines: formatVersion {GroupByFormatVersion} 才支援 groupBy、headerFromLines");
                continue;
            }
            if (lines.GroupBy is { } groupBy)
            {
                var rows = groupBy.Count(g => g?.Row == true);
                if (groupBy.Count is 0 or > ConversionGrouping.MaxKeys || groupBy.Any(g => g is null) || (rows > 0 && groupBy.Count > 1))
                    errors.Add($"{at}.lines.groupBy: 要有 1～{ConversionGrouping.MaxKeys} 項；{{ \"row\": true }}（每列一組）只能單獨一項");
                foreach (var (g, k) in groupBy.Select((g, k) => (g, k)).Where(x => x.g is not null))
                {
                    var gat = $"{at}.lines.groupBy[{k}]";
                    if (g.Row == true)
                    {
                        if (g.Field is not null || g.To is not null || g.Via is not null) errors.Add($"{gat}: row 不能同時寫 field、to、via");
                        continue;
                    }
                    if (g.Row is false) errors.Add($"{gat}.row: 只能是 true；要依欄位分組時整個拿掉 row");
                    if (g.Field is null || g.To is null) { errors.Add($"{gat}: 要寫 field 與 to"); continue; }
                    if (Owner(g.To) != c.Target) errors.Add($"{gat}.to: {g.To} 必須是目標模組 {c.Target} 的表頭欄位");
                    if (g.Via is null && Owner(g.Field) != lines.SourceModule)
                        errors.Add($"{gat}.field: {g.Field} 必須是來源明細模組 {lines.SourceModule} 的欄位（經參照讀一層時寫 via）");
                    if (g.Via is not null && Owner(g.Via) != lines.SourceModule)
                        errors.Add($"{gat}.via: {g.Via} 必須是來源明細模組 {lines.SourceModule} 的參照欄位");
                }
            }
            if (lines.HeaderFromLines is { } aggregates)
            {
                if (lines.GroupBy is null) errors.Add($"{at}.lines.headerFromLines: 要和 groupBy 一起用");
                if (aggregates.Count == 0) errors.Add($"{at}.lines.headerFromLines: 至少一項；不需要時整個拿掉");
                foreach (var (a, k) in aggregates.Select((a, k) => (a, k)))
                {
                    var aat = $"{at}.lines.headerFromLines[{k}]";
                    if (a is null) { errors.Add($"{aat}: 不能是 null"); continue; }
                    if (a.Fn is not (ConversionGrouping.Min or ConversionGrouping.Max)) errors.Add($"{aat}.fn: 只能是 min 或 max");
                    if (Owner(a.From) != lines.SourceModule) errors.Add($"{aat}.from: {a.From} 必須是來源明細模組 {lines.SourceModule} 的欄位");
                    if (Owner(a.To) != c.Target) errors.Add($"{aat}.to: {a.To} 必須是目標模組 {c.Target} 的表頭欄位");
                }
            }
        }

        // 限定名的模組部分（主檔符號含 <主檔 id>/）
        static string? Owner(string? name) => name is not null && name.LastIndexOf('.') is > 0 and var dot ? name[..dot] : null;
    }
}
