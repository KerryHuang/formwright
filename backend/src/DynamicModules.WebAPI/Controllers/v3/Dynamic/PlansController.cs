using DynamicModules.Application.Dynamic.PlanService;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace DynamicModules.WebAPI.Controllers.v3.Dynamic;

/// <summary>計畫的排程設定（s4p 設計 §8.5）：看與改都限系統管理員，因為執行身分等於借用那個人的權限。</summary>
[ApiController]
[Route("api/v3/dynamic/plans/settings")]
public class PlansController(IMediator mediator) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List() => (await mediator.Send(new ListPlanSettingsRequest())).ToActionResult(this);

    [HttpPut("{key}")]
    public async Task<IActionResult> Save(string key, [FromBody] PlanScheduleBody body) =>
        (await mediator.Send(new SavePlanScheduleRequest(key, body))).ToActionResult(this);
}
