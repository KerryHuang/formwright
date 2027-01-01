using DynamicModules.Application.Dynamic.FieldService.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using DynamicModules.Application.Common;
using DynamicModules.Domain.Conditions;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Reports;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.ReportService.Data;

/// <summary>報表定義的存檔／預覽驗證：結構（不碰資料庫）與依模組 metadata、觀看者權限的檢查。runner 假設定義已通過這裡，否則會丟例外。</summary>
public static class ReportRules
{
    public const string ReportNotFound = "報表不存在";
    public const int MaxNameLength = 100;

    /// <summary>技術限制（設計 §10）；下鑽、明細列數與查詢天數是政策 A24，由呼叫端傳 <see cref="ReportLimits"/> 的值。</summary>
    private const int MaxTextLength = 440;

    private static readonly string[] Vizs = ["table", "indicator", "line", "bar", "donut"];
    private static readonly string[] Buckets = ["day", "week", "month", "quarter", "year"];
    private static readonly string[] Kinds = ["sum", "avg", "median", "min", "max", "countMain", "countChild", "countIf", "ratio"];
    private static readonly string[] RangeKinds =
        ["today", "thisWeek", "lastWeek", "thisMonth", "lastMonth", "thisYear", "lastYear", "lastDays", "lastWeeks", "lastMonths"];
    private static readonly string[] LastKinds = ["lastDays", "lastWeeks", "lastMonths"];

    private static readonly Dictionary<string, FilterOperator> Operators =
        Enum.GetValues<FilterOperator>().ToDictionary(o => JsonNamingPolicy.CamelCase.ConvertName(o.ToString()));

    /// <summary>
    /// 報表專用運算子「是其中之一（含下級）」（HRM 設計 §7.1）：只用在指向核心部門的參照欄位，值和 in 一樣是部門 Id 清單；
    /// 執行時沿用 DepartmentScope.Expand 展開成所選部門與所有下層部門，再當成 in 比對。不屬於列表篩選的運算子。
    /// </summary>
    public const string InTreeOp = "inTree";

    public static bool IsDepartmentReference(Field field) =>
        field is { Type: FieldType.Reference, Config.RefTarget: { Kind: ReferenceTarget.EntityKind, Key: Dynamic.References.DepartmentReferenceProvider.Key } };

    private static readonly Regex NoOffsetDateTime = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(:\d{2}(\.\d+)?)?$", RegexOptions.CultureInvariant);

    /// <summary>畫面上的明細最多 detailLimit 列（政策 report.detailLimit），幾萬列的 DOM 打不開；總計與 DetailTotal 仍是全部列，要看全部用匯出。</summary>
    public static ReportResult CapDetail(ReportResult r, int detailLimit) =>
        r.DetailRows is { } rows && rows.Count > detailLimit ? TakeDetail(r, detailLimit) with { DetailTruncated = true } : r;

    /// <summary>明細截到 n 列，TaskIds 跟著截（J12）；其餘欄位不動。下鑽、卡片、畫面上限都走這裡。</summary>
    public static ReportResult TakeDetail(ReportResult r, int n) => r with
    {
        DetailRows = r.DetailRows is { } rows ? rows.Take(n).ToList() : null,
        DetailDecimals = r.DetailDecimals?.Take(n).ToList(),
        TaskIds = r.TaskIds is { } ids ? ids.Take(n).ToList() : null,
    };

    public static Dictionary<string, string[]> ToErrors(string key, IReadOnlyList<string> messages) =>
        new() { [key] = messages.ToArray() };

    public static MessageRef NameTooLong => MessageRef.Of(MessageText.ReportNameTooLong, MaxNameLength);

    /// <summary>前 N 名的 N 超出範圍；上限讀政策 report.maxTopN（報表與卡片共用一個來源）。</summary>
    public static MessageRef TopNOutOfRange(int max) => MessageRef.Of(MessageText.ReportTopNOutOfRange, max);

    public static Dictionary<string, MessageRef[]> ToErrorRefs(string key, IReadOnlyList<MessageRef> messages) =>
        new() { [key] = messages.ToArray() };

    /// <summary>
    /// 報表與儀表板名稱（名稱多語設計 §7.1）：語系鍵格式、拒收 null 值、每語去空白後最多 <see cref="MaxNameLength"/> 字，必填語系照政策；
    /// <paramref name="stored"/> 是修改前的名稱（新增傳 null），沒改就不檢查新增的必填語系。
    /// </summary>
    public static MessageRef? CheckName(RequiredTextGuard guard, I18nText? name, I18nText? stored) =>
        I18nNameRules.CheckRequired(guard, name, stored, MessageRef.Of(MessageText.SubjectName), MaxNameLength, NameTooLong);

    /// <summary>
    /// 量值名稱（kr3）：格式同報表名稱（語系鍵、拒收 null 值、每語上限 <see cref="MaxNameLength"/>），至少一種語系有字；
    /// 不檢查必填語系，缺的語系沿退回鏈顯示。訊息是 <see cref="MessageText"/> 的鍵加參數（kr3 審查 Y1）。
    /// </summary>
    private static MessageRef? CheckMeasureLabel(string id, I18nText label)
    {
        if (label.Values.Count > I18nNameRules.MaxLocales) return MessageRef.Of(MessageText.ReportMeasureLabelTooManyLocales, id, I18nNameRules.MaxLocales);
        if (I18nText.InvalidLocale(label.Values.Keys) is { } invalid) return MessageRef.Of(MessageText.ReportMeasureLabelBadLocale, id, invalid);
        if (label.Values.FirstOrDefault(kv => kv.Value is null) is { Key: { } nullKey }) return MessageRef.Of(MessageText.ReportMeasureLabelNullValue, id, nullKey);
        if (!label.Values.Values.Any(v => !string.IsNullOrWhiteSpace(v))) return MessageRef.Of(MessageText.ReportMeasureLabelEmpty, id);
        return I18nNameRules.TooLong(label, MaxNameLength) ? MessageRef.Of(MessageText.ReportMeasureLabelTooLong, id, MaxNameLength) : null;
    }

    /// <summary>日期區間：種類合法，N 給了就必須 1 到 maxDays（政策 report.maxRangeDays，出廠 3650）。覆寫用的區間（run、drill）也走這裡。</summary>
    public static string? CheckRange(ReportDateRange? r, int maxDays)
    {
        if (r is null) return null;
        if (r.Kind is null || !RangeKinds.Contains(r.Kind)) return "日期區間種類不合法";
        if (r.N is { } n && (n < 1 || n > maxDays)) return $"日期區間的 N 必須介於 1 到 {maxDays}";
        if (r.N is null && LastKinds.Contains(r.Kind)) return "日期區間需要 N";
        return null;
    }

    /// <summary>
    /// 存檔時的正規化（J19、Y2）：只有 ratio、countIf、sum、avg、median 用得到條件，只有 avg、median 用得到小數位數；
    /// 其他量值種類帶的值直接丟掉，不回 400，舊定義另存、設計器重存才不會失敗。要在結構與欄位檢查之前做，被丟掉的條件就不會再被驗證。
    /// </summary>
    public static ReportDefinition DropIgnoredConditions(ReportDefinition d) =>
        d.Measures is { } measures && measures.Any(m => IsIgnoredCondition(m) || IsIgnoredDecimals(m))
            ? d with
            {
                Measures = [.. measures.Select(m => IsIgnoredCondition(m) ? m with { Condition = null } : m)
                    .Select(m => IsIgnoredDecimals(m) ? m with { Decimals = null } : m)]
            }
            : d;

    private static bool IsIgnoredCondition(ReportMeasure? m) => m is { Condition: not null, Kind: "min" or "max" or "countMain" or "countChild" };

    private static bool IsIgnoredDecimals(ReportMeasure? m) => m is { Decimals: not null, Kind: not ("avg" or "median") };

    /// <summary>
    /// 結構檢查：版本、清單與引用不可缺、量值 Id 唯一、量值與分組的組合合法。通過後才能載入模組做後續檢查。
    /// <paramref name="maxTopN"/> 是政策 report.maxTopN 的生效值（null 時只擋技術上限）；<paramref name="existingTopN"/> 是修改前的 N：
    /// 調低政策後只擋這次把 N 加大的存檔（政策設計 §3.5）。
    /// </summary>
    public static List<MessageRef> CheckShape(ReportDefinition d, int maxDays, int? maxTopN = null, int? existingTopN = null, int? maxLines = null, int? existingLines = null)
    {
        var errors = new List<MessageRef>();
        void Add(string literal) => errors.Add(MessageRef.Literal(literal));
        if (d.Version != ReportDefinition.CurrentVersion) Add($"定義版本必須是 {ReportDefinition.CurrentVersion}");
        var task = ReportDatasets.IsTask(d.Dataset);
        if (!task && !ReportDatasets.IsModule(d.Dataset)) Add("資料來源只能是 module、tasks、taskEvents");
        // 任務資料來源沒有主模組：不能合併子模組、不能帶出欄位（看板設計 §7.1）
        if (task && !string.IsNullOrWhiteSpace(d.MainModuleKey)) Add("任務資料來源不能指定主模組");
        if (task && d.Child is not null) Add("任務資料來源不能合併子模組");
        if (!task && string.IsNullOrWhiteSpace(d.MainModuleKey)) Add("主模組必填");
        if (d.Viz is null || !Vizs.Contains(d.Viz)) Add("圖表種類不合法");
        if (d.Columns is null || d.Groups is null || d.Measures is null || d.Filters is null || d.Sort is null)
        {
            Add("欄位、分組、量值、條件、排序清單都必須提供");
            return errors;
        }
        if (d.Columns.Any(c => c is null) || d.Groups.Any(g => g?.Field is null) || d.Measures.Any(m => m is null)
            || d.Filters.Any(f => f?.Field is null || f.Op is null) || d.Sort.Any(s => s?.Key is null)
            || d.Measures.Any(m => m.Id is null || m.Kind is null || (m.Condition is not null && (m.Condition.Field is null || m.Condition.Op is null))))
        {
            Add("清單內容不可有空項目");
            return errors;
        }
        if (d.Child is not null && string.IsNullOrWhiteSpace(d.Child.ModuleKey)) Add("子模組必填");
        if (ReportRunner.AllRefs(d).Concat(d.PrimaryDateField is null ? [] : [d.PrimaryDateField])
            .Any(r => r.Source is not ("main" or "child") || (r.Source == "child" && d.Child is null)))
            Add("欄位來源必須是主模組，或已合併子模組時的子模組");
        if (task && ReportRunner.AllRefs(d).Any(r => r.ViaFieldId is not null)) Add("任務資料來源不能帶出欄位");
        if (d.Columns.Count == 0 && d.Measures.Count == 0) Add("至少要選一個欄位或量值");

        if (d.Measures.Select(m => m.Id).Distinct().Count() != d.Measures.Count || d.Measures.Any(m => m.Id.Length == 0))
            Add("量值 Id 不可空白或重複");
        foreach (var m in d.Measures)
        {
            if (!Kinds.Contains(m.Kind)) Add($"量值 {m.Id} 的種類不合法");
            else if (m.Kind is "sum" or "avg" or "median" or "min" or "max" && m.Field is null) Add($"量值 {m.Id} 需要欄位");
            else if (m.Kind is "ratio" or "countIf" && m.Condition is null) Add($"量值 {m.Id} 需要條件");
            else if (m.Kind == "countChild" && d.Child is null) Add($"量值 {m.Id} 需要合併子模組");
            else if (m.Field?.Source == "main" && m.Condition?.Field.Source == "child") Add($"量值 {m.Id} 的條件不能用子模組欄位");
            if (m.Label is not null && CheckMeasureLabel(m.Id, m.Label) is { } labelError) errors.Add(labelError);
            if (m.Decimals is < 0 or > FieldRules.MaxScale && m.Kind is "avg" or "median") Add($"量值 {m.Id} 的小數位數必須是 0 到 {FieldRules.MaxScale}");
        }

        foreach (var g in d.Groups)
            if (CheckBucket(g.Bucket, g.AgeBreaks) is { } bucketError) Add(bucketError);
        // 分桶以欄位為單位記錄；同一欄位只要用過分桶就只能出現一次，否則兩個分組會互相覆蓋
        if (d.Groups.GroupBy(g => ReportCalculator.KeyOf(g.Field)).Any(g => g.Count() > 1 && g.Any(x => x.Bucket is not null)))
            Add("同一欄位不可用兩種分桶分組");
        foreach (var g in d.Groups)
        {
            if (g.DueSoonDays is not null && g.Bucket is not null) Add("到期標示的日期分組不能同時分桶");
            if (g.DueSoonDays is not null && task) Add("任務資料來源的分組不能標示到期");
            if (g.BlankLabel is { } blank && (blank.Values.Count > I18nNameRules.MaxLocales || I18nText.InvalidLocale(blank.Values.Keys) is not null
                    || blank.Values.Values.Any(v => v is null) || !blank.Values.Values.Any(v => !string.IsNullOrWhiteSpace(v)) || I18nNameRules.TooLong(blank, MaxNameLength)))
                Add($"分組的空值顯示字要有內容、語系正確、每個語系最多 {MaxNameLength} 字、最多 {I18nNameRules.MaxLocales} 個語系");
        }

        if (CheckRange(d.DateRange, maxDays) is { } rangeError) Add(rangeError);
        if (d.DateRange is not null && d.PrimaryDateField is null) Add("設定日期區間需要選主要日期欄位");
        CheckStructure(d, task, maxTopN ?? PolicyCatalog.ReportMaxTopN.Max, existingTopN, errors);
        CheckWindows(d, task, errors);
        CheckLayout(d, task, maxLines ?? PolicyCatalog.ReportMaxStatementLines.Max, existingLines, errors);
        return errors;
    }

    /// <summary>套件驗證用：量值期間與列結構的結構檢查（與存檔同一套，不含模組與權限）。</summary>
    public static List<MessageRef> CheckWindowsAndLayout(ReportDefinition d, int maxLines)
    {
        var errors = new List<MessageRef>();
        var task = ReportDatasets.IsTask(d.Dataset);
        CheckWindows(d, task, errors);
        CheckLayout(d, task, maxLines, null, errors);
        return errors;
    }

    /// <summary>
    /// 分桶：day、week、month、quarter、year，或 age（依日期距基準日分段，s3c K-06）；age 一定要帶合法的分段界線，其他分桶不能帶界線。
    /// </summary>
    private static string? CheckBucket(string? bucket, List<int>? ageBreaks)
    {
        if (bucket == ReportAging.Bucket) return ReportAging.Validate(ageBreaks);
        if (ageBreaks is not null) return "只有帳齡分段（age）才能設定分段界線";
        return bucket is not null && !Buckets.Contains(bucket) ? "分桶只能是 day、week、month、quarter、year、age" : null;
    }

    /// <summary>量值的期間基準（s3b4 設計 §7.1）：五種合法組合；非本期的量值需要主要日期欄位與日期區間。</summary>
    private static void CheckWindows(ReportDefinition d, bool task, List<MessageRef> errors)
    {
        var windowed = d.Measures.Where(m => m.Window is not null).ToList();
        foreach (var m in windowed.Where(m => m.Window!.From is null || m.Window.To is null || !ReportWindows.IsValid(m.Window)))
            errors.Add(MessageRef.Literal($"量值 {m.Id} 的期間不合法"));
        if (windowed.Count == 0 || windowed.All(m => ReportWindows.IsThisPeriod(m.Window))) return;
        if (task) errors.Add(MessageRef.Literal("任務資料來源不支援量值的期間"));
        else if (d.PrimaryDateField is null || d.DateRange is null) errors.Add(MessageRef.Of(MessageText.ReportWindowNeedsRange));
    }

    private static readonly System.Text.RegularExpressions.Regex LineIdPattern = new("^[A-Za-z0-9_-]{1,40}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// 列結構（s3b4 設計 §8.1、§8.2）：只有 statement；groups 必須空、不收小計與前 N 名、圖表只能是表格；欄分組只能一個量值且只能本期（D-16）；
    /// 公式列的引用錯誤與循環指出是哪一列；列數上限讀政策 report.maxStatementLines（調低後只擋增加列數的存檔）。
    /// </summary>
    private static void CheckLayout(ReportDefinition d, bool task, int maxLines, int? existingLines, List<MessageRef> errors)
    {
        if (d.Layout is not { } layout) return;
        void Add(string literal) => errors.Add(MessageRef.Literal(literal));
        if (task) { Add("任務資料來源不支援列結構"); return; }
        if (layout.Kind != ReportLayout.Kinds.Statement) { Add("列結構的種類只能是 statement"); return; }
        if (layout.Lines is null || layout.Lines.Any(l => l is null)) { Add("列結構的列清單必須提供，且不可有空項目"); return; }
        if (d.Groups.Count > 0) Add("列結構報表不能設定分組");
        if (d.Subtotals) Add("列結構報表不能顯示小計");
        if (d.TopN is not null) Add("列結構報表不能設定前 N 名");
        if (d.Viz != "table") Add("列結構報表只能用表格呈現");
        if (d.Measures.Count == 0) Add("列結構報表至少要有一個量值（每個量值一欄）");
        if (layout.Lines.Count == 0) Add("列結構至少要有一列");
        if (layout.Lines.Count > maxLines && layout.Lines.Count > (existingLines ?? 0)) errors.Add(MessageRef.Of(MessageText.ReportStatementTooManyLines, maxLines));

        if (layout.ColumnGroup is { } col)
        {
            if (col.Field is null) Add("欄分組必須指定欄位");
            if (CheckBucket(col.Bucket, col.AgeBreaks) is { } bucketError) Add(bucketError);
            if (d.Measures.Count != 1) Add("設了欄分組就只能有一個量值");
            if (d.Measures.Any(m => !ReportWindows.IsThisPeriod(m.Window))) Add("設了欄分組，量值的期間只能是本期");
        }

        var measureKinds = d.Measures.Select(m => m.Kind).ToList();
        var seen = new HashSet<string>();
        foreach (var (line, i) in layout.Lines.Select((l, i) => (l, i)))
        {
            var name = $"第 {i + 1} 列";
            if (line.Id is null || !LineIdPattern.IsMatch(line.Id)) Add($"{name}的代號只能用英數字、底線、連字號，最多 40 字");
            else if (!seen.Add(line.Id)) Add($"{name}的代號 {line.Id} 重複");
            if (line.Type is not (ReportLine.Types.Heading or ReportLine.Types.Data or ReportLine.Types.Formula)) { Add($"{name}的類型不合法"); continue; }
            if (line.Label is null) Add($"{name}需要名稱");
            else if (CheckMeasureLabel(line.Id ?? name, line.Label) is { } labelError) errors.Add(labelError);
            if (line.Indent is < 0 or > ReportLine.MaxIndent) Add($"{name}的縮排必須是 0 到 {ReportLine.MaxIndent}");
            if (line.Decimals is < 0 or > ReportLine.MaxDecimals) Add($"{name}的小數位數必須是 0 到 {ReportLine.MaxDecimals}");
            if (line.Format is not null && !ReportLine.Formats.Contains(line.Format)) Add($"{name}的格式只能是 number 或 percent");
            var data = line.Type == ReportLine.Types.Data;
            if (!data && (line.Filters is { Count: > 0 } || line.ValueField is not null || line.Expand is not null || line.Negate))
                Add($"{name}不是資料列，不能設定條件、數值欄位、展開或反號");
            if (line.Type != ReportLine.Types.Formula && !string.IsNullOrEmpty(line.Expression)) Add($"{name}不是公式列，不能有運算式");
            if (line.Filters?.Any(f => f?.Field is null || f.Op is null) == true) Add($"{name}的條件不可有空項目");
            if (line.ValueField is not null && measureKinds.Any(k => k is not ("sum" or "avg" or "median" or "min" or "max")))
                Add($"{name}改用數值欄位時，所有量值都必須是加總、平均、中位數、最小或最大");
            if (line.Expand is not null && line.Expand.Field is null) Add($"{name}的展開欄位必須指定");
        }
        if (layout.Lines.All(l => l.Id is not null))
            foreach (var issue in StatementFormulas.Validate(layout.Lines))
            {
                var line = layout.Lines[issue.LineIndex];
                var label = line.Label?.Values.Values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? line.Id;
                errors.Add(issue.Problem switch
                {
                    StatementFormulas.Problem.Missing => MessageRef.Of(MessageText.ReportStatementFormulaMissing, issue.LineIndex + 1, label),
                    StatementFormulas.Problem.Heading => MessageRef.Of(MessageText.ReportStatementFormulaHeading, issue.LineIndex + 1, label),
                    StatementFormulas.Problem.Self => MessageRef.Of(MessageText.ReportStatementFormulaSelf, issue.LineIndex + 1, label),
                    StatementFormulas.Problem.Cycle => MessageRef.Of(MessageText.ReportStatementFormulaCycle, issue.LineIndex + 1, label),
                    _ => MessageRef.Of(MessageText.ReportStatementFormulaSyntax, issue.LineIndex + 1, label, issue.Message ?? ""),
                });
            }
    }

    /// <summary>分組小計與前 N 名（s3b3 設計 §5、§6）。「其他」能不能用要看分組欄位型別，見 <see cref="CheckOthers"/>。</summary>
    private static void CheckStructure(ReportDefinition d, bool task, int maxTopN, int? existingTopN, List<MessageRef> errors)
    {
        if (d.Subtotals && d.Groups.Count < 2) errors.Add(MessageRef.Literal("顯示各層小計需要兩個以上的分組"));
        if (d.TopN is not { } top) return;
        if (top.N < 1 || (top.N > maxTopN && top.N > (existingTopN ?? 0))) errors.Add(TopNOutOfRange(maxTopN));
        if (top.By is null || d.Measures.All(m => m.Id != top.By)) errors.Add(MessageRef.Literal("前 N 名要依一個已選的量值排名"));
        if (top.Scope is not (ReportTopN.Scopes.All or ReportTopN.Scopes.PerParent)) errors.Add(MessageRef.Literal("前 N 名的範圍只能是全部或每個上層分組內"));
        else if (top.Scope == ReportTopN.Scopes.PerParent && d.Groups.Count < 2) errors.Add(MessageRef.Literal("每個上層分組內的前 N 名需要兩個以上的分組"));
        if (d.Groups.Count == 0) errors.Add(MessageRef.Literal("前 N 名需要至少一個分組"));
        if (top.Others && d.Measures.All(m => !ReportRanking.AdditiveKinds.Contains(m.Kind))) errors.Add(MessageRef.Literal("沒有可相加的量值，不能把其餘併成『其他』"));
    }

    /// <summary>
    /// 併「其他」的條件（U-09）：結果需要去重說明（合併子模組或依多選欄位分組）時各組相加不等於總計，相減會錯，不能開。
    /// 要看分組欄位型別，所以在欄位解析後才檢查；沒開「其他」回 null。
    /// </summary>
    public static MessageRef? CheckOthers(ReportDefinition d, ReportModuleSet set)
    {
        if (d.TopN is not { Others: true }) return null;
        var multiGroup = d.Groups.Any(g =>
        {
            var side = g.Field.Source == "main" ? set.Main : set.Child;
            return side is not null && g.Field.ViaFieldId is null && Active(side.Module, g.Field.FieldId) is { Type: FieldType.MultiEnum };
        });
        return ReportCalculator.NeedsDedupedNote(d.Measures, d.Child is not null, multiGroup) ? MessageRef.Of(MessageText.ReportTopNOthersDeduped) : null;
    }

    /// <summary>
    /// 依模組 metadata 與觀看者權限檢查，回傳錯誤與條件值正規化後的定義。觀看者看不到的欄位視同不存在。
    /// 運算子與條件值沿用欄位型別 handler（與列表篩選相同），正規化後的值才存檔；不帶偏移的日期時間條件值視為營運時區（<paramref name="businessOffset"/>）的牆上時間。
    /// </summary>
    public static (List<string> Errors, ReportDefinition? Normalized) Check(
        ReportDefinition d, ReportModuleSet set, FieldTypeRegistry registry, IReadOnlySet<string> userIds, int maxDays, TimeSpan businessOffset)
    {
        var errors = new List<string>();
        if (set.Main is null) return (["主模組不存在或未啟用"], null);
        if (ModuleRelations.IsDetail(set.Main.Module)) return (["明細模組不能當主模組"], null);
        if (d.Child is not null)
        {
            if (set.Child is null) return (["子模組不存在或未啟用"], null);
            var link = Active(set.Child.Module, d.Child.LinkFieldId);
            if (link is not { Type: FieldType.Reference, Config.RefTarget: { Kind: ReferenceTarget.ModuleKind } target } || target.Key != set.Main.Module.Key
                || !set.Child.Perms.CanSee(link))
                errors.Add("合併欄位必須是子模組指回主模組的參照欄位");
        }

        var excluded = new Dictionary<long, IReadOnlySet<long>>();
        bool IsExcluded(ReportSide side, Field f) =>
            (excluded.TryGetValue(side.Module.Id, out var ids) ? ids : excluded[side.Module.Id] = ReportFieldEligibility.ExcludedFieldIds(side.Module, side.DetailRollups)).Contains(f.Id);

        Field? Resolve(ReportFieldRef r)
        {
            var side = r.Source == "main" ? set.Main : set.Child;
            if (side is null) { errors.Add("欄位來源不存在"); return null; }
            Field? field;
            ReportSide owner = side;
            if (r.ViaFieldId is null) field = Active(side.Module, r.FieldId);
            else
            {
                // 帶出只走一層：Via 必須是來源模組自己的參照欄位
                var via = Active(side.Module, r.ViaFieldId.Value);
                if (via is not { Type: FieldType.Reference, Config.RefTarget: { } target } || !side.Perms.CanSee(via)) { errors.Add($"帶出的參照欄位 {r.ViaFieldId} 不存在或無權限"); return null; }
                if (target.Kind == ReferenceTarget.EntityKind) field = r.FieldId == 0 ? via : null;
                else if (set.Targets.TryGetValue(ReportTargetKey.Of(via), out var t)) { owner = t; field = Active(t.Module, r.FieldId); }
                else { errors.Add("帶出的目標模組不存在或未啟用"); return null; }
            }
            if (field is null || !owner.Perms.CanSee(field)) { errors.Add($"欄位 {r.FieldId} 不存在、未啟用或無權限"); return null; }
            // 帶出只走一層：目標模組的欄位不能再是參照欄位
            if (field is { Type: FieldType.Reference } && owner != side) { errors.Add($"帶出的欄位 {r.FieldId} 不能再是參照欄位"); return null; }
            if (IsExcluded(owner, field)) { errors.Add($"欄位 {r.FieldId} 不能用於報表（彙總欄位或引用彙總的公式）"); return null; }
            return field;
        }

        var task = ReportDatasets.IsTask(d.Dataset);
        foreach (var r in ReportRunner.AllRefs(d).DistinctBy(ReportCalculator.KeyOf))
        {
            // 任務目錄含下鑽固定欄，定義只能引用這個資料來源可選的欄位
            if (task && !TaskReportFields.Selectable(d.Dataset!).Contains(r.FieldId)) errors.Add($"欄位 {r.FieldId} 不能用於這個資料來源");
            else Resolve(r);
        }

        foreach (var g in d.Groups)
        {
            if (Resolve(g.Field) is not { } f) continue;
            if (!ReportFieldEligibility.CanGroup(f)) errors.Add($"欄位 {g.Field.FieldId} 不能分組");
            if (g.Bucket is not null && !IsDateLike(f)) errors.Add($"欄位 {g.Field.FieldId} 不是日期欄位，不能分桶");
            if (g.DueSoonDays is not null && !IsDateOnly(f)) errors.Add($"欄位 {g.Field.FieldId} 不是日期欄位，不能標示到期");
            if (g.DueSoonDays is not null && Resolve(g.DueSoonDays) is { } days && days.Type is not (FieldType.Integer or FieldType.Decimal)
                && !(days.Type == FieldType.Formula && days.Config.ResultType != "date"))
                errors.Add($"到期標示的天數欄位 {g.DueSoonDays.FieldId} 必須是數字欄位");
        }
        foreach (var m in d.Measures.Where(m => m.Field is not null))
        {
            if (Resolve(m.Field!) is not { } f) continue;
            if (m.Kind is "sum" or "avg" or "median" && !ReportFieldEligibility.CanSum(f)) errors.Add($"量值 {m.Id} 的欄位不能加總、平均或取中位數");
            if (m.Kind is "min" or "max" && !ReportFieldEligibility.CanMinMax(f)) errors.Add($"量值 {m.Id} 的欄位不能取最小或最大");
        }
        if (d.PrimaryDateField is not null && Resolve(d.PrimaryDateField) is { } primary && !IsDateLike(primary))
            errors.Add("主要日期欄位必須是日期或日期時間");
        if (d.Layout is { } layoutDef)
        {
            if (layoutDef.ColumnGroup is { } colGroup && Resolve(colGroup.Field) is { } colField)
            {
                if (!ReportFieldEligibility.CanGroup(colField)) errors.Add($"欄位 {colGroup.Field.FieldId} 不能分組");
                if (colGroup.Bucket is not null && !IsDateLike(colField)) errors.Add($"欄位 {colGroup.Field.FieldId} 不是日期欄位，不能分桶");
            }
            foreach (var line in layoutDef.Lines)
            {
                if (line.Expand is { } expand && Resolve(expand.Field) is { } expandField && !ReportFieldEligibility.CanGroup(expandField))
                    errors.Add($"欄位 {expand.Field.FieldId} 不能用來展開");
                if (line.ValueField is { } valueField && Resolve(valueField) is { } vf && !ReportFieldEligibility.CanSum(vf) && !ReportFieldEligibility.CanMinMax(vf))
                    errors.Add($"欄位 {valueField.FieldId} 不能當作數值欄位");
            }
        }

        ReportFilter? Normalize(ReportFilter f)
        {
            if (Resolve(f.Field) is not { } field) return null;
            var handler = registry.Get(field.Type);
            // 是我、帳號啟用中（H-09）：存原始運算子，執行時依讀者改寫成 in（ReportRunner.ExpandRunTimeOperatorsAsync）
            if (Operators.TryGetValue(f.Op, out var viewerOp) && ViewerOperators.Applies(field, viewerOp))
            {
                var flag = f.Value is { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } ? null : f.Value;
                var ok = viewerOp == FilterOperator.IsMe ? flag is null : flag is { ValueKind: JsonValueKind.True or JsonValueKind.False };
                if (!ok) { errors.Add($"欄位 {f.Field.FieldId} 的條件值格式錯誤"); return null; }
                return f with { Value = flag };
            }
            var inTree = f.Op == InTreeOp && IsDepartmentReference(field);
            var op = inTree ? FilterOperator.In : Operators.GetValueOrDefault(f.Op);
            if (!inTree && (!Operators.ContainsKey(f.Op) || !handler.OperatorsFor(field).Contains(op)))
            {
                errors.Add($"欄位 {f.Field.FieldId} 不支援運算子 {f.Op}");
                return null;
            }
            if (NormalizeValue(field, handler, op, f.Value, registry, userIds, maxDays, businessOffset) is not { } value)
            {
                errors.Add($"欄位 {f.Field.FieldId} 的條件值格式錯誤");
                return null;
            }
            return f with { Value = value.Value };
        }

        var filters = d.Filters.Select(Normalize).ToList();
        var measures = d.Measures.Select(m => m.Condition is null ? m : m with { Condition = Normalize(m.Condition) ?? m.Condition }).ToList();
        var layout = d.Layout is null ? null : d.Layout with
        {
            Lines = [.. d.Layout.Lines.Select(l => l.Filters is null ? l : l with { Filters = [.. l.Filters.Select(f => Normalize(f) ?? f)] })],
        };
        if (errors.Count > 0) return (errors, null);
        // 明寫 module 存成 null、任務資料來源的主模組存成 ""：與不帶 dataset 的定義逐字相同（J23）
        return (errors, d with
        {
            Filters = filters.Select(f => f!).ToList(), Measures = measures, Layout = layout,
            Dataset = task ? d.Dataset : null, MainModuleKey = task ? "" : d.MainModuleKey,
        });
    }

    /// <summary>正規化後的條件值；Value 為 null 表示沒有值（isEmpty 類）。</summary>
    private readonly record struct Norm(JsonElement? Value);

    private static Field? Active(Module m, long id) =>
        m.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == id && f.Status == FieldStatus.Active);

    /// <summary>只有日期（不含日期時間）：到期標示以「天」比較。</summary>
    internal static bool IsDateOnly(Field f) => f.Type == FieldType.Date || (f.Type == FieldType.Formula && f.Config.ResultType == "date");

    internal static bool IsDateLike(Field f) =>
        f.Type is FieldType.Date or FieldType.DateTime || (f.Type == FieldType.Formula && f.Config.ResultType == "date");

    /// <summary>回傳 null 代表格式錯誤；有效但無值（isEmpty）回 (null)。結構與 <c>ConditionParser.ParseValue</c> 相同。</summary>
    private static Norm? NormalizeValue(
        Field field, IFieldTypeHandler handler, FilterOperator op, JsonElement? value, FieldTypeRegistry registry, IReadOnlySet<string> userIds, int maxDays,
        TimeSpan businessOffset)
    {
        if (value is { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined }) value = null;
        switch (op)
        {
            case FilterOperator.IsEmpty or FilterOperator.IsNotEmpty or FilterOperator.BeforeToday:
                return value is null ? new Norm(null) : null;
            case FilterOperator.WithinNextDays or FilterOperator.WithinLastDays:
                return value is { ValueKind: JsonValueKind.Number } n && n.TryGetInt32(out var days) && days >= 0 && days <= maxDays ? new Norm(value) : null;
            case FilterOperator.Contains or FilterOperator.StartsWith:
                return value is { ValueKind: JsonValueKind.String } s && s.GetString()!.Length is >= 1 and <= MaxTextLength ? new Norm(value) : null;
            case FilterOperator.In or FilterOperator.NotIn:
                if (value is not { ValueKind: JsonValueKind.Array } list || list.GetArrayLength() is < 1 or > ConditionParser.MaxListItems) return null;
                var elementHandler = field.Type == FieldType.MultiEnum ? registry.Get(FieldType.Enum) : handler;
                return Many(list.EnumerateArray(), field, elementHandler, registry, userIds, businessOffset);
            case FilterOperator.Between:
                return value is { ValueKind: JsonValueKind.Array } pair && pair.GetArrayLength() == 2
                    ? Many(pair.EnumerateArray(), field, handler, registry, userIds, businessOffset) : null;
            default:
                return value is { } v && One(v, field, handler, registry, userIds, businessOffset) is { } one ? new Norm(one) : null;
        }
    }

    private static Norm? Many(
        IEnumerable<JsonElement> items, Field field, IFieldTypeHandler handler, FieldTypeRegistry registry, IReadOnlySet<string> userIds,
        TimeSpan businessOffset)
    {
        var result = new List<JsonElement>();
        foreach (var item in items)
        {
            if (One(item, field, handler, registry, userIds, businessOffset) is not { } one) return null;
            result.Add(one);
        }
        return new Norm(JsonSerializer.SerializeToElement(result));
    }

    private static JsonElement? One(
        JsonElement value, Field field, IFieldTypeHandler handler, FieldTypeRegistry registry, IReadOnlySet<string> userIds, TimeSpan businessOffset)
    {
        if (field.Type == FieldType.DateTime && value.ValueKind == JsonValueKind.String)
        {
            var s = value.GetString()!;
            // 只給日期是一整天（runner 的 Span）；沒帶偏移的時間就是營運時區的牆上時間，補上營運偏移再走 handler
            if (DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) return value;
            if (NoOffsetDateTime.IsMatch(s)) value = JsonSerializer.SerializeToElement(s + PolicyCatalog.FormatUtcOffset(businessOffset));
        }
        var normalizer = handler.Type switch
        {
            FieldType.Formula or FieldType.Rollup => registry.Get(field.Config.ResultType == "date" ? FieldType.Date : FieldType.Decimal),
            FieldType.AutoNumber => registry.Get(FieldType.Text),
            _ => handler,
        };
        var ids = field.Options.Select(o => o.Id).ToHashSet();
        var seq = field.Options.ToDictionary(o => o.Id, o => o.Sequence);
        var result = normalizer.Normalize(value, field, new FieldTypeContext(ids, ids, seq, null, userIds, EnforceWriteLimits: false));
        return result is { IsValid: true, Value: { } v } ? v : null;
    }
}
