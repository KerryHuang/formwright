using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Domain.Policies;

namespace DynamicModules.Application.Dynamic.AppService;

/// <summary>
/// 套件的政策上限檢查（全系統生效值）：任務規則（A1、A2）、簽核（A3、A37）、設計上限（A16）、期間鎖定組數（A43）、列結構報表的列數（report.maxStatementLines）。匯入、開啟、主檔合併共用；
/// 靜態的 <see cref="AppPackageValidator.Validate"/> 不讀資料庫，所以這些數量檢查不在那裡，內建套件啟動時也不檢查。
/// </summary>
public sealed class PackageLimitReader(IPolicyReader policies)
{
    /// <param name="existingStatementLines">升級時：現況每份報表（報表代號）的列結構列數。政策調低後既有報表照常，只有列數增加才擋（同報表存檔的規則）；匯入與開啟沒有既有報表，傳 null。</param>
    public async Task<IReadOnlyList<string>> ErrorsAsync(
        AppPackageData p, CancellationToken ct, IReadOnlyDictionary<string, int>? existingStatementLines = null)
    {
        var errors = new List<string>(AppPackageValidator.TaskRuleLimitErrors(p,
            await policies.IntAsync(PolicyCatalog.TaskMaxRulesPerPackage, null, ct), await policies.IntAsync(PolicyCatalog.TaskMaxTasksPerRule, null, ct)));
        if (p.ApprovalFlows.Count > 0)
            errors.AddRange(AppPackageValidator.ApprovalLimitErrors(p, await AppOpenPlanner.SystemApprovalLimitsAsync(policies, ct)));
        errors.AddRange(AppPackageValidator.DesignLimitErrors(p, await DesignLimitsAsync(ct)));
        // 期間鎖定組數（s3b 設計 §10，政策 A43）：套件內也照全系統上限檢查
        if (p.PeriodLocks is { Count: > 0 } locks && locks.Count > await policies.IntAsync(PolicyCatalog.DesignMaxPeriodLockGroups, null, ct))
            errors.Add($"periodLocks: 最多 {await policies.IntAsync(PolicyCatalog.DesignMaxPeriodLockGroups, null, ct)} 個");
        // 列結構報表的列數（s3b4）：讀目前生效的政策，不是技術範圍的上界；靜態驗證只擋技術上界
        var maxLines = await policies.IntAsync(PolicyCatalog.ReportMaxStatementLines, null, ct);
        for (var i = 0; i < p.Reports.Count; i++)
            if (p.Reports[i]?.Definition?.Layout?.Lines is { } lines && lines.Count > maxLines
                && lines.Count > (existingStatementLines?.GetValueOrDefault(p.Reports[i].Code ?? "") ?? 0))
                errors.Add($"reports[{i}].definition.layout.lines: 最多 {maxLines} 列");
        return errors;
    }

    /// <summary>只有模組段的定義（AI 整份定義，mcp3 設計 §7.2、T-05）：沿用同一組設計上限政策，不另設。</summary>
    public async Task<IReadOnlyList<string>> ModuleErrorsAsync(IReadOnlyList<TemplateService.Data.TemplateModule> modules, CancellationToken ct) =>
        AppPackageValidator.ModuleLimitErrors(modules, await DesignLimitsAsync(ct));

    private async Task<DesignLimits> DesignLimitsAsync(CancellationToken ct) => new(
        await policies.IntAsync(PolicyCatalog.DesignMaxGroupsPerPackage, null, ct),
        await policies.IntAsync(PolicyCatalog.DesignMaxModulesPerPackage, null, ct),
        await policies.IntAsync(PolicyCatalog.DesignMaxFieldsPerModule, null, ct),
        await policies.IntAsync(PolicyCatalog.DesignMaxOptionsPerField, null, ct),
        await policies.IntAsync(PolicyCatalog.DesignMaxRulesPerModule, null, ct),
        await policies.IntAsync(PolicyCatalog.DesignMaxViewsPerModule, null, ct),
        await policies.IntAsync(PolicyCatalog.DesignMaxIntegrationsPerPackage, null, ct),
        await policies.IntAsync(PolicyCatalog.DesignMaxApprovalFlowsPerPackage, null, ct));
}
