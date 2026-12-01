using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.AppService.Queries;
using DynamicModules.Application.Dynamic.ExportService.Queries.ExportRecords;
using MediatR;

namespace DynamicModules.Application.Dynamic.TemplateService.Queries.ExportTemplate;

/// <summary>匯出結果：下載回應的標頭只放警告筆數，完整內容由控制器的 export-template/warnings 端點回（同積木包匯出，#190）。</summary>
public record ExportTemplateResult(ExportFile File, AppExportWarnings Notes);

/// <summary>把模組（含它的明細模組）匯出成範本檔；成功時 Data 是 ExportTemplateResult。</summary>
public record ExportTemplateRequest(string Key) : IRequest<ServiceResult>, IDesignerRequest
{
    public PermissionAction RequiredDesignerAction => PermissionAction.Read;
}
