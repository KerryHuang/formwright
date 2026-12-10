using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.ReportService.Data;
using DynamicModules.Domain.Reports;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.ReportService.Commands.UpdateReport;

public class UpdateReportHandler(
    IUnitOfWork uow, IBusinessTime time, ReportAccess access, ReportDefinitionValidator validator)
    : IRequestHandler<UpdateReportRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(UpdateReportRequest request, CancellationToken ct)
    {
        var (report, viewer) = await access.FindAsync(request.Id, ct);
        if (report is null) return ServiceResult.NotFound(ReportRules.ReportNotFound);
        if (report.BuiltInCode is not null) return ServiceResult.Forbidden(MessageRef.Of(MessageText.BuiltInReportReadOnly));
        if (report.OwnerUserId != viewer.UserId) return ServiceResult.Forbidden();

        var (definition, failure) = await validator.ValidateAsync(
            request.Name, report.NameI18n, request.Definition, ct,
            ReportDefinition.Parse(report.DefinitionJson).TopN?.N, ReportDefinition.Parse(report.DefinitionJson).Layout?.Lines?.Count);
        if (definition is null) return failure!;

        report.NameI18n = request.Name!.Compacted();
        report.DefinitionJson = ReportDefinition.Serialize(definition);
        report.RowVersion = Guid.NewGuid().ToString();
        report.StampModified(viewer.UserId, time.Now);
        await uow.CommitAsync(ct);
        return ServiceResult.Success(await access.DetailAsync(report, viewer, ct));
    }
}
