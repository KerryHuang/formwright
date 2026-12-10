using System.Text.Json;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Reports;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// s3b4 審查必修：套件裡列結構報表的列數讀目前生效的政策 report.maxStatementLines（匯入、開啟、升級預覽共用 <see cref="PackageLimitReader"/>），
/// 不是技術範圍的上界；升級時既有報表列數沒增加照過，只有增加才擋（同報表存檔的規則）。
/// </summary>
public class StatementLinesPackagePolicyTests : ReportTestBase
{
    [Fact]
    public async Task Package_StatementLines_ReadTheEffectivePolicy_ExistingReportsOnlyChecksGrowth()
    {
        await Arrange();
        var sales = AppCatalog.Load(AppCatalog.DefaultDirectory).BuiltIns.Single(p => p.Manifest.Id == "sales");
        var summary = sales.Reports.Single(r => r.Code == "orderSummaryMonthly");
        AppPackageData WithLines(int count)
        {
            var heading = summary.Definition.Layout!.Lines.First();
            var lines = Enumerable.Range(0, count).Select(i => heading with { Id = $"h{i}" }).ToList();
            var report = summary with { Definition = summary.Definition with { Layout = summary.Definition.Layout with { Lines = lines } } };
            return sales with { Reports = [.. sales.Reports.Where(r => r.Code != summary.Code), report] };
        }
        async Task<List<string>> Errors(int count, IReadOnlyDictionary<string, int>? existing = null) =>
            [.. (await Svc<PackageLimitReader>().ErrorsAsync(WithLines(count), CancellationToken.None, existing)).Where(e => e.Contains("layout.lines"))];

        (await Errors(100)).Should().BeEmpty("出廠上限 200");
        (await Send(new UpdateSystemPolicyRequest(PolicyCatalog.ReportMaxStatementLines.Code, JsonSerializer.SerializeToElement(50)))).IsSuccess.Should().BeTrue();
        Svc<IPolicyReader>().Invalidate();

        (await Errors(100)).Should().ContainSingle().Which.Should().Contain("最多 50 列", "匯入與開啟讀目前生效的政策，不是技術範圍的上界 500");
        (await Errors(50)).Should().BeEmpty();
        var existing = new Dictionary<string, int> { [summary.Code] = 100 };
        (await Errors(100, existing)).Should().BeEmpty("升級：既有報表列數沒增加照過");
        (await Errors(101, existing)).Should().ContainSingle("只有增加才擋");
        (await Errors(60, new Dictionary<string, int> { ["other"] = 100 })).Should().ContainSingle("別份報表的既有列數不能拿來放行");
    }
}
