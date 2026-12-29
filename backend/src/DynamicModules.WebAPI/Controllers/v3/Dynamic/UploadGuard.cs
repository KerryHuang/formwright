using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AttachmentService;
using DynamicModules.Application.Dynamic.ImportService;
using DynamicModules.Domain.Policies;
using DynamicModules.WebAPI.Errors;
using MediatR;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace DynamicModules.WebAPI.Controllers.v3.Dynamic;

/// <summary>
/// 附件上傳的 resource filter：在 model binding（IFormFile 會把整個 multipart 收進暫存）之前執行。
/// 順序：上傳關閉直接回 409；在收進檔案之前先驗權限與欄位可寫（同時取得該模組的單檔上限）；
/// 主體超過「檔案大小上限＋multipart 開銷」回 413 與「檔案不能超過 N MB」：有 Content-Length 直接回、不讀主體，chunked 讀到上限就停（#582）。
/// 主體上限看模組，所以資格檢查在前：未授權的大請求仍在讀主體前被擋（回 403／404，不是 413）。
/// 上傳的檔案大小與數量仍由處理器在實際寫入時檢查。
/// </summary>
public sealed class UploadGuardFilter(AttachmentSettings settings, IMediator mediator) : IAsyncResourceFilter
{
    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        if (!settings.UploadEnabled)
        {
            context.Result = Respond(context, AttachmentUploadGate.UploadDisabled(settings));
            return;
        }
        // 路由值解析不出來時（處理器之後會回 404）用技術上限當主體上限
        var limit = new UploadBodyLimit(PolicyCatalog.AttachmentMaxFileBytes.Max, 1);
        if (context.RouteData.Values["recordId"] is { } recordId && context.RouteData.Values["fieldId"] is { } fieldId
            && long.TryParse(recordId.ToString(), out var r) && long.TryParse(fieldId.ToString(), out var f))
        {
            var check = await mediator.Send(new CheckAttachmentUploadRequest(r, f), context.HttpContext.RequestAborted);
            // 任何失敗（未登入、無權限、不存在、凍結、驗證錯）都照原結果回應；IsSuccess 只有 Success／Created 為 true，不另列個別旗標
            if (!check.IsSuccess)
            {
                context.Result = Respond(context, check);
                return;
            }
            if (check.Data is UploadBodyLimit fromCheck) limit = fromCheck;
        }
        if (await UploadGuard.RejectTooLargeAsync(context.HttpContext, limit.MaxBytes, limit.Files) is { } tooLarge)
        {
            context.Result = tooLarge;
            return;
        }
        await next();
    }

    private static IActionResult Respond(ResourceExecutingContext context, Application.Common.ServiceResult result)
    {
        var controller = new Controller();
        controller.ControllerContext = new ControllerContext(context);
        return result.ToActionResult(controller);
    }

    private sealed class Controller : ControllerBase;
}

public static class UploadGuard
{
    /// <summary>multipart 的邊界與欄位標頭開銷；檔案本身的上限由設定決定。</summary>
    public const long MultipartOverhead = 64 * 1024;

    /// <summary>
    /// Content-Length 超過上限回 413（IActionResult）；否則設定 <see cref="IHttpMaxRequestBodySizeFeature"/> 與表單 multipart 長度上限後回 null。
    /// 上限是「單檔上限 × files ＋ multipart 開銷」。
    /// </summary>
    public static IActionResult? ApplyBodyLimit(HttpContext http, long maxBytes, int files = 1)
    {
        var limit = maxBytes * files + MultipartOverhead;
        if (http.Request.ContentLength > limit) return new StatusCodeResult(StatusCodes.Status413PayloadTooLarge);

        var feature = http.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (feature is { IsReadOnly: false }) feature.MaxRequestBodySize = limit;
        // 表單讀取器自己也限制 multipart 長度（沒有 Kestrel 時，例如測試主機，靠這個）
        http.Features.Set<IFormFeature>(new FormFeature(http.Request, new FormOptions { MultipartBodyLengthLimit = limit }));
        return null;
    }

    /// <summary>
    /// 收檔案的入口共用：主體超過上限時回 413 加同一句「檔案不能超過 N MB」，沒超過回 null。先壓主體上限，chunked 再讀表單確認。
    /// 要排在權限檢查之後（chunked 會讀主體）。
    /// </summary>
    public static async Task<IActionResult?> RejectTooLargeAsync(HttpContext http, long maxBytes, int files) =>
        ApplyBodyLimit(http, maxBytes, files) is not null || await ChunkedBodyTooLargeAsync(http) ? TooLarge(http, maxBytes) : null;

    public static ObjectResult TooLarge(HttpContext http, long maxBytes) => TooLarge(http, ImportMessages.FileTooLarge(maxBytes));

    public static ObjectResult TooLarge(HttpContext http, MessageRef message) =>
        new(new { traceId = http.TraceIdentifier, message = RequestMessages.Text(http, message) })
        {
            StatusCode = StatusCodes.Status413PayloadTooLarge,
        };

    /// <summary>
    /// 沒有 Content-Length（chunked）的主體不能靠標頭擋：在 <see cref="ApplyBodyLimit"/> 之後先讀表單，讀到上限就停、回 true，由呼叫端回 413。
    /// 其他讀取失敗（格式壞掉、連線中斷）回 false，照舊交給 model binding 回 400。
    /// </summary>
    public static async Task<bool> ChunkedBodyTooLargeAsync(HttpContext http)
    {
        if (http.Request.ContentLength is not null || !http.Request.HasFormContentType) return false;
        try
        {
            await http.Request.ReadFormAsync(http.RequestAborted);
            return false;
        }
        catch (Exception e) when (e is InvalidDataException or IOException)
        {
            // Kestrel 的主體上限丟 413 的 BadHttpRequestException；表單讀取器的 multipart 長度上限丟 InvalidDataException
            return IsBodyLimit(e)
                || e is InvalidDataException && e.Message.StartsWith("Multipart body length limit", StringComparison.Ordinal);
        }
    }

    /// <summary>讀主體時撞到 Kestrel 的主體上限。</summary>
    public static bool IsBodyLimit(Exception e) => e is BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge };
}
