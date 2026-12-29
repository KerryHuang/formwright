using DynamicModules.Application.Dynamic.AttachmentService;
using DynamicModules.Application.Dynamic.TaskService;
using DynamicModules.Domain.Policies;
using MediatR;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace DynamicModules.WebAPI.Controllers.v3.Dynamic;

/// <summary>
/// 帶附件的留言（multipart）的 resource filter，在 model binding 收進檔案之前執行：上傳關閉回 409；
/// 先驗任務存取（看不到或不存在 404、凍結 409）並取得任務所屬模組的上限；
/// 主體超過「單檔上限 × 留言附件數上限 ＋ multipart 開銷」回 413 與合計上限的說明（chunked 讀到上限就停），比照記錄附件的 <see cref="UploadGuardFilter"/>。檔案個數、檔名與大小由處理器檢查。
/// </summary>
public sealed class TaskCommentUploadGuardFilter(AttachmentSettings settings, IMediator mediator) : IAsyncResourceFilter
{
    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        if (!settings.UploadEnabled)
        {
            context.Result = Respond(context, AttachmentUploadGate.UploadDisabled(settings));
            return;
        }
        // 路由值解析不出來時（處理器之後會回 404）用技術上限當主體上限
        var limit = new UploadBodyLimit(PolicyCatalog.AttachmentMaxFileBytes.Max, PolicyCatalog.AttachmentMaxFilesPerComment.Max);
        if (context.RouteData.Values["id"] is { } id && long.TryParse(id.ToString(), out var taskId))
        {
            var check = await mediator.Send(new CheckTaskCommentUploadRequest(taskId), context.HttpContext.RequestAborted);
            // 任何失敗（未登入、無權限、不存在、凍結、驗證錯）都照原結果回應；IsSuccess 只有 Success／Created 為 true，不另列個別旗標
            if (!check.IsSuccess)
            {
                context.Result = Respond(context, check);
                return;
            }
            if (check.Data is UploadBodyLimit fromCheck) limit = fromCheck;
        }
        // 超過的是整個請求（合計），不是單一檔案，說明要講總量（#592）；單一檔案超過由處理器回欄位錯誤
        var http = context.HttpContext;
        if (UploadGuard.ApplyBodyLimit(http, limit.MaxBytes, limit.Files) is not null || await UploadGuard.ChunkedBodyTooLargeAsync(http))
        {
            context.Result = UploadGuard.TooLarge(http, TaskMessages.AttachmentsTotalTooLarge(limit.MaxBytes, limit.Files));
            return;
        }
        await next();
    }

    private static IActionResult Respond(ResourceExecutingContext context, Application.Common.ServiceResult result) =>
        result.ToActionResult(new Controller { ControllerContext = new ControllerContext(context) });

    private sealed class Controller : ControllerBase;
}
