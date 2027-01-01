using System.Globalization;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.ExportService;
using DynamicModules.Application.Dynamic.ExportService.Queries.ExportRecords;
using DynamicModules.Application.Dynamic.ReportService.Data;
using DynamicModules.Domain.Reports;
using MediatR;

namespace DynamicModules.Application.Dynamic.ReportService.Queries.ExportReport;

/// <summary>
/// 匯出 xlsx：要有所有涉及模組的 PrintExport，否則報表會變成繞過匯出權限的路（spec §7）。數字取自 runner，與畫面一致。
/// 有明細欄位就匯出明細，否則匯出分組表（最後一列總計）。帶報表頁目前的期間與部門篩選（與畫面一致）。
/// </summary>
public class ExportReportHandler(ReportAccess access, ReportModuleLoader loader, ReportRunner runner, IBusinessTime time, ReportLimitReader limitReader,
    RequestLocale requestLocale, Common.Localization.IMessageCatalog messages, IDynamicAccessGuard guard)
    : IRequestHandler<ExportReportRequest, ServiceResult>
{
    private const string XlsxType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    public async Task<ServiceResult> Handle(ExportReportRequest request, CancellationToken ct)
    {
        var (report, _) = await access.FindAsync(request.Id, ct);
        if (report is null) return ServiceResult.NotFound(ReportRules.ReportNotFound);

        if (ReportRules.CheckRange(request.Range, (await limitReader.GetAsync(ct)).MaxRangeDays) is { } rangeError)
            return ServiceResult.Invalid(ReportRules.ToErrors("range", [rangeError]));

        var definition = ReportDefinition.Parse(report.DefinitionJson);
        // 檢查能不能匯出與取數用同一份授權：分兩次問，中間列印匯出權被收回時，標題會改走只看讀取範圍的判斷
        var grants = new ReportGrants(guard, forExport: true);
        var (set, denied) = await loader.LoadAsync(definition, PermissionAction.PrintExport, ct, grants: grants);
        if (set is null) return denied!;

        // 載入時只驗了有沒有 PrintExport；資料範圍交給 runner 同時套用讀取與列印匯出的範圍（審查必修 2）
        var result = await runner.RunAsync(definition, new ReportRunOptions(request.Range, null, request.Locale, ForExport: true,
            DepartmentIds: request.DepartmentIds, IncludeSubDepartments: request.IncludeSubDepartments, Grants: grants), ct);
        if (result.State is not ("ok" or "empty"))
            return ServiceResult.Invalid(new Dictionary<string, string[]> { ["report"] = [result.Message ?? result.State] });

        var lc = requestLocale.For(request.Locale);
        if (result.Statement is { } statement)
        {
            // 列結構：列名稱縮排、粗體、百分比格式照畫面（s3b4 設計 §8.5）
            var (statementHeader, statementRows, statementBold, statementIndents) = StatementSheet(statement);
            var statementContent = XlsxWriter.Write(report.NameI18n.Resolve(lc), statementHeader, statementRows, statementBold, statementIndents);
            return ServiceResult.Success(new ExportFile($"report-{report.Id}-{time.Now:yyyyMMdd-HHmm}.xlsx", XlsxType, statementContent));
        }
        var bold = new HashSet<int>();
        var (header, rows) = result.DetailRows is not null ? Detail(result) : Grouped(result, messages, lc, bold);
        // 明細表沒有位置放量值，總計接在明細下方，每個量值一列
        if (result.DetailRows is not null && result.Total is { Count: > 0 } total)
        {
            rows.Add([]);
            foreach (var m in result.Columns.Where(c => c.Role == "measure"))
                rows.Add([m.Label, Measure(m, total.GetValueOrDefault(m.Key))]);
        }
        if (result.DedupedNote)
        {
            // spec §6.3：列相加對不上總計時必須說明，使用者接受去重的代價
            rows.Add([]);
            rows.Add([messages.Get(requestLocale.For(request.Locale), ReportText.DedupedNote)]);
        }
        var content = XlsxWriter.Write(report.NameI18n.Resolve(requestLocale.For(request.Locale)), header, rows, bold);
        return ServiceResult.Success(new ExportFile($"report-{report.Id}-{time.Now:yyyyMMdd-HHmm}.xlsx", XlsxType, content));
    }

    private static (List<string> Header, List<IReadOnlyList<object>> Rows, HashSet<int> Bold, Dictionary<int, int> Indents) StatementSheet(ReportStatement s)
    {
        var rows = new List<IReadOnlyList<object>>();
        var bold = new HashSet<int>();
        var indents = new Dictionary<int, int>();
        void Add(StatementLine line)
        {
            if (line.Bold) bold.Add(rows.Count);
            indents[rows.Count] = line.Indent;
            object Cell(decimal? v) => v is not { } n ? "" : line.Format == "percent" ? new XlsxPercent(n) : n;
            object Padded(object cell, StatementColumn c) => cell is decimal n && line.Decimals is null && c.AmountDecimals is { } pad ? Amount(n, pad) : cell;
            rows.Add([line.Label, .. s.Columns.Select((c, i) => line.Values.Count > i ? Padded(Cell(line.Values[i]), c) : "")]);
            foreach (var child in line.Children ?? []) Add(child);
        }
        foreach (var line in s.Lines) Add(line);
        return ([.. s.Columns.Select(c => c.Label).Prepend("")], rows, bold, indents);
    }

    private static (List<string>, List<IReadOnlyList<object>>) Detail(ReportResult r)
    {
        var columns = r.Columns.Where(c => c.Role == "field").ToList();
        object Padded(object cell, int row, int i) => cell is decimal n && r.DetailDecimals?[row][i] is { } pad ? Amount(n, pad) : cell;
        return (columns.Select(c => c.Label).ToList(),
            r.DetailRows!.Select((row, at) => (IReadOnlyList<object>)row.Select((v, i) => Padded(Cell(columns[i], v), at, i)).ToList()).ToList());
    }

    /// <summary>
    /// 分組表：與畫面相同的列順序——開了前 N 名多一欄名次；開了小計時每個上層分組後接一列「{上層值} 小計」（粗體，記在 <paramref name="bold"/>）；
    /// 其他列接在該上層（沒有上層就是全部）的最後一個分組之後、小計之前；總計在最後。
    /// </summary>
    private static (List<string>, List<IReadOnlyList<object>>) Grouped(
        ReportResult r, Common.Localization.IMessageCatalog messages, Domain.ValueObjects.LocaleContext lc, HashSet<int> bold)
    {
        var columns = r.Columns.Where(c => c.Role is "group" or "measure").ToList();
        var measures = columns.Where(c => c.Role == "measure").ToList();
        var groupCount = columns.Count - measures.Count;
        var groups = r.Groups ?? [];
        var ranked = groups.Any(g => g.Rank is not null);
        object Value(ReportColumn c, IReadOnlyDictionary<string, decimal?> values) => Measure(c, values.GetValueOrDefault(c.Key));
        IReadOnlyList<object> Row(string? rank, IEnumerable<string> labels, IReadOnlyDictionary<string, decimal?> values) =>
            [.. (ranked ? [rank ?? ""] : Array.Empty<object>()), .. labels, .. measures.Select(m => Value(m, values))];
        IEnumerable<string> Padded(string first) => Enumerable.Range(0, groupCount).Select(i => i == 0 ? first : "");

        var rows = new List<IReadOnlyList<object>>();
        bool Ends(int i, int level) => i + 1 >= groups.Count || !groups[i + 1].GroupKeys.Take(level).SequenceEqual(groups[i].GroupKeys.Take(level));
        for (var i = 0; i < groups.Count; i++)
        {
            var g = groups[i];
            rows.Add(Row(g.Rank?.ToString(CultureInfo.InvariantCulture), g.GroupLabels, g.Values));
            // 其他：上層分組的最後一個分組之後；沒有上層的在全部分組之後（下面處理）
            if (groupCount >= 2 && Ends(i, groupCount - 1))
                foreach (var o in (r.Others ?? []).Where(o => o.ParentKeys.Count == groupCount - 1 && o.ParentKeys.SequenceEqual(g.GroupKeys.Take(groupCount - 1))))
                    rows.Add(Row(null, Padded(messages.Get(lc, ReportText.ExportOthers)), o.Values));
            for (var level = groupCount - 1; level >= 1 && r.Subtotals is not null; level--)
            {
                if (!Ends(i, level)) continue;
                if (r.Subtotals.FirstOrDefault(s => s.Level == level && s.Keys.SequenceEqual(g.GroupKeys.Take(level))) is not { } sub) continue;
                bold.Add(rows.Count);
                rows.Add(Row(null, Padded(messages.Get(lc, ReportText.ExportSubtotal, string.Join(" / ", sub.Labels))), sub.Values));
            }
        }
        foreach (var o in (r.Others ?? []).Where(o => o.ParentKeys.Count == 0))
            rows.Add(Row(null, Padded(messages.Get(lc, ReportText.ExportOthers)), o.Values));
        rows.Add(Row(null, Padded(messages.Get(lc, ReportText.ExportTotal)), r.Total ?? new Dictionary<string, decimal?>()));
        var header = columns.Take(groupCount).Select(c => c.Label).Prepend(ranked ? messages.Get(lc, ReportText.ExportRank) : null)
            .Where(h => h is not null).Select(h => h!).Concat(measures.Select(m => m.Label)).ToList();
        return (header, rows);
    }

    private static object Measure(ReportColumn c, decimal? v) => v switch
    {
        null => "",
        { } n when c.ValueType == "dayNumber" => DateOnly.FromDayNumber((int)n).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        { } n => Number(c, n) is decimal amount && c.Decimals is null && c.AmountDecimals is { } pad ? Amount(amount, pad) : Number(c, n),
    };

    /// <summary>金額儲存格：補零到位數來源的位數，多的位數最多照畫面顯示到 4 位。</summary>
    private static XlsxAmount Amount(decimal value, int pad) => new(value, pad, Math.Max(4, pad));

    /// <summary>ratio 是 0 到 1；percent 欄位存 12.5 代表 12.5%，Excel 的百分比格式要 0.125。</summary>
    private static object Number(ReportColumn c, decimal n) => c.ValueType switch
    {
        "ratio" => new XlsxPercent(n),
        "percent" => new XlsxPercent(n / 100),
        _ => n,
    };

    private static object Cell(ReportColumn c, object? v) => v switch
    {
        null => "",
        decimal d => Number(c, d),
        _ => Convert.ToString(v, CultureInfo.InvariantCulture) ?? "",
    };
}
