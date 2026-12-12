using System.Text.RegularExpressions;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Common;

/// <summary>
/// T-HR12 的原始碼面（HRM 設計 §8.4）：記錄的可見範圍只由範圍物件翻成述詞（SQL 的 <c>ScopeSql</c>、EF 的 <c>RecordScopeQuery</c>），
/// 單筆一律經 <c>ListVisibleIdsAsync</c>；其他地方不准拿 <c>OwnerUserId</c> 比對當範圍判斷，也不准再出現舊的 <c>OwnerUserIds</c>。
/// 白名單只放「不是記錄」的實體（檢視、儀表板、報表、任務檢視的擁有者）與種子、寫入時的賦值。
/// </summary>
public class RecordScopeSourceGuardTests
{
    private static readonly Regex Comparison = new(@"OwnerUserId\s*(==|!=)|Contains\([^)]*\.OwnerUserId\)|""OwnerUserId""\s+IN", RegexOptions.Compiled);

    /// <summary>檔名（不含路徑）→ 理由。</summary>
    private static readonly Dictionary<string, string> Allowed = new()
    {
        ["ScopeSql.cs"] = "範圍物件翻 SQL 述詞（唯一出處）",
        ["RecordScopeQuery.cs"] = "範圍物件翻 EF 述詞（唯一出處）",
        ["DashboardRepository.cs"] = "儀表板的擁有者",
        ["DashboardAccess.cs"] = "儀表板的擁有者",
        ["DesignTextRepository.cs"] = "共用檢視與儀表板（擁有者為 null）",
        ["ListViewRepository.cs"] = "清單檢視的擁有者",
        ["TaskViewRepository.cs"] = "任務檢視的擁有者",
        ["ReportRepository.cs"] = "報表的擁有者",
        ["TaskViewAccess.cs"] = "任務檢視的擁有者",
        ["TaskViewHandlers.cs"] = "任務檢視的擁有者",
        ["SeedData.cs"] = "舊資料搬移種子",
        ["BuiltInReportSync.cs"] = "內建報表沒有擁有者",
        ["GetDashboardsHandler.cs"] = "報表的擁有者（儀表板候選）",
        ["ReportAccess.cs"] = "報表的擁有者",
        ["ReportResponses.cs"] = "報表的擁有者",
        ["SetReportSharesHandler.cs"] = "報表的擁有者",
        ["UpdateReportHandler.cs"] = "報表的擁有者",
        ["DeleteReportHandler.cs"] = "報表的擁有者",
        ["McpDesignCommands.cs"] = "報表的擁有者",
        ["ViewReadAccess.cs"] = "清單檢視的擁有者",
        ["ViewResponses.cs"] = "清單檢視的擁有者",
    };

    private static IEnumerable<string> Sources() =>
        Directory.EnumerateFiles(Path.Combine(BuiltinServerTextTests.RepoRoot(), "backend", "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}")
                        && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"));

    [Fact]
    public void OwnerComparisons_OnlyInScopeTranslators()
    {
        var hits = Sources()
            .SelectMany(f => File.ReadLines(f).Select((line, i) => (File: f, Line: i + 1, Text: line.Trim())))
            .Where(x => !x.Text.StartsWith("//", StringComparison.Ordinal) && Comparison.IsMatch(x.Text))
            .Where(x => !Allowed.ContainsKey(Path.GetFileName(x.File)))
            .Select(x => $"{Path.GetFileName(x.File)}:{x.Line} {x.Text}")
            .ToList();
        hits.Should().BeEmpty("記錄的範圍判斷一律經範圍物件（RecordScope）與 ListVisibleIdsAsync");
        Sources().Should().Contain(f => Path.GetFileName(f) == "ScopeSql.cs", "掃描路徑要對（缺席不等於通過）");
    }

    [Fact]
    public void LegacyOwnerUserIds_Gone()
    {
        // 只看程式碼，不看註解（RecordScope 的說明提到它取代了舊屬性）
        Sources().Where(f => File.ReadLines(f).Any(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal) && l.Contains("OwnerUserIds", StringComparison.Ordinal)))
            .Select(Path.GetFileName).Should().BeEmpty();
    }
}
