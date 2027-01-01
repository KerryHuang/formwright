using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Application.Dynamic.ImportService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.ImportService.Commands.ImportRecords;

public class PreviewImportHandler(ImportPlanner planner, IModuleRepository modules, IEventRepository events, TemplatePartnerScan templatePartners)
    : IRequestHandler<PreviewImportRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(PreviewImportRequest request, CancellationToken ct)
    {
        using var sharedUsers = modules.ShareUserIds();
        var (plan, failure) = await planner.PlanAsync(request.ModuleKey, request.Content, ct);
        if (plan is null) return failure!;
        var errors = plan.Rows.Where(r => r.Errors.Count > 0).Select(r => new ImportRowError(r.Line, r.Errors)).ToList();
        return ServiceResult.Success(new ImportPreviewResponse(
            plan.Columns, plan.Rows.Count, plan.Rows.Count - errors.Count, errors, await TriggersEventsAsync(plan.Module.Id, ct)));
    }

    /// <summary>只算匯入真的會觸發的：手動按鈕與排程的事件不算，夥伴是範本的整合事件執行時會略過（<see cref="TemplatePartnerScan"/>）也不算。</summary>
    private async Task<bool> TriggersEventsAsync(long moduleId, CancellationToken ct)
    {
        var active = (await events.ListActiveBySourceAsync(moduleId, ct))
            .Where(e => e.Definition.Trigger.On is not (EventTrigger.ActionOn or EventTrigger.ScheduleOn)).ToList();
        return active.Count > 0 && (await templatePartners.ItemsAsync(ct)).Events is var skipped && active.Any(e => !skipped.Contains(e.Key));
    }
}
