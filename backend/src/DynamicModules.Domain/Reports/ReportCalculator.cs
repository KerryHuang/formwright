using System.Globalization;

namespace DynamicModules.Domain.Reports;

/// <summary>報表的分組、彙總與去重：純函式，不碰資料庫（spec §6.3）。</summary>
public static class ReportCalculator
{
    public const string MissingKey = "__missing";
    public const string RestrictedKey = "__restricted";

    /// <summary>
    /// 內部量值種類：加總量值的來源筆數（結構報表的公式分辨零筆來源與缺值，s3c I-59）。欄位與條件同它伴隨的加總，
    /// 數的是加總實際會看的記錄（同一套範圍與條件規則）。不在報表定義接受的種類裡，只由執行期產生。
    /// </summary>
    public const string SourceCountKind = "sourceCount";

    public static string KeyOf(ReportFieldRef f) => $"{f.Source}:{f.FieldId}:{f.ViaFieldId?.ToString(CultureInfo.InvariantCulture)}";

    /// <param name="merged">報表是否合併了子模組；只影響 DedupedNote。</param>
    /// <param name="multiGroup">定義是否依多選欄位分組；只影響 DedupedNote。下鑽時 groups 是空的，所以要另外傳。</param>
    /// <param name="matches">ratio、countIf 與任何帶條件的量值判斷一格是否符合條件；有這類量值時必須提供，運算子由欄位型別層實作。</param>
    /// <remarks>
    /// 分組依第一次出現的順序，排序由呼叫端做。沒有分組時 Groups 為空，數字都在 Total。
    /// 日期分組的桶（週、月…）由呼叫端先寫進 cell.Text。主模組欄位的量值在每個分組內以 MainId 去重，子模組欄位逐列算。
    /// sum、avg、median、min、max 沒有任何值時是 null；countMain、countChild、countIf 是 0；ratio 分母為 0 時是 null。
    /// sum、avg、median 帶條件時只計符合條件的列（列沒有該條件欄位的格子視為不符合）。min、max 的 Condition 一律忽略（J19 舊定義）；
    /// 主模組欄位的量值帶子模組欄位的條件也忽略（存檔時已擋，這裡只處理舊定義）。
    /// </remarks>
    public static ReportCalcResult Calculate(
        IReadOnlyList<ReportRow> rows, IReadOnlyList<ReportGroup> groups, IReadOnlyList<ReportMeasure> measures, bool merged,
        Func<ReportFilter, ReportCell, bool>? matches = null, bool multiGroup = false)
    {
        if (matches is null && measures.Any(m => m.Kind is "ratio" or "countIf" || m.Condition is not null))
            throw new ArgumentException("ratio、countIf 與帶條件的量值需要提供條件判斷函式 matches。", nameof(matches));

        var buckets = new List<(List<string> Keys, List<ReportRow> Rows)>();
        if (groups.Count > 0)
        {
            // 多欄鍵以整個序列比較相等，不串接成字串：值本身含分隔字元時串接會讓不同的鍵撞名
            var index = new Dictionary<List<string>, int>(KeySequenceComparer.Instance);
            foreach (var row in rows)
                foreach (var keys in GroupKeysOf(row, groups))
                {
                    if (!index.TryGetValue(keys, out var i))
                    {
                        i = buckets.Count;
                        index[keys] = i;
                        buckets.Add((keys, []));
                    }
                    buckets[i].Rows.Add(row);
                }
        }

        var results = buckets.Select(b => new ReportGroupResult(b.Keys, b.Keys, Measure(b.Rows, measures, matches))).ToList();
        return new ReportCalcResult(results, Measure(rows, measures, matches), NeedsDedupedNote(measures, merged, multiGroup), rows.Count);
    }

    /// <summary>
    /// 把「每個窗口各算一次」的結果依分組鍵合併（s3b4 設計 §7.2）：分組依各部分第一次出現的順序取聯集；某分組在某部分沒有資料時，
    /// 那一部分的量值取 <see cref="Calculate"/> 對空集合的結果（加總空白、筆數 0）。總計逐部分各自重算後合併，不是相加。
    /// <paramref name="parts"/> 的每一項只含自己窗口的量值，<paramref name="partMeasures"/> 是對應的量值清單。
    /// </summary>
    public static ReportCalcResult Merge(
        IReadOnlyList<ReportCalcResult> parts, IReadOnlyList<IReadOnlyList<ReportMeasure>> partMeasures,
        IReadOnlyList<ReportMeasure> allMeasures, bool deduped, Func<ReportFilter, ReportCell, bool>? matches)
    {
        // 空集合的結果（不需要評估條件）：筆數類是 0，加總、平均、最小、最大、占比是空白
        var empties = partMeasures.Select(ms => (IReadOnlyDictionary<string, decimal?>)ms.ToDictionary(m => m.Id,
            m => m.Kind is "countMain" or "countChild" or "countIf" or SourceCountKind ? (decimal?)0 : null)).ToList();
        var index = new Dictionary<List<string>, int>(KeySequenceComparer.Instance);
        var keys = new List<List<string>>();
        foreach (var part in parts)
            foreach (var g in part.Groups)
            {
                var k = g.GroupKeys.ToList();
                if (index.TryAdd(k, keys.Count)) keys.Add(k);
            }

        var lookups = parts.Select(p => p.Groups.ToDictionary(g => g.GroupKeys.ToList(), KeySequenceComparer.Instance)).ToList();
        var groups = keys.Select(k =>
        {
            var values = new Dictionary<string, decimal?>();
            for (var i = 0; i < parts.Count; i++)
            {
                var source = lookups[i].TryGetValue(k, out var g) ? g.Values : empties[i];
                foreach (var m in partMeasures[i]) values[m.Id] = source.GetValueOrDefault(m.Id);
            }
            var first = parts.SelectMany(p => p.Groups).First(g => g.GroupKeys.SequenceEqual(k));
            return new ReportGroupResult(first.GroupKeys, first.GroupLabels, Ordered(values, allMeasures));
        }).ToList();

        var total = new Dictionary<string, decimal?>();
        for (var i = 0; i < parts.Count; i++)
            foreach (var m in partMeasures[i]) total[m.Id] = parts[i].Total.GetValueOrDefault(m.Id);
        return new ReportCalcResult(groups, Ordered(total, allMeasures), deduped, parts.Count == 0 ? 0 : parts.Max(p => p.RowCount));
    }

    private static Dictionary<string, decimal?> Ordered(Dictionary<string, decimal?> values, IReadOnlyList<ReportMeasure> measures) =>
        measures.ToDictionary(m => m.Id, m => values.GetValueOrDefault(m.Id));

    /// <summary>
    /// 列相加或下鑽列數對不上總計時要說明（spec §6.3、§13.1）。合併時主模組的數字每筆只算一次；
    /// 依多選欄位分組時一筆落在多組，任何相加型量值都會加超過總計。最小、最大與條件占比不是相加出來的，不需要說明。
    /// </summary>
    public static bool NeedsDedupedNote(IReadOnlyList<ReportMeasure> measures, bool merged, bool multiGroup) =>
        (merged && measures.Any(m => m.Kind == "countMain" || (m.Kind == "countIf" && m.Condition?.Field.Source == "main")
            || (m.Kind is "sum" or "avg" or "median" && m.Field?.Source == "main")))
        || (multiGroup && measures.Any(m => m.Kind is "sum" or "avg" or "median" or "countMain" or "countChild" or "countIf"));

    private sealed class KeySequenceComparer : IEqualityComparer<List<string>>
    {
        public static readonly KeySequenceComparer Instance = new();

        public bool Equals(List<string>? x, List<string>? y) => x!.SequenceEqual(y!, StringComparer.Ordinal);

        public int GetHashCode(List<string> keys)
        {
            var hash = new HashCode();
            foreach (var k in keys) hash.Add(k, StringComparer.Ordinal);
            return hash.ToHashCode();
        }
    }

    /// <summary>一列在各分組欄位的 key 組合；多選每個選項一組，所以一列可能落在多個分組。</summary>
    private static IEnumerable<List<string>> GroupKeysOf(ReportRow row, IReadOnlyList<ReportGroup> groups)
    {
        IEnumerable<List<string>> combos = [[]];
        foreach (var g in groups)
        {
            var keys = KeysOf(row.Cells.GetValueOrDefault(KeyOf(g.Field)));
            combos = combos.SelectMany(c => keys.Select(k => new List<string>(c) { k })).ToList();
        }
        return combos;
    }

    /// <summary>一格落在哪些分組 key；下鑽用它判斷一列是否屬於某分組。</summary>
    public static List<string> KeysOf(ReportCell? cell)
    {
        if (cell is null) return [""];
        switch (cell.State)
        {
            case "missing": return [MissingKey];
            case "restricted": return [RestrictedKey];
            case "ok":
                if (cell.Multi is { Count: > 0 }) return cell.Multi.Distinct().ToList();
                if (cell.Text is not null) return [cell.Text];
                if (cell.Number is not null) return [cell.Number.Value.ToString("0.############################", CultureInfo.InvariantCulture)];
                if (cell.Date is not null) return [cell.Date.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)];
                return [""];
            default: return [""];
        }
    }

    private static Dictionary<string, decimal?> Measure(
        IReadOnlyList<ReportRow> rows, IReadOnlyList<ReportMeasure> measures, Func<ReportFilter, ReportCell, bool>? matches)
    {
        var values = new Dictionary<string, decimal?>();
        foreach (var m in measures) values[m.Id] = MeasureOne(rows, m, matches);
        return values;
    }

    private static decimal? MeasureOne(
        IReadOnlyList<ReportRow> rows, ReportMeasure m, Func<ReportFilter, ReportCell, bool>? matches)
    {
        switch (m.Kind)
        {
            case "countMain": return rows.Select(r => r.MainId).Distinct().Count();
            case "countChild": return rows.Count(r => r.ChildId is not null);
            case "ratio":
                var cond = m.Condition ?? throw new ArgumentException($"ratio 量值 {m.Id} 沒有條件。");
                var scope = Scope(rows, cond.Field.Source);
                if (scope.Count == 0) return null;
                var hit = scope.Count(r => Hit(r, cond, matches!));
                return (decimal)hit / scope.Count;
            case "countIf":
                var ifCond = m.Condition ?? throw new ArgumentException($"countIf 量值 {m.Id} 沒有條件。");
                return Scope(rows, ifCond.Field.Source).Count(r => Hit(r, ifCond, matches!));
        }

        var field = m.Field ?? throw new ArgumentException($"量值 {m.Id} 沒有欄位。");
        var scoped = Scope(rows, field.Source);
        // 條件只對 sum、avg、median 生效；min、max 一律忽略（J19 舊定義），主模組欄位帶子模組條件也忽略（Y1，要挑哪一列沒有定義），SQL 路徑同。
        // 來源筆數（內部）與加總同一套：數的就是加總會看的那些記錄
        if (m.Condition is { } filter && m.Kind is "sum" or "avg" or "median" or SourceCountKind && !(field.Source == "main" && filter.Field.Source == "child"))
            scoped = scoped.Where(r => Hit(r, filter, matches!)).ToList();
        if (m.Kind == SourceCountKind) return scoped.Count;
        var cells = scoped
            .Select(r => r.Cells.GetValueOrDefault(KeyOf(field)))
            .Where(c => c is { State: "ok" })
            .ToList();
        var numbers = cells.Where(c => c!.Number is not null).Select(c => c!.Number!.Value).ToList();
        var days = cells.Where(c => c!.Date is not null).Select(c => (decimal)c!.Date!.Value.DayNumber).ToList();
        var picked = numbers.Count > 0 ? numbers : days;
        if (picked.Count == 0) return null;
        return m.Kind switch
        {
            "sum" => picked.Sum(),
            "avg" => picked.Sum() / picked.Count,
            "median" => Median(picked),
            "min" => picked.Min(),
            "max" => picked.Max(),
            _ => throw new ArgumentException($"不支援的量值種類 {m.Kind}。")
        };
    }

    private static bool Hit(ReportRow r, ReportFilter cond, Func<ReportFilter, ReportCell, bool> matches) =>
        r.Cells.TryGetValue(KeyOf(cond.Field), out var c) && matches(cond, c);

    /// <summary>奇數筆取中間值；偶數筆取中間兩數的平均。</summary>
    private static decimal Median(List<decimal> values)
    {
        var sorted = values.Order().ToList();
        var mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
    }

    /// <summary>主模組欄位每個 MainId 只留第一列（同一主記錄各列的主欄位值相同）；子模組欄位只算有子記錄的列。</summary>
    private static List<ReportRow> Scope(IReadOnlyList<ReportRow> rows, string source) =>
        source == "main"
            ? rows.GroupBy(r => r.MainId).Select(g => g.First()).ToList()
            : rows.Where(r => r.ChildId is not null).ToList();
}
