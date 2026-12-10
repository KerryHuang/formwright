using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.McpService.OAuth;
using DynamicModules.Domain.Mcp;
using DynamicModules.WebAPI.Security;
using MediatR;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;

namespace DynamicModules.WebAPI.Mcp;

/// <summary>
/// AI 服務連接器的 OAuth 端點（mcp4 設計 §6.3、§6.4、§6.7、§6.8）：metadata 三個路徑、授權、權杖、撤銷。
/// 可用條件（<see cref="McpOAuthAvailability"/>）不成立時全部 404。WebAPI 只轉接：參數原樣送 MediatR，判斷都在 Application。
/// </summary>
public static class McpOAuthEndpoints
{
    public const string ProtectedResourcePath = "/.well-known/oauth-protected-resource", AuthorizationServerPath = "/.well-known/oauth-authorization-server",
        AuthorizePath = "/oauth/authorize", TokenPath = "/oauth/token", RevokePath = "/oauth/revoke";

    /// <summary>降速分區前綴：OAuth 端點的失敗和 <c>/mcp</c> 的權杖失敗分開計（§6.4 第 2 點）。</summary>
    public const string ThrottlePartition = "oauth|";

    private static readonly JsonSerializerOptions SnakeCase = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public static IServiceCollection AddFormwrightMcpOAuth(this IServiceCollection services)
    {
        services.AddSingleton<IMcpOAuthRequestCodec, DataProtectionMcpOAuthRequestCodec>();
        services.AddSingleton<IMcpHostResolver, DnsMcpHostResolver>();
        services.AddSingleton<McpClientMetadataCache>();
        services.AddScoped<IMcpClientMetadataSource, HttpMcpClientMetadataSource>();
        services.AddHttpClient(HttpMcpClientMetadataSource.HttpClientName).ConfigurePrimaryHttpMessageHandler(HttpMcpClientMetadataSource.CreateHandler);
        return services;
    }

    /// <summary>放在 MapControllers 之後、wwwroot 區塊（MapFallbackToFile）之前。</summary>
    public static IEndpointRouteBuilder MapFormwrightMcpOAuth(this IEndpointRouteBuilder app)
    {
        app.MapGet(ProtectedResourcePath, ProtectedResource);
        app.MapGet(ProtectedResourcePath + McpEndpoints.Path, ProtectedResource);
        app.MapGet(AuthorizationServerPath, AuthorizationServer);
        app.MapGet(AuthorizePath, AuthorizeAsync);
        app.MapPost(TokenPath, TokenAsync);
        app.MapPost(RevokePath, RevokeAsync);
        return app;
    }

    private static IResult ProtectedResource(HttpContext ctx)
    {
        if (McpOAuthAvailability.Site(ctx) is not { } site) return Results.NotFound();
        ctx.Response.Headers.CacheControl = "max-age=300";
        return Results.Json(new
        {
            resource = site.Resource,
            authorization_servers = new[] { site.Issuer },
            scopes_supported = McpOAuth.Scopes,
            bearer_methods_supported = new[] { "header" },
        });
    }

    private static IResult AuthorizationServer(HttpContext ctx)
    {
        if (McpOAuthAvailability.Site(ctx) is not { } site) return Results.NotFound();
        ctx.Response.Headers.CacheControl = "max-age=300";
        return Results.Json(new
        {
            issuer = site.Issuer,
            authorization_endpoint = site.Issuer + AuthorizePath,
            token_endpoint = site.Issuer + TokenPath,
            revocation_endpoint = site.Issuer + RevokePath,
            response_types_supported = new[] { "code" },
            grant_types_supported = new[] { "authorization_code", "refresh_token" },
            code_challenge_methods_supported = new[] { "S256" },
            token_endpoint_auth_methods_supported = new[] { "none" },
            revocation_endpoint_auth_methods_supported = new[] { "none" },
            client_id_metadata_document_supported = true,
            authorization_response_iss_parameter_supported = true,
            scopes_supported = McpOAuth.Scopes.Append(McpOAuth.OfflineAccess).ToArray(),
        });
    }

    private static async Task<IResult> AuthorizeAsync(HttpContext ctx, ISender sender, McpAuthThrottle throttle, ClientIpResolver ips)
    {
        if (McpOAuthAvailability.Site(ctx) is not { } site) return Results.NotFound();
        NoStore(ctx);
        var query = ctx.Request.Query;
        // 同一個參數出現多次（RFC 6749 §3.1）：還不知道 redirect 是否可信，不導回，直接 400
        if (query.Any(q => q.Value.Count > 1)) return Results.BadRequest();

        var ip = ThrottlePartition + (ips.Resolve(ctx) ?? "unknown");
        if (!throttle.TryBegin(ip, out var retryAfter)) return TooMany(ctx, retryAfter);
        McpAuthorizeOutcome outcome;
        try
        {
            var result = await sender.Send(new AuthorizeMcpOAuthRequest(site, One(query, "client_id"), One(query, "redirect_uri"), One(query, "response_type"),
                One(query, "code_challenge"), One(query, "code_challenge_method"), One(query, "state"), One(query, "scope"), One(query, "resource")),
                ctx.RequestAborted);
            outcome = (McpAuthorizeOutcome)result.Data!;
        }
        catch
        {
            throttle.Release(ip);
            throw;
        }
        throttle.Complete(ip, !outcome.CountsAsFailure);
        // 同意頁網址的 #t= 憑證不隨 Referer 送出
        ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
        return Results.Redirect(outcome.Location);
    }

    private static async Task<IResult> TokenAsync(HttpContext ctx, ISender sender, McpAuthThrottle throttle, ClientIpResolver ips)
    {
        if (McpOAuthAvailability.Site(ctx) is not { } site) return Results.NotFound();
        NoStore(ctx);
        if (await ReadFormAsync(ctx) is not { } form) return Error(McpOAuthMessages.Protocol.InvalidRequest);

        var ip = ips.Resolve(ctx);
        var partition = ThrottlePartition + (ip ?? "unknown");
        if (!throttle.TryBegin(partition, out var retryAfter)) return TooMany(ctx, retryAfter);
        McpOAuthTokenOutcome outcome;
        try
        {
            IRequest<ServiceResult>? request = One(form, "grant_type") switch
            {
                "authorization_code" => new ExchangeMcpOAuthCodeRequest(site, One(form, "code"), One(form, "redirect_uri"), One(form, "client_id"),
                    One(form, "code_verifier"), One(form, "resource")),
                "refresh_token" => new RefreshMcpOAuthTokenRequest(site, One(form, "refresh_token"), One(form, "client_id"), One(form, "scope"),
                    One(form, "resource"), ip),
                _ => null,
            };
            outcome = request is null
                ? McpOAuthTokenOutcome.Fail(One(form, "grant_type") is null ? McpOAuthMessages.Protocol.InvalidRequest : McpOAuthMessages.Protocol.UnsupportedGrantType, false)
                : (McpOAuthTokenOutcome)(await sender.Send(request, ctx.RequestAborted)).Data!;
        }
        catch
        {
            throttle.Release(partition);
            throw;
        }
        throttle.Complete(partition, !outcome.CountsAsFailure);
        return outcome.Error is { } error ? Error(error) : Results.Json(outcome.Body, SnakeCase);
    }

    private static async Task<IResult> RevokeAsync(HttpContext ctx, ISender sender)
    {
        if (McpOAuthAvailability.Site(ctx) is null) return Results.NotFound();
        NoStore(ctx);
        if (await ReadFormAsync(ctx) is not { } form) return Error(McpOAuthMessages.Protocol.InvalidRequest);
        // RFC 7009：找不到、不屬於這個 client 也回 200（不透露權杖是否存在）
        await sender.Send(new RevokeMcpOAuthTokenRequest(One(form, "token"), One(form, "client_id")), ctx.RequestAborted);
        return Results.Ok();
    }

    /// <summary>
    /// 只收 <c>application/x-www-form-urlencoded</c>（§6.7）；自己讀表單、不經 MVC 繫結（沒有 antiforgery 檢查）。
    /// 其他格式或同一個參數出現多次（RFC 6749 §3.2）回 null。
    /// </summary>
    private static async Task<IFormCollection?> ReadFormAsync(HttpContext ctx)
    {
        if (!MediaTypeHeaderValue.TryParse(ctx.Request.ContentType, out var type)
            || !type.MediaType.Equals("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
            return null;
        try
        {
            var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted);
            return form.Any(f => f.Value.Count > 1) ? null : form;
        }
        catch (Exception e) when (e is InvalidDataException or IOException)
        {
            return null;
        }
    }

    private static string? One(IQueryCollection query, string key) => Value(query.TryGetValue(key, out var v) ? v : StringValues.Empty);

    private static string? One(IFormCollection form, string key) => Value(form.TryGetValue(key, out var v) ? v : StringValues.Empty);

    private static string? Value(StringValues v) => v.Count == 1 && !string.IsNullOrEmpty(v[0]) ? v[0] : null;

    private static void NoStore(HttpContext ctx)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        ctx.Response.Headers.Pragma = "no-cache";
    }

    private static IResult Error(string error) => Results.Json(
        new { error, error_description = McpOAuthMessages.Protocol.Description(error) }, statusCode: StatusCodes.Status400BadRequest);

    private static IResult TooMany(HttpContext ctx, int retryAfter)
    {
        ctx.Response.Headers.RetryAfter = retryAfter.ToString(CultureInfo.InvariantCulture);
        return Results.StatusCode(StatusCodes.Status429TooManyRequests);
    }
}
