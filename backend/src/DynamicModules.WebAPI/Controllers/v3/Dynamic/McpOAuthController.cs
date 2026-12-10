using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.McpService.OAuth;
using DynamicModules.WebAPI.Mcp;
using DynamicModules.WebAPI.Security;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace DynamicModules.WebAPI.Controllers.v3.Dynamic;

/// <summary>
/// AI 服務連接器同意頁的 API（mcp4 設計 §7）：<c>me/mcp/oauth/inspect|approve|deny</c>。可用條件不成立時 404（同 <c>/oauth/*</c>）。
/// 「剛登入」看 session cookie 的 <c>authTime</c> claim，不收請求本文的任何時間或旗標。
/// </summary>
[ApiController]
[Route("api/v3/dynamic/me/mcp/oauth")]
public class McpOAuthController(IMediator mediator, ClientIpResolver clientIp, IConfiguration config, AuthSettings auth) : ControllerBase
{
    public record TicketBody(string? Ticket);

    public record ApproveBody(
        string? Ticket, List<string>? Scopes, DateOnly? ExpiresOn, bool RevokeExisting, string? Password = null, string? Code = null, string? RecoveryCode = null);

    [HttpPost("inspect")]
    public async Task<IActionResult> Inspect(TicketBody body) => McpOAuthAvailability.Site(config, auth) is not { } site
        ? NotFound()
        : (await mediator.Send(new InspectMcpOAuthRequest(site, body.Ticket, AuthCookies.AuthTimeOf(User)))).ToActionResult(this);

    [HttpPost("approve")]
    public async Task<IActionResult> Approve(ApproveBody body) => McpOAuthAvailability.Site(config, auth) is not { } site
        ? NotFound()
        : (await mediator.Send(new ApproveMcpOAuthRequest(site, body.Ticket, body.Scopes, body.ExpiresOn, body.RevokeExisting, body.Password, body.Code,
            body.RecoveryCode, clientIp.Resolve(HttpContext), AuthCookies.AuthTimeOf(User)))).ToActionResult(this);

    [HttpPost("deny")]
    public async Task<IActionResult> Deny(TicketBody body) => McpOAuthAvailability.Site(config, auth) is not { } site
        ? NotFound()
        : (await mediator.Send(new DenyMcpOAuthRequest(site, body.Ticket))).ToActionResult(this);
}
