using DynamicModules.Application.Dynamic.RecordService.Deleted;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace DynamicModules.WebAPI.Controllers.v3.Dynamic;

/// <summary>已刪除的記錄（階段 5 設計 §8）：清單、唯讀預覽、還原。</summary>
[ApiController]
[Route("api/v3/dynamic")]
public class DeletedBatchesController(IMediator mediator) : ControllerBase
{
    [HttpGet("modules/{moduleKey}/deleted-batches")]
    public async Task<IActionResult> List(string moduleKey, [FromQuery] int currentPage = 1, [FromQuery] int pagesSize = 10) =>
        (await mediator.Send(new ListDeletedBatchesRequest { ModuleKey = moduleKey, CurrentPage = currentPage, PagesSize = pagesSize })).ToActionResult(this);

    [HttpGet("deleted-batches/{id:long}")]
    public async Task<IActionResult> Get(long id) => (await mediator.Send(new GetDeletedBatchRequest(id))).ToActionResult(this);

    [HttpPost("deleted-batches/{id:long}/restore")]
    public async Task<IActionResult> Restore(long id, [FromBody] RestoreDeletedBatchBody body) =>
        (await mediator.Send(new RestoreDeletedBatchRequest(id, body.RowVersion))).ToActionResult(this);
}

public sealed record RestoreDeletedBatchBody(string? RowVersion);
