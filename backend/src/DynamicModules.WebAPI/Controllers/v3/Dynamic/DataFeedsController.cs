using DynamicModules.Application.Dynamic.DataFeedService;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace DynamicModules.WebAPI.Controllers.v3.Dynamic;

/// <summary>外部資料來源（tx1a §11.2）：清單看目標模組的讀取權，立即執行要編輯權。</summary>
[ApiController]
[Route("api/v3/dynamic/ops/data-feeds")]
public class DataFeedsController(IMediator mediator) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List() => (await mediator.Send(new ListDataFeedsRequest())).ToActionResult(this);

    [HttpPost("{key}/run")]
    public async Task<IActionResult> Run(string key) => (await mediator.Send(new RunDataFeedRequest(key))).ToActionResult(this);
}
