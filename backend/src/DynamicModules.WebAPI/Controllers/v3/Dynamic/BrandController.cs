using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.AttachmentService;
using DynamicModules.Application.Dynamic.BrandService;
using DynamicModules.Domain.Branding;
using DynamicModules.WebAPI.Errors;
using MediatR;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Net.Http.Headers;

namespace DynamicModules.WebAPI.Controllers.v3.Dynamic;

/// <summary>客戶 Logo（階段 5 設計 §11.1）：公開讀取一支（SessionMiddleware 的匿名白名單），上傳與移除只給系統管理員。</summary>
[ApiController]
[Route("api/v3/dynamic")]
public class BrandController(IMediator mediator, AttachmentUploadTracker tracker) : ControllerBase
{
    /// <summary>未登入也能讀（登入頁）；只回目前設定的那兩張，不接受 id 或路徑。瀏覽器可快取，換圖後網址的 v 會變。</summary>
    [HttpGet("brand/logo")]
    public async Task<IActionResult> Logo([FromQuery] string[]? variant, CancellationToken ct)
    {
        Response.Headers.XContentTypeOptions = "nosniff";
        var result = await mediator.Send(new GetBrandLogoRequest(variant is [var only] ? only : null), ct);
        if (result.Data is not BrandLogoFile logo) return result.ToActionResult(this);
        Response.Headers.ContentSecurityPolicy = "sandbox; default-src 'none'";
        Response.Headers.CacheControl = "public, max-age=300";
        return File(logo.Content, logo.ContentType, lastModified: null, entityTag: new EntityTagHeaderValue($"\"{logo.Tag}\""));
    }

    /// <summary>multipart 的 file 欄位；權限與主體上限由 <see cref="BrandLogoUploadFilter"/> 在收進主體前先擋。</summary>
    [HttpPost("system/brand/logo")]
    [TypeFilter(typeof(BrandLogoUploadFilter))]
    public async Task<IActionResult> Upload([FromQuery] string? variant, IFormFile? file, CancellationToken ct)
    {
        if (file is null) return ServiceResult.Invalid("file", AttachmentRules.NameRequired).ToActionResult(this);
        await using var stream = file.OpenReadStream();
        try
        {
            var result = await mediator.Send(new UploadBrandLogoRequest(variant, stream), ct);
            // 檔案先寫、設定後寫：沒存成功時剛寫的檔案不留
            if (result.IsSuccess) tracker.Forget();
            else tracker.DeleteAll();
            return result.ToActionResult(this);
        }
        catch
        {
            tracker.DeleteAll();
            throw;
        }
    }

    [HttpDelete("system/brand/logo")]
    public async Task<IActionResult> Remove([FromQuery] string? variant, CancellationToken ct) =>
        (await mediator.Send(new RemoveBrandLogoRequest(variant), ct)).ToActionResult(this);
}

/// <summary>
/// 上傳 Logo 的 resource filter，在 model binding 收進檔案之前執行：先驗系統管理員與 Demo 站，再壓主體上限（照 <see cref="ImportBodyLimitFilter"/>：
/// 兩倍檔案上限＋multipart 開銷，略超過的檔走到處理器拿欄位錯誤）；超過主體上限回 413 加同一句說明。
/// </summary>
public sealed class BrandLogoUploadFilter(IMediator mediator, AuthSettings auth) : IAsyncResourceFilter
{
    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var http = context.HttpContext;
        var allowed = await mediator.Send(new CheckSystemAdminRequest(), http.RequestAborted);
        if (allowed.IsSuccess && auth.DemoLoginEnabled) allowed = ServiceResult.Forbidden();
        if (!allowed.IsSuccess)
        {
            context.Result = allowed.ToActionResult(new Responder { ControllerContext = new ControllerContext(context) });
            return;
        }
        if (UploadGuard.ApplyBodyLimit(http, LogoImage.MaxBytes, files: 2) is not null || await UploadGuard.ChunkedBodyTooLargeAsync(http))
        {
            context.Result = new ObjectResult(new { traceId = http.TraceIdentifier, message = RequestMessages.Text(http, BrandMessages.LogoTooLarge) })
            {
                StatusCode = StatusCodes.Status413PayloadTooLarge,
            };
            return;
        }
        await next();
    }

    private sealed class Responder : ControllerBase;
}
