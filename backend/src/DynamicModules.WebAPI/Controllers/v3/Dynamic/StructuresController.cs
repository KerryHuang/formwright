using DynamicModules.Application.Dynamic.StructureService;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace DynamicModules.WebAPI.Controllers.v3.Dynamic;

/// <summary>結構（s4p2 K-02）：多層展開。</summary>
[ApiController]
[Route("api/v3/dynamic/structures")]
public class StructuresController(IMediator mediator) : ControllerBase
{
    /// <summary>從結構表頭的一筆記錄展開；qty 省略＝底數，date（yyyy-MM-dd）省略＝今天。讀者要有表頭模組的讀取權。</summary>
    [HttpGet("{code}/explode")]
    public async Task<IActionResult> Explode(string code, [FromQuery] long record, [FromQuery] decimal? qty = null, [FromQuery] DateOnly? date = null) =>
        (await mediator.Send(new ExplodeStructureRequest(code, record, qty, date))).ToActionResult(this);
}
