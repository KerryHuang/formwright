namespace DynamicModules.Domain.Reports;

/// <summary>前 N 名的排名與「其他」的計算：純函式，不碰資料庫；SQL 與記憶體兩條路徑共用（s3b3 設計 §6.2、§6.3、D-13）。</summary>
public static class ReportRanking
{
    /// <summary>可以相減求「其他」的量值種類。</summary>
    public static readonly IReadOnlyList<string> AdditiveKinds = ["sum", "countMain", "countChild", "countIf"];

    /// <summary>
    /// 競賽排名（1、2、2、4）：名次＝比它更前面的值的個數加一。值為 null 的不參與排名，名次是 null。
    /// desc 為 true 時值大的在前。
    /// </summary>
    public static IReadOnlyList<int?> Rank(IReadOnlyList<decimal?> values, bool desc) =>
        values.Select(v => v is null ? (int?)null
            : 1 + values.Count(o => o is { } other && (desc ? other > v : other < v))).ToList();

    /// <summary>名次小於或等於 n 的才留下（並列一起列出，所以可能多於 n 組）；回傳每個位置的名次，沒入選的是 null。</summary>
    public static IReadOnlyList<int?> TopRanks(IReadOnlyList<decimal?> values, int n, bool desc) =>
        Rank(values, desc).Select(r => r is { } rank && rank <= n ? r : null).ToList();

    /// <summary>
    /// 「其他」的量值：全部（或該上層小計）減已列出各組相加，只有可相加的量值有值，其餘 null。
    /// whole 沒有值（sum 全空）時也是 null。
    /// </summary>
    public static Dictionary<string, decimal?> OthersValues(
        IReadOnlyList<ReportMeasure> measures, IReadOnlyDictionary<string, decimal?> whole, IEnumerable<IReadOnlyDictionary<string, decimal?>> shown)
    {
        var list = shown.ToList();
        var result = new Dictionary<string, decimal?>();
        foreach (var m in measures)
        {
            if (!AdditiveKinds.Contains(m.Kind) || whole.GetValueOrDefault(m.Id) is not { } all) { result[m.Id] = null; continue; }
            result[m.Id] = all - list.Sum(v => v.GetValueOrDefault(m.Id) ?? 0);
        }
        return result;
    }
}
