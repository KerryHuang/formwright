using DynamicModules.Application.Dynamic.FieldService.Commands.AddBlock;
using DynamicModules.Application.Dynamic.FieldService.Commands.AddField;
using DynamicModules.Application.Dynamic.FieldService.Commands.UpdateBlock;
using DynamicModules.Application.Dynamic.FieldService.Queries.GetRollupSources;
using DynamicModules.Application.Dynamic.ModuleService.Commands.ActivateModule;
using DynamicModules.Application.Dynamic.ModuleService.Commands.CreateModule;
using DynamicModules.Application.Dynamic.ModuleService.Commands.DeactivateModule;
using DynamicModules.Application.Dynamic.ModuleService.Commands.PatchModule;
using DynamicModules.Application.Dynamic.ModuleService.Commands.SetModuleSubject;
using DynamicModules.Application.Dynamic.ModuleService.Commands.UpdateModule;
using DynamicModules.Application.Dynamic.ModuleService.Queries.GetModule;
using DynamicModules.Application.Dynamic.ModuleService.Queries.GetModules;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using System.Text.Json;
using System.Text.Json.Serialization;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace DynamicModules.WebAPI.Controllers.v3.Dynamic;

[ApiController]
[Route("api/v3/dynamic")]
public class ModulesController(IMediator mediator) : ControllerBase
{
    public record CreateModuleBody(string Key, I18nText Name, string? Icon, [property: JsonConverter(typeof(I18nTextOrStringJsonConverter))] I18nText? Section,
        ModuleKind Kind = ModuleKind.Standalone, string? HostEntityKey = null);
    public record UpdateModuleBody(I18nText Name, string? Icon, [property: JsonConverter(typeof(I18nTextOrStringJsonConverter))] I18nText? Section, long? TitleFieldId, string? TitleTemplate = null,
        bool? TasksEnabled = null);
    public record AddBlockBody(I18nText Label);
    public record UpdateBlockBody(I18nText Label, bool Collapsed, int? Columns);
    public record AddFieldBody(long BlockId, FieldType Type, I18nText Label, FieldConfig Config, bool? ExcludeFromAi = null);

    [HttpGet("modules")]
    public async Task<IActionResult> List() =>
        (await mediator.Send(new GetModulesRequest())).ToActionResult(this);

    [HttpGet("modules/{key}")]
    public async Task<IActionResult> Get(string key) =>
        (await mediator.Send(new GetModuleRequest(key))).ToActionResult(this);

    [HttpPost("modules")]
    public async Task<IActionResult> Create(CreateModuleBody body) =>
        (await mediator.Send(new CreateModuleRequest(body.Key, body.Name, body.Icon, body.Section, body.Kind, body.HostEntityKey))).ToActionResult(this);

    /// <summary>整份覆蓋模組設定：沒帶或 null 的欄位會清空（tasksEnabled 除外，沒帶代表不改）。多人或多分頁並行編輯請用 PATCH。</summary>
    [HttpPut("modules/{key}")]
    public async Task<IActionResult> Update(string key, UpdateModuleBody body) =>
        (await mediator.Send(new UpdateModuleRequest(key, body.Name, body.Icon, body.Section, body.TitleFieldId, body.TitleTemplate, body.TasksEnabled)))
        .ToActionResult(this);

    /// <summary>
    /// 部分更新模組設定（name、icon、section、titleFieldId、titleTemplate、tasksEnabled）：沒送的鍵不改，送 null 代表清除；
    /// 所以收原始 JSON，不綁定成 DTO。表外的鍵回 400。
    /// </summary>
    [HttpPatch("modules/{key}")]
    public async Task<IActionResult> Patch(string key, [FromBody] JsonElement body) =>
        (await mediator.Send(new PatchModuleRequest(key, body))).ToActionResult(this);

    /// <summary>設定資料範圍依據（記錄主體，HRM 設計 §8.4）：權限設定持有者與系統管理員才能改；null 清掉。</summary>
    [HttpPut("modules/{key}/subject")]
    public async Task<IActionResult> SetSubject(string key, [FromBody] ModuleSubjectBody body) =>
        (await mediator.Send(new SetModuleSubjectRequest(key, body.PersonFieldId, body.DepartmentFieldId))).ToActionResult(this);

    [HttpGet("modules/{key}/rollup-sources")]
    public async Task<IActionResult> RollupSources(string key) =>
        (await mediator.Send(new GetRollupSourcesRequest(key))).ToActionResult(this);

    /// <summary>設計器：欄位能不能勾「入帳後仍可補」（fl1 D-11）。既有欄位帶 fieldId，新增中的欄位帶 type。</summary>
    [HttpGet("modules/{key}/annotation-eligibility")]
    public async Task<IActionResult> AnnotationEligibility(string key, [FromQuery] long? fieldId, [FromQuery] FieldType type) =>
        (await mediator.Send(new DynamicModules.Application.Dynamic.FieldService.Queries.GetAnnotationEligibility.GetAnnotationEligibilityRequest(key, fieldId, type)))
            .ToActionResult(this);

    [HttpPost("modules/{key}/activate")]
    public async Task<IActionResult> Activate(string key) =>
        (await mediator.Send(new ActivateModuleRequest(key))).ToActionResult(this);

    [HttpPost("modules/{key}/deactivate")]
    public async Task<IActionResult> Deactivate(string key) =>
        (await mediator.Send(new DeactivateModuleRequest(key))).ToActionResult(this);

    [HttpPost("modules/{key}/blocks")]
    public async Task<IActionResult> AddBlock(string key, AddBlockBody body) =>
        (await mediator.Send(new AddBlockRequest(key, body.Label, Designer: true))).ToActionResult(this);

    [HttpPut("blocks/{id:long}")]
    public async Task<IActionResult> UpdateBlock(long id, UpdateBlockBody body) =>
        (await mediator.Send(new UpdateBlockRequest(id, body.Label, body.Collapsed, body.Columns))).ToActionResult(this);

    [HttpPost("modules/{key}/fields")]
    public async Task<IActionResult> AddField(string key, AddFieldBody body) =>
        (await mediator.Send(new AddFieldRequest(key, body.BlockId, body.Type, body.Label, body.Config, Designer: true, ExcludeFromAi: body.ExcludeFromAi ?? false)))
        .ToActionResult(this);
}

public record ModuleSubjectBody(long? PersonFieldId, long? DepartmentFieldId);
