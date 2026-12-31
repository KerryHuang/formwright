using DynamicModules.ApplicationTests.Common;
using DynamicModules.Domain.Authorization;
using System.Text.RegularExpressions;
using DynamicModules.Domain.Reports;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Persistence.Dynamic.Dialects;
using DynamicModules.Persistence.Dynamic.Query;
using DynamicModules.Persistence.Repositories.Dynamic;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// 報表資料庫端聚合設計 §6 保證方式第 2 項的 SQL 文字測試：報表測試裡每一次走到 SQL 路徑的計畫，
/// 先用 <see cref="ReportQueryBuilder"/> 產生所有可能的 SQL（每個候選驅動條件、分組與總計、縮小的主記錄與子記錄、探測），
/// 斷言每個 Dynamic_Record 別名都帶 ModuleId、DeleteFlag = false（布林走 dialect）與該身分的範圍，值全在參數裡；通過才交給真正的 repository。
/// 掛在 <see cref="ReportTestBase"/> 上，所以權限矩陣的每個身分、每個情境都會檢查到。
/// </summary>
public sealed class ScopeCheckingReportQueries(ReportQueryRepository inner, ISqlDialect dialect) : IReportQueryRepository
{
    /// <summary>SQL 裡允許出現的字串常數：空字串、是否欄位的鍵、日期分桶的格式與修飾詞（SQLite 與 PostgreSQL 的 to_char）。條件值、擁有者 id 都必須是參數。</summary>
    private static readonly HashSet<string> AllowedLiterals =
    [
        "", "true", "false", "-3 days", "weekday 4", "%Y", "%Y-%m", "%j", "%m", "-W", "-Q", "%02d",
        "YYYY-MM-DD", "IYYY-\"W\"IW", "YYYY-MM", "YYYY-\"Q\"Q", "YYYY",
    ];

    // 引號可有可無：漏加引號的別名也要被抓來檢查範圍（fail-closed），不能因為認不出來就略過
    private static readonly Regex RecordAlias = new(@"(?<!\w)""?Dynamic_Record""?\s+(?:INDEXED BY \w+\s+)?(\w+)", RegexOptions.Compiled);
    private static readonly Regex Literal = new("'([^']*)'", RegexOptions.Compiled);

    /// <summary>本次測試有幾次計畫通過檢查並送進資料庫（聚合、縮小）。</summary>
    public int Checked { get; private set; }

    /// <summary>本次測試送進資料庫的聚合查詢次數（只算 AggregateAsync，不含縮小載入）。</summary>
    public int Aggregates { get; private set; }

    public Task<ReportSqlOutcome> AggregateAsync(ReportSqlQuery query, CancellationToken ct)
    {
        Aggregates++;
        foreach (var driver in Drivers(query.Filters))
            foreach (var total in new[] { false, true })
                ShouldBeScoped(ReportQueryBuilder.Aggregate(query, driver, total, dialect), new() { ["r"] = query.Main });
        ProbesShouldBeScoped(query.Checks, query.Main);
        Checked++;
        return inner.AggregateAsync(query, ct);
    }

    public Task<ReportNarrowedRecords> ListNarrowedAsync(
        ReportSqlScope main, ReportSqlNarrowing narrowing, ReportSqlScope? child, long linkFieldId, int limit, CancellationToken ct)
    {
        foreach (var driver in Drivers(narrowing.Filters))
        {
            ShouldBeScoped(ReportQueryBuilder.Narrow(main, narrowing.Filters, driver, limit, dialect), new() { ["r"] = main });
            if (child is not null)
                ShouldBeScoped(ReportQueryBuilder.NarrowChildren(main, narrowing.Filters, driver, limit, child, linkFieldId, dialect),
                    new() { ["r"] = main, ["c"] = child });
        }
        ProbesShouldBeScoped(narrowing.Checks, main);
        Checked++;
        return inner.ListNarrowedAsync(main, narrowing, child, linkFieldId, limit, ct);
    }

    /// <summary>不用驅動（掃模組）加上每個可當驅動的條件：repository 執行時挑哪一個都要符合。</summary>
    private static IEnumerable<ReportSqlCondition?> Drivers(IReadOnlyList<ReportSqlCondition> filters) =>
        new ReportSqlCondition?[] { null }.Concat(filters.Where(ReportQueryBuilder.CanDrive));

    private void ProbesShouldBeScoped(IReadOnlyList<ReportSqlCheck> checks, ReportSqlScope scope)
    {
        foreach (var check in checks)
            ShouldBeScoped(ReportQueryBuilder.Probe(check, scope, dialect), new() { ["r"] = scope });
    }

    private void ShouldBeScoped(ReportQueryBuilder.Built built, Dictionary<string, ReportSqlScope> scopes)
    {
        var sql = built.Sql;
        // 明細範圍的「連回上層」子查詢先逐段比對，再從文字拿掉；剩下的 Dynamic_Record 別名都要有已知的範圍
        var outer = sql;
        foreach (var (alias, scope) in scopes.Where(s => ParentOf(s.Value.Records) is not null))
            outer = Regex.Replace(outer, Fragment(scope.Records, Regex.Escape(alias)), "");
        var aliases = RecordAlias.Matches(outer).Select(m => m.Groups[1].Value).ToList();
        aliases.Should().NotBeEmpty(sql);
        foreach (var alias in aliases)
        {
            scopes.Should().ContainKey(alias, $"每個 Dynamic_Record 別名都要有已知的範圍：{sql}");
            var scope = scopes[alias];
            // 範圍片段必須連續出現、名單參數個數與範圍相同；後面不能接任何放寬的條件
            var fragment = Fragment(scope.Records, alias);
            var notDeleted = Regex.Escape(dialect.Bool(false));
            Regex.IsMatch(sql, $@"\b{alias}\.""ModuleId"" = @p\d+ AND {alias}\.""DeleteFlag"" = {notDeleted}{fragment}(?! OR )").Should().BeTrue($"{alias} 的範圍不完整（{scope.Records.Canonical()}）：{sql}");
            if (OwnRowsOf(scope.Records).Owners() is null)
                sql.Should().NotContain($"{alias}.\"OwnerUserId\"", "範圍為全部時不加擁有者條件：" + sql);
        }
        sql.Should().NotContain(" OR ", "產生器不用 OR，出現就可能放寬範圍：" + sql);
        foreach (Match m in Literal.Matches(sql))
            AllowedLiterals.Should().Contain(m.Groups[1].Value, $"值必須走參數，不能寫進 SQL：{sql}");
        foreach (var name in built.Parameters.ParameterNames)
            sql.Should().Contain("@" + name, "每個參數都要被用到");
    }

    /// <summary>明細模組的範圍：第一個子句是「連回上層」。其他形狀回 null。</summary>
    private static ParentIn? ParentOf(RecordScope scope) => scope.Clauses is [[ParentIn parent], ..] ? parent : null;

    /// <summary>「連回上層」以外、套在列自己身上的條件；不是單純的建立者名單時 <see cref="ScopeTestKit.Owners(RecordScope)"/> 會丟例外。</summary>
    private static RecordScope OwnRowsOf(RecordScope scope) => ParentOf(scope) is null ? scope
        : scope.Clauses.Skip(1).Aggregate(RecordScope.All, (all, clause) => all.And(RecordScope.AnyOf(clause)));

    /// <summary>範圍在 SQL 裡該有的片段（正規表示式，含前導 AND）：建立者名單的參數個數相同；明細逐層連回未刪除、屬於上層模組的記錄。</summary>
    private string Fragment(RecordScope scope, string alias)
    {
        if (ParentOf(scope) is { } p)
        {
            p.AllowDeletedParent.Should().BeFalse("報表不接受已刪除的上層");
            var any = @"sc\d+";
            return $@" AND \(EXISTS \(SELECT 1 FROM ""Dynamic_RecordIndex"" {any} WHERE {any}\.""RecordId"" = {alias}\.""Id"" AND {any}\.""FieldId"" = @p\d+ "
                   + $@"AND {any}\.""RefKey"" IN \(SELECT CAST\({any}\.""Id"" AS TEXT\) FROM ""Dynamic_Record"" {any} WHERE {any}\.""DeleteFlag"" = {Regex.Escape(dialect.Bool(false))} "
                   + $@"AND {any}\.""ModuleId"" IN \(SELECT {any}\.""Id"" FROM ""Dynamic_Module"" {any} WHERE {any}\.""Key"" = @p\d+\){Fragment(p.Parent, any)}\)\)\)"
                   + Fragment(OwnRowsOf(scope), alias);
        }
        return scope.Owners() switch
        {
            null => "",
            { Count: 0 } => @" AND \(1 = 0\)",
            { Count: var n } => $@" AND \({alias}\.""OwnerUserId"" IN \(@p\d+{string.Concat(Enumerable.Repeat(@", @p\d+", n - 1))}\)\)",
        };
    }
}
