using DynamicModules.Application.Dynamic.ConversionService.Commands.ConvertRecord;
using DynamicModules.Application.Dynamic.ConversionService.Commands.DeleteConversion;
using DynamicModules.Application.Dynamic.ConversionService.Commands.SaveConversion;
using DynamicModules.Application.Dynamic.ConversionService.Data;
using DynamicModules.Application.Dynamic.ConversionService.Queries.GetConversions;
using DynamicModules.Application.Dynamic.ConversionService.Queries.GetConversionGroupOptions;
using DynamicModules.Application.Dynamic.ConversionService.Queries.GetConversionInputs;
using DynamicModules.Application.Dynamic.ConversionService.Queries.GetConversionWhereOptions;
using DynamicModules.Application.Dynamic.ConversionService.Queries.GetRecordConversions;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace DynamicModules.WebAPI.Controllers.v3.Dynamic;

[ApiController]
[Route("api/v3/dynamic")]
public class ConversionsController(IMediator mediator) : ControllerBase
{
    [HttpGet("conversions")]
    public async Task<IActionResult> List() =>
        (await mediator.Send(new GetConversionsRequest())).ToActionResult(this);

    [HttpGet("conversions/{key}")]
    public async Task<IActionResult> Get(string key) =>
        (await mediator.Send(new GetConversionsRequest(key))).ToActionResult(this);

    [HttpPost("conversions")]
    public async Task<IActionResult> Create(ConversionInput body) =>
        (await mediator.Send(new CreateConversionRequest(body, Designer: true))).ToActionResult(this);

    [HttpPut("conversions/{key}")]
    [BufferBody]
    public async Task<IActionResult> Update(string key, ConversionInput body)
    {
        var subLines = await ExplicitNullBody.ReadAsync(Request, "definition", "lines", "subLines");
        if (ExplicitNullBody.Reject(subLines, this, "definition", "lines", "subLines") is { } rejected) return rejected;
        return (await mediator.Send(new UpdateConversionRequest(key, body, Designer: true)
        {
            SubLinesExplicitNull = subLines == BodyKeyState.ExplicitNull
        })).ToActionResult(this);
    }

    [HttpDelete("conversions/{key}")]
    public async Task<IActionResult> Delete(string key) =>
        (await mediator.Send(new DeleteConversionRequest(key))).ToActionResult(this);

    /// <summary>設計器編輯明細條件時可選的欄位與選項（pb1 D-12）；放在模組底下，避免和轉換代碼的路由撞名。</summary>
    [HttpGet("modules/{moduleKey}/conversion-where-options")]
    public async Task<IActionResult> WhereOptions(string moduleKey) =>
        (await mediator.Send(new GetConversionWhereOptionsRequest(moduleKey))).ToActionResult(this);

    /// <summary>設計器編輯「依欄位分組」時可選的來源明細欄位與目標表頭欄位（s4p1 K-01）。</summary>
    [HttpGet("modules/{moduleKey}/conversion-group-options")]
    public async Task<IActionResult> GroupOptions(string moduleKey, [FromQuery] string targetModuleKey) =>
        (await mediator.Send(new GetConversionGroupOptionsRequest(moduleKey, targetModuleKey))).ToActionResult(this);

    [HttpGet("records/{id:long}/conversions")]
    public async Task<IActionResult> ForRecord(long id) =>
        (await mediator.Send(new GetRecordConversionsRequest(id))).ToActionResult(this);

    [HttpGet("records/{id:long}/conversions/{key}/inputs")]
    public async Task<IActionResult> Inputs(long id, string key) =>
        (await mediator.Send(new GetConversionInputsRequest(id, key))).ToActionResult(this);

    public record ConvertBody(string? RowVersion, Dictionary<string, System.Text.Json.JsonElement?>? Values, List<ConvertLineInput>? Lines);

    [HttpPost("records/{id:long}/conversions/{key}/convert")]
    public async Task<IActionResult> Convert(long id, string key, ConvertBody body) =>
        (await mediator.Send(new ConvertRecordRequest(id, key, body.RowVersion, body.Values, body.Lines))).ToActionResult(this);
}
