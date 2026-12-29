using Microsoft.AspNetCore.Mvc.Filters;

namespace DynamicModules.WebAPI.Controllers.v3.Dynamic;

/// <summary>
/// 本文就是檔案內容的匯入端點（積木包、範本）：超過上限回 413 加共用的「檔案不能超過 N MB」（#592）。
/// 有 Content-Length 直接回、不讀主體；沒有（chunked）就先讀進記憶體，超過上限就停，沒超過的換成這份緩衝交給處理器。
/// </summary>
public sealed class RawBodyLimitFilter(int maxBytes) : IAsyncResourceFilter
{
    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var http = context.HttpContext;
        if (http.Request.ContentLength > maxBytes || http.Request.ContentLength is null && !await BufferAsync(http))
        {
            context.Result = UploadGuard.TooLarge(http, maxBytes);
            return;
        }
        await next();
    }

    private async Task<bool> BufferAsync(HttpContext http)
    {
        var buffer = new MemoryStream();
        http.Response.RegisterForDispose(buffer);
        var chunk = new byte[81920];
        int n;
        try
        {
            while ((n = await http.Request.Body.ReadAsync(chunk, http.RequestAborted)) > 0)
            {
                if (buffer.Length + n > maxBytes) return false;
                buffer.Write(chunk, 0, n);
            }
        }
        catch (BadHttpRequestException e) when (UploadGuard.IsBodyLimit(e))
        {
            return false;
        }
        buffer.Position = 0;
        http.Request.Body = buffer;
        return true;
    }
}
