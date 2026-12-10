using System.Text;
using DynamicModules.Domain.Reports;

namespace DynamicModules.Application.Dynamic.ReportService;

/// <summary>
/// 分組小計與前 N 名（s3b3 設計 §5、§6）。SQL 與記憶體兩條路徑算完分組與前綴分組後，都交給 <see cref="Structure"/> 組裝：
/// 排名與「其他」的計算在 <see cref="ReportRanking"/>（純函式），這裡只負責範圍、排序與標籤。
/// </summary>
public partial class ReportRunner
{
    private sealed record Structured(List<ReportGroupResult> Groups, List<ReportSubtotal>? Subtotals, List<ReportOthers>? Others);

    /// <summary>小計與「每個上層分組內」的前 N 名需要上層（前綴）的值，且要兩個以上分組。</summary>
    private static bool NeedsPrefixes(ReportDefinition d) =>
        d.Groups.Count >= 2 && (d.Subtotals || d.TopN is { Scope: ReportTopN.Scopes.PerParent });

    /// <summary>前 length 個分組鍵的識別字串；鍵前面加長度，值裡含任何字元都不會撞名。</summary>
    internal static string PrefixId(IReadOnlyList<string> keys, int length)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < length; i++) sb.Append(keys[i].Length).Append(':').Append(keys[i]);
        return sb.ToString();
    }

    /// <summary>
    /// 排名、其他、階層排序、小計與標籤。<paramref name="prefixes"/>[k] 是前 k + 1 個分組的重算結果（NeedsPrefixes 時才有）；
    /// <paramref name="deduped"/> 為真時各組相加不等於總計，「其他」一律不產生（存檔時已擋，這裡是欄位型別事後改變的保險）。
    /// </summary>
    private Structured Structure(
        ReportDefinition d, IReadOnlyList<ReportGroupResult> groups, IReadOnlyList<IReadOnlyList<ReportGroupResult>>? prefixes,
        IReadOnlyDictionary<string, decimal?> total, bool deduped, IReadOnlyDictionary<string, Bound> bound, RunContext ctx)
    {
        var fields = d.Groups.Select(g => bound[ReportCalculator.KeyOf(g.Field)]).ToList();
        var count = fields.Count;
        var prefixIndex = prefixes?.Select(list => (IReadOnlyDictionary<string, ReportGroupResult>)list.ToDictionary(p => PrefixId(p.GroupKeys, p.GroupKeys.Count))).ToList();
        // 定義被直接改壞（量值被刪、範圍不合）時略過前 N 名，不丟例外
        var topN = d.TopN is { } t && d.Measures.Any(m => m.Id == t.By) && (t.Scope != ReportTopN.Scopes.PerParent || count >= 2) && count >= 1 ? t : null;

        var shown = groups.ToList();
        var others = new List<ReportOthers>();
        if (topN is not null)
        {
            var perParent = topN.Scope == ReportTopN.Scopes.PerParent;
            var ranks = new int?[groups.Count];
            var buckets = perParent
                ? Enumerable.Range(0, groups.Count).GroupBy(i => PrefixId(groups[i].GroupKeys, count - 1)).Select(b => b.ToList()).ToList()
                : new List<List<int>> { Enumerable.Range(0, groups.Count).ToList() };
            foreach (var bucket in buckets)
            {
                var picked = ReportRanking.TopRanks([.. bucket.Select(i => groups[i].Values.GetValueOrDefault(topN.By))], topN.N, topN.Desc);
                for (var k = 0; k < bucket.Count; k++) ranks[bucket[k]] = picked[k];
            }
            shown = [.. Enumerable.Range(0, groups.Count).Where(i => ranks[i] is not null).Select(i => groups[i] with { Rank = ranks[i] })];

            if (topN.Others && !deduped)
            {
                if (!perParent)
                {
                    if (shown.Count < groups.Count)
                        others.Add(new ReportOthers([], [], ReportRanking.OthersValues(d.Measures, total, shown.Select(g => g.Values))));
                }
                else
                {
                    foreach (var bucket in buckets)
                    {
                        var kept = bucket.Where(i => ranks[i] is not null).ToList();
                        // 整個上層一個都沒入選時沒有可以掛「其他」的位置，略過
                        if (kept.Count == 0 || kept.Count == bucket.Count) continue;
                        var parentKeys = groups[bucket[0]].GroupKeys.Take(count - 1).ToList();
                        if (!prefixIndex![count - 2].TryGetValue(PrefixId(parentKeys, count - 1), out var parent)) continue;
                        others.Add(new ReportOthers(parentKeys, [], ReportRanking.OthersValues(d.Measures, parent.Values, kept.Select(i => groups[i].Values))));
                    }
                }
            }
        }

        var hierarchical = NeedsPrefixes(d) && prefixIndex is not null;
        var labeled = LabeledGroups(shown, d, bound, ctx, hierarchical ? prefixIndex : null);

        List<ReportSubtotal>? subtotals = null;
        if (d.Subtotals && hierarchical)
        {
            subtotals = [];
            var seen = new HashSet<string>();
            foreach (var g in labeled)
                for (var level = 1; level < count; level++)
                {
                    var id = PrefixId(g.GroupKeys, level);
                    if (seen.Add($"{level}|{id}") && prefixIndex![level - 1].TryGetValue(id, out var p))
                        subtotals.Add(new ReportSubtotal(level, [.. g.GroupKeys.Take(level)], [.. g.GroupLabels.Take(level)], p.Values));
                }
        }

        List<ReportOthers>? othersOut = null;
        if (others.Count > 0)
        {
            othersOut = [.. others
                .Select(o => o with { ParentLabels = [.. o.ParentKeys.Select((k, i) => GroupLabel(fields[i], k, ctx))] })
                .OrderBy(o => labeled.FindIndex(g => PrefixId(g.GroupKeys, o.ParentKeys.Count) == PrefixId(o.ParentKeys, o.ParentKeys.Count)))];
        }
        return new Structured(labeled, subtotals, othersOut);
    }
}
