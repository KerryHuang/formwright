using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.ReportService;
using DynamicModules.Application.Dynamic.ReportService.Data;
using MediatR;

namespace DynamicModules.Application.Dynamic.McpService.Design;

/// <summary>
/// <c>describe_report</c> 用的報表定義查詢（mcp3 設計 §6.2）：先要設計器讀取權，再照一般報表的擁有／分享規則。
/// 一般畫面的 <c>GetReportRequest</c> 不需設計器權限，撤回設計器權限後的 <c>design.read</c> 權杖不能經它讀到報表。只在 MCP 工具使用。
/// </summary>
public sealed record GetDesignReportRequest(long Id) : IRequest<ServiceResult>, IDesignerRequest
{
    public PermissionAction RequiredDesignerAction => PermissionAction.Read;
}

public sealed class GetDesignReportHandler(ReportAccess access) : IRequestHandler<GetDesignReportRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(GetDesignReportRequest request, CancellationToken ct)
    {
        var (report, viewer) = await access.FindAsync(request.Id, ct);
        return report is null
            ? ServiceResult.NotFound(ReportRules.ReportNotFound)
            : ServiceResult.Success(await access.DetailAsync(report, viewer, ct));
    }
}
