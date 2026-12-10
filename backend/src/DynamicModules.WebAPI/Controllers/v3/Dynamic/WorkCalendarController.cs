using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.WorkCalendarService;
using DynamicModules.Domain.ValueObjects;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace DynamicModules.WebAPI.Controllers.v3.Dynamic;

/// <summary>核心工作日曆（HRM 設計 §6.2）：登入者都可讀；班別、例外日、匯入的系統管理員檢查在 SystemAdminBehavior。</summary>
[ApiController]
[Route("api/v3/dynamic/work-calendar")]
public class WorkCalendarController(IMediator mediator) : ControllerBase
{
    public record ScheduleBody(
        string? Code, I18nText? Name, string? Start, string? End, List<WorkBreakInput>? Breaks, List<string>? WeekPattern,
        bool? IsDefault, bool? Active, int SortOrder);

    public record DayBody(string? Kind, I18nText? Name);

    private static WorkScheduleInput ToInput(ScheduleBody b) =>
        new(b.Code ?? "", b.Name ?? new I18nText(), b.Start ?? "", b.End ?? "", b.Breaks ?? [], b.WeekPattern ?? [],
            b.IsDefault ?? false, b.Active ?? true, b.SortOrder);

    [HttpGet]
    public async Task<IActionResult> Get([FromQuery] DateOnly? from, [FromQuery] DateOnly? to) =>
        (await mediator.Send(new GetWorkCalendarRequest(from, to))).ToActionResult(this);

    [HttpPost("schedules")]
    public async Task<IActionResult> CreateSchedule(ScheduleBody body) =>
        (await mediator.Send(new CreateWorkScheduleRequest(ToInput(body)))).ToActionResult(this);

    [HttpPut("schedules/{id:long}")]
    public async Task<IActionResult> UpdateSchedule(long id, ScheduleBody body) =>
        (await mediator.Send(new UpdateWorkScheduleRequest(id, ToInput(body)))).ToActionResult(this);

    [HttpDelete("schedules/{id:long}")]
    public async Task<IActionResult> DeleteSchedule(long id) =>
        (await mediator.Send(new DeleteWorkScheduleRequest(id))).ToActionResult(this);

    /// <summary>設定一天的例外；kind 空白表示移除（照班別）。</summary>
    [HttpPut("days/{date}")]
    public async Task<IActionResult> SetDay(DateOnly date, DayBody body) =>
        (await mediator.Send(new SetCalendarDayRequest(date, body.Kind, body.Name))).ToActionResult(this);

    /// <summary>CSV 匯入：commit=false 預覽（回傳 fingerprint）、true 確認寫入（帶回 fingerprint）；大小上限沿用匯入政策（<see cref="ImportBodyLimitFilter"/>）。</summary>
    [HttpPost("import")]
    [TypeFilter(typeof(ImportBodyLimitFilter))]
    public async Task<IActionResult> Import(IFormFile? file, [FromQuery] bool commit = false, [FromQuery] string? fingerprint = null)
    {
        byte[] content = [];
        if (file is not null)
        {
            using var buffer = new MemoryStream();
            await file.CopyToAsync(buffer);
            content = buffer.ToArray();
        }
        var result = commit
            ? await mediator.Send(new ImportCalendarRequest(content, fingerprint))
            : await mediator.Send(new PreviewCalendarImportRequest(content));
        return result.ToActionResult(this);
    }
}
