using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.ImportService.Data;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.Rollups;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.ImportService.Commands.ImportRecords;

/// <summary>確認匯入（決策 6）：不信任前一次預覽，重新驗證；任何一列有錯整批不寫。</summary>
public class ImportRecordsHandler(
    ImportPlanner planner, RecordCreator creator, RollupRecalc rollups, IEventRepository events, IRecordRepository records, IUnitOfWork uow)
    : IRequestHandler<ImportRecordsRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(ImportRecordsRequest request, CancellationToken ct)
    {
        var (plan, failure) = await planner.PlanAsync(request.ModuleKey, request.Content, ct);
        if (plan is null) return failure!;
        // 匯入沒有走完整的新增流程，不能觸發事件；有啟用中的事件以此模組為來源就先拒絕（fail-closed，設計 §4.8）
        if ((await events.ListActiveBySourceAsync(plan.Module.Id, ct)).Count > 0)
            return ServiceResult.Invalid(new Dictionary<string, string[]> { ["moduleKey"] = ["此模組有自動動作，不支援匯入"] });
        var errors = plan.Rows
            .SelectMany(r => r.Errors.Select(e => (Key: $"rows[{r.Line}].{e.Key}", e.Value)))
            .ToDictionary(e => e.Key, e => e.Value);
        if (errors.Count > 0) return ServiceResult.Invalid(errors);

        var inserted = new List<(ImportRowPlan Row, Domain.Entities.Dynamic.Record Record)>();
        foreach (var row in plan.Rows) inserted.Add((row, await creator.InsertAsync(plan.Module, row.Values, null, null, ct)));
        // 寫入範圍檢查（HRM 設計 §8.3）：落盤後一次查全部新記錄，任何一列不在範圍內整批不寫（同其他列錯誤）
        if (Common.Security.WriteScopeCheck.Applies(plan.Module, plan.Perms))
        {
            await uow.CommitAsync(ct);
            var outside = await Common.Security.WriteScopeCheck.OutOfScopeAsync(records, plan.Module, plan.Perms, inserted.Select(x => x.Record.Id).ToList(), ct);
            if (inserted.FirstOrDefault(x => outside.Contains(x.Record.Id)) is { Row: { } bad })
                return Common.Security.WriteScopeCheck.Error(plan.Module, plan.Perms, $"rows[{bad.Line}].");
        }
        // 同 POST records：子記錄寫入後重算被參照的父記錄彙總（新記錄彼此不會互相參照，不需要跳過任何記錄）
        await rollups.AfterWriteAsync(plan.Module,
            plan.Rows.Select(r => ((IReadOnlyDictionary<string, JsonElement?>?)null, (IReadOnlyDictionary<string, JsonElement?>?)r.Values)),
            new HashSet<long>(), ct);
        return ServiceResult.Success(new ImportResultResponse(plan.Rows.Count));
    }
}
