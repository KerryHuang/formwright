using System.Text.Json;
using DynamicModules.Application.Dynamic.ViewService.Board;
using DynamicModules.Application.Dynamic.ViewService.Commands.CreateView;
using DynamicModules.Application.Dynamic.ViewService.Commands.DeleteView;
using DynamicModules.Application.Dynamic.ViewService.Commands.UpdateView;
using DynamicModules.Application.Dynamic.ViewService.Queries.GetViews;
using DynamicModules.Domain.ValueObjects;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace DynamicModules.WebAPI.Controllers.v3.Dynamic;

[ApiController]
[Route("api/v3/dynamic")]
public class ViewsController(IMediator mediator) : ControllerBase
{
    public record CreateViewBody(
        I18nText Name, bool Shared, List<long> Columns, JsonElement? Filter, List<ViewSort> Sort, bool IsDefault,
        string? Display = null, JsonElement? Config = null, bool MineOnly = false);
    public record UpdateViewBody(I18nText Name, List<long> Columns, JsonElement? Filter, List<ViewSort> Sort, bool IsDefault,
        string? Display = null, JsonElement? Config = null, bool? MineOnly = null);

    /// <summary>看板來源：viewId 與 config 二擇一；config 時可帶 filter、sort；q 是關鍵字（階段 5 設計 §6.5）。</summary>
    public record BoardBody(long? ViewId, JsonElement? Config, JsonElement? Filter, List<ViewSort>? Sort, string? Q, string? After = null, bool MineOnly = false,
        string? Approval = null);

    [HttpPost("modules/{key}/board")]
    public async Task<IActionResult> Board(string key, BoardBody body) =>
        (await mediator.Send(new GetBoardRequest(key, body.ViewId, body.Config, body.Filter, body.Sort, body.Q, body.MineOnly, body.Approval))).ToActionResult(this);

    [HttpPost("modules/{key}/board/columns/{column}/page")]
    public async Task<IActionResult> BoardColumnPage(string key, string column, BoardBody body) =>
        (await mediator.Send(new GetBoardColumnPageRequest(key, column, body.After, body.ViewId, body.Config, body.Filter, body.Sort, body.Q, body.MineOnly, body.Approval)))
        .ToActionResult(this);

    [HttpGet("modules/{key}/views")]
    public async Task<IActionResult> List(string key) =>
        (await mediator.Send(new GetViewsRequest(key))).ToActionResult(this);

    [HttpPost("modules/{key}/views")]
    public async Task<IActionResult> Create(string key, CreateViewBody body) =>
        (await mediator.Send(new CreateViewRequest(
            key, body.Name, body.Shared, body.Columns, body.Filter, body.Sort, body.IsDefault, body.Display, body.Config, body.MineOnly))).ToActionResult(this);

    [HttpPut("views/{id:long}")]
    public async Task<IActionResult> Update(long id, UpdateViewBody body) =>
        (await mediator.Send(new UpdateViewRequest(id, body.Name, body.Columns, body.Filter, body.Sort, body.IsDefault, body.Display, body.Config, body.MineOnly)))
        .ToActionResult(this);

    [HttpDelete("views/{id:long}")]
    public async Task<IActionResult> Delete(long id) =>
        (await mediator.Send(new DeleteViewRequest(id))).ToActionResult(this);
}
