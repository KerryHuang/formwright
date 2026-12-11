using DynamicModules.Application.Dynamic.FieldService.Commands.AddOption;
using DynamicModules.Application.Dynamic.FieldService.Commands.ReorderFields;
using DynamicModules.Application.Dynamic.FieldService.Commands.SetFieldStatus;
using DynamicModules.Application.Dynamic.FieldService.Commands.UpdateField;
using DynamicModules.Application.Dynamic.FieldService.Commands.UpdateOption;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace DynamicModules.WebAPI.Controllers.v3.Dynamic;

[ApiController]
[Route("api/v3/dynamic")]
public class FieldsController(IMediator mediator) : ControllerBase
{
    public record UpdateFieldBody(FieldType Type, I18nText Label, FieldConfig Config, long BlockId, bool? ExcludeFromAi = null);
    public record SetStatusBody(FieldStatus Status);
    public record ReorderBody(List<long> FieldIds);
    public record AddOptionBody(I18nText Label, string? Color);
    public record UpdateOptionBody(I18nText Label, string? Color, bool Active);

    [HttpPut("fields/{id:long}")]
    public async Task<IActionResult> Update(long id, UpdateFieldBody body) =>
        (await mediator.Send(new UpdateFieldRequest(id, body.Type, body.Label, body.Config, body.BlockId, Designer: true, ExcludeFromAi: body.ExcludeFromAi)))
        .ToActionResult(this);

    /// <summary>可手選明細追溯的挑選清單（s2e 設計 §4.3）。</summary>
    /// <remarks>s3c K-07：<c>match.&lt;欄位鍵&gt;=值</c> 帶本單這邊（linePick.match 的 eq 欄位）目前的值。</remarks>
    [HttpGet("fields/{id:long}/line-options")]
    public async Task<IActionResult> LineOptions(long id, [FromQuery] string? keyword, [FromQuery] int page = 1, [FromQuery] int size = 0)
    {
        var match = Request.Query.Where(q => q.Key.StartsWith("match.", StringComparison.Ordinal))
            .ToDictionary(q => q.Key["match.".Length..], q => (string?)q.Value.ToString());
        return (await mediator.Send(new DynamicModules.Application.Dynamic.RecordService.Queries.GetLineOptions.GetLineOptionsRequest(id, keyword, page, size, match)))
            .ToActionResult(this);
    }

    [HttpPut("fields/{id:long}/status")]
    public async Task<IActionResult> SetStatus(long id, SetStatusBody body) =>
        (await mediator.Send(new SetFieldStatusRequest(id, body.Status))).ToActionResult(this);

    [HttpPut("blocks/{id:long}/field-order")]
    public async Task<IActionResult> Reorder(long id, ReorderBody body) =>
        (await mediator.Send(new ReorderFieldsRequest(id, body.FieldIds))).ToActionResult(this);

    [HttpPost("fields/{id:long}/options")]
    public async Task<IActionResult> AddOption(long id, AddOptionBody body) =>
        (await mediator.Send(new AddOptionRequest(id, body.Label, body.Color, Designer: true))).ToActionResult(this);

    [HttpPut("options/{id:long}")]
    public async Task<IActionResult> UpdateOption(long id, UpdateOptionBody body) =>
        (await mediator.Send(new UpdateOptionRequest(id, body.Label, body.Color, body.Active))).ToActionResult(this);
}
