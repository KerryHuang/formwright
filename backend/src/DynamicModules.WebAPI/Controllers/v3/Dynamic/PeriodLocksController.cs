using System.Text.Json.Serialization;
using DynamicModules.Application.Dynamic.PeriodLockService;
using DynamicModules.Domain.ValueObjects;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace DynamicModules.WebAPI.Controllers.v3.Dynamic;

/// <summary>期間鎖定（s3b 設計 §11）：鎖定、解鎖看鎖定組的授權；定義只有系統管理員（SystemAdminBehavior）。</summary>
[ApiController]
[Route("api/v3/dynamic/period-locks")]
public class PeriodLocksController(IMediator mediator) : ControllerBase
{
    public record ThroughBody(DateOnly? Through, string? Reason, string? RowVersion);

    public record DefinitionBody(
        string? Code, [property: JsonConverter(typeof(I18nTextOrStringJsonConverter))] I18nText? Name, List<PeriodLockMemberInput>? Members,
        List<long>? LockGroups, List<long>? UnlockGroups, bool AllowOpenRecords, string? RowVersion)
    {
        public PeriodLockDefinitionInput ToInput() => new(Code, Name, Members, LockGroups, UnlockGroups, AllowOpenRecords);
    }

    [HttpGet]
    public async Task<IActionResult> List() => (await mediator.Send(new ListPeriodLocksRequest())).ToActionResult(this);

    [HttpGet("{code}/preview")]
    public async Task<IActionResult> Preview(string code, [FromQuery] DateOnly? through) =>
        (await mediator.Send(new PreviewPeriodLockRequest(code, through))).ToActionResult(this);

    [HttpPut("{code}/through")]
    public async Task<IActionResult> SetThrough(string code, ThroughBody body) =>
        (await mediator.Send(new SetPeriodLockThroughRequest(code, body.Through, body.Reason, body.RowVersion))).ToActionResult(this);

    [HttpGet("{code}/history")]
    public async Task<IActionResult> History(string code, [FromQuery] int page = 1, [FromQuery] int pageSize = 20) =>
        (await mediator.Send(new GetPeriodLockHistoryRequest(code, page, pageSize))).ToActionResult(this);

    /// <summary>改定義前的影響（新增時 code 帶在 body、路由不帶）。</summary>
    [HttpPost("definition-preview")]
    public async Task<IActionResult> PreviewDefinition([FromQuery] string? code, DefinitionBody body) =>
        (await mediator.Send(new PreviewPeriodLockDefinitionRequest(code, body.ToInput()))).ToActionResult(this);

    [HttpPost]
    public async Task<IActionResult> Create(DefinitionBody body) =>
        (await mediator.Send(new CreatePeriodLockRequest(body.ToInput()))).ToActionResult(this);

    [HttpPut("{code}")]
    public async Task<IActionResult> Update(string code, DefinitionBody body) =>
        (await mediator.Send(new UpdatePeriodLockRequest(code, body.ToInput(), body.RowVersion))).ToActionResult(this);

    [HttpDelete("{code}")]
    public async Task<IActionResult> Delete(string code) => (await mediator.Send(new DeletePeriodLockRequest(code))).ToActionResult(this);
}
