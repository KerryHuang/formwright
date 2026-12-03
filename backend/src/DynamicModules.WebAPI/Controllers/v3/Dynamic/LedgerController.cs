using DynamicModules.Application.Dynamic.LedgerService;
using DynamicModules.Application.Dynamic.EventService.CatchUp;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace DynamicModules.WebAPI.Controllers.v3.Dynamic;

/// <summary>分錄設定的設計器端點（設計 §11.2）。沖銷的執行期端點在 Records 之下。</summary>
[ApiController]
[Route("api/v3/dynamic")]
public class LedgerController(IMediator mediator) : ControllerBase
{
    [HttpGet("modules/{key}/ledger")]
    public async Task<IActionResult> Get(string key) =>
        (await mediator.Send(new GetLedgerRequest(key))).ToActionResult(this);

    [HttpPut("modules/{key}/ledger")]
    public async Task<IActionResult> Save(string key, LedgerInput body) =>
        (await mediator.Send(new SaveLedgerRequest(key, body))).ToActionResult(this);

    [HttpDelete("modules/{key}/ledger")]
    public async Task<IActionResult> Delete(string key) =>
        (await mediator.Send(new DeleteLedgerRequest(key))).ToActionResult(this);

    [HttpPost("records/{id:long}/reverse")]
    public async Task<IActionResult> Reverse(long id, ReverseBody? body) =>
        (await mediator.Send(new ReverseRecordRequest(id, body?.Values))).ToActionResult(this);

    /// <summary>補連動（s2e §4.14）：對這筆來源記錄執行一次整合事件的建立效果。</summary>
    [HttpPost("records/{id:long}/catch-up")]
    public async Task<IActionResult> CatchUp(long id, CatchUpBody body) =>
        (await mediator.Send(new CatchUpRecordRequest(id, body.Event))).ToActionResult(this);

    [HttpGet("records/{id:long}/ledger")]
    public async Task<IActionResult> RecordLedger(long id) =>
        (await mediator.Send(new GetRecordLedgerRequest(id))).ToActionResult(this);
}

public record ReverseBody(Dictionary<string, System.Text.Json.JsonElement?>? Values);

public record CatchUpBody(string Event);
