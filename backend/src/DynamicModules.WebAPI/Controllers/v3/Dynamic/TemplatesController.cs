using System.Globalization;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.TemplateService;
using DynamicModules.Application.Dynamic.TemplateService.Commands.ImportTemplate;
using DynamicModules.Application.Dynamic.TemplateService.Commands.InstantiateTemplate;
using DynamicModules.Application.Dynamic.TemplateService.Queries.ExportTemplate;
using DynamicModules.Application.Dynamic.TemplateService.Queries.GetTemplates;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace DynamicModules.WebAPI.Controllers.v3.Dynamic;

[ApiController]
[Route("api/v3/dynamic")]
public class TemplatesController(IMediator mediator) : ControllerBase
{
    public record InstantiateBody(List<InstantiateModuleInput>? Modules, List<string>? ExcludeFields);

    [HttpGet("templates")]
    public async Task<IActionResult> List() =>
        (await mediator.Send(new GetTemplatesRequest())).ToActionResult(this);

    [HttpPost("templates/{key}/instantiate")]
    public async Task<IActionResult> Instantiate(string key, InstantiateBody body) =>
        (await mediator.Send(new InstantiateTemplateRequest(key, body.Modules ?? [], body.ExcludeFields ?? [])))
        .ToActionResult(this);

    [HttpPost("templates/import")]
    [TypeFilter(typeof(RawBodyLimitFilter), Arguments = [TemplateJson.MaxBytes])]
    public async Task<IActionResult> Import()
    {
        using var reader = new StreamReader(Request.Body);
        return (await mediator.Send(new ImportTemplateRequest(await reader.ReadToEndAsync()))).ToActionResult(this);
    }

    /// <summary>有警告時標頭 X-Export-Warning-Count 放筆數，內容用 export-template/warnings 取。</summary>
    [HttpGet("modules/{key}/export-template")]
    public async Task<IActionResult> Export(string key)
    {
        var result = await mediator.Send(new ExportTemplateRequest(key));
        if (!result.IsSuccess || result.Data is not ExportTemplateResult export) return result.ToActionResult(this);
        if (export.Notes.Warnings.Count > 0)
            Response.Headers["X-Export-Warning-Count"] = export.Notes.Warnings.Count.ToString(CultureInfo.InvariantCulture);
        return File(export.File.Content, export.File.ContentType, export.File.FileName);
    }

    /// <summary>同一次匯出計算的完整警告（唯讀）；權限與匯出相同，匯不出時回同一個錯誤。</summary>
    [HttpGet("modules/{key}/export-template/warnings")]
    public async Task<IActionResult> ExportWarnings(string key)
    {
        var result = await mediator.Send(new ExportTemplateRequest(key));
        return result.IsSuccess && result.Data is ExportTemplateResult export
            ? ServiceResult.Success(export.Notes).ToActionResult(this)
            : result.ToActionResult(this);
    }
}
