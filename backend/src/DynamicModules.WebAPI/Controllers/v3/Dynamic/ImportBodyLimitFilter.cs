using DynamicModules.Application.Dynamic.ImportService;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Domain.Policies;
using DynamicModules.WebAPI.Errors;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace DynamicModules.WebAPI.Controllers.v3.Dynamic;

/// <summary>
/// 匯入 CSV 的 resource filter，在 model binding 收進檔案之前執行：請求上限＝兩倍檔案上限（政策 import.maxFileBytes）＋multipart 開銷，
/// 讓略超過檔案上限的檔案走到處理器拿到欄位錯誤，而不是 413。超過請求上限回 413 加同一句「檔案不能超過 N MB」：
/// 有 Content-Length 直接回、不讀主體；沒有（chunked）就在這裡先讀表單，讀到上限就停。
/// </summary>
public sealed class ImportBodyLimitFilter(IPolicyReader policies) : IAsyncResourceFilter
{
    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var http = context.HttpContext;
        var maxBytes = await policies.IntAsync(PolicyCatalog.ImportMaxFileBytes, null, http.RequestAborted);
        if (UploadGuard.ApplyBodyLimit(http, maxBytes, files: 2) is not null)
        {
            context.Result = TooLarge(http, maxBytes);
            return;
        }
        if (http.Request.ContentLength is null && http.Request.HasFormContentType)
        {
            try
            {
                await http.Request.ReadFormAsync(http.RequestAborted);
            }
            catch (Exception e) when (IsOverLimit(e))
            {
                context.Result = TooLarge(http, maxBytes);
                return;
            }
            catch (Exception e) when (e is InvalidDataException or IOException)
            {
                // 其他讀取失敗（格式壞掉、連線中斷）照舊交給 model binding 回 400
            }
        }
        await next();
    }

    /// <summary>Kestrel 的主體上限丟 413 的 BadHttpRequestException；表單讀取器的 multipart 長度上限丟 InvalidDataException。</summary>
    private static bool IsOverLimit(Exception e) =>
        e is BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge }
        || e is InvalidDataException && e.Message.StartsWith("Multipart body length limit", StringComparison.Ordinal);

    private static ObjectResult TooLarge(HttpContext http, long maxBytes) =>
        new(new { traceId = http.TraceIdentifier, message = RequestMessages.Text(http, ImportMessages.FileTooLarge(maxBytes)) })
        {
            StatusCode = StatusCodes.Status413PayloadTooLarge,
        };
}
