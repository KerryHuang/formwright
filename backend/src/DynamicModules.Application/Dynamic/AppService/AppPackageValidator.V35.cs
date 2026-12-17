using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Domain.Reports;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 35（s3c5，s3c 設計 §7.6、§9）：
// - 報表分組與列結構欄分組的 bucket 可以是 age（依日期距基準日分段，K-06），帶 ageBreaks（遞增的正整數天數，分段界線是定義資料）。
// - headerTrace 欄位可以設定 linePick、derive（K-07 的表頭模式：候選是目標記錄本身，例：收款明細依客戶、幣別挑已開立的發票）。
// 34 以下帶了整份拒絕。
public static partial class AppPackageValidator
{
    public const int HeaderPickFormatVersion = 35;
    public const int AgeBucketFormatVersion = HeaderPickFormatVersion;

    private static void Format35Structure(AppPackageData p, List<string> errors)
    {
        if (p.FormatVersion >= AgeBucketFormatVersion) return;
        foreach (var r in p.Reports.Where(r => r?.Definition is not null))
        {
            var d = r.Definition;
            var buckets = (d.Groups ?? []).Where(g => g is not null).Select(g => (g.Bucket, g.AgeBreaks))
                .Concat(d.Layout?.ColumnGroup is { } c ? [(c.Bucket, c.AgeBreaks)] : []);
            if (buckets.Any(b => b.Bucket == ReportAging.Bucket || b.AgeBreaks is not null))
                errors.Add($"reports[{r.Code}]: formatVersion {AgeBucketFormatVersion} 才支援帳齡分段（bucket age、ageBreaks）");
        }
    }
}
