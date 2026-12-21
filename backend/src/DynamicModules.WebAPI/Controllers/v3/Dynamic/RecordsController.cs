using DynamicModules.Application.Dynamic.RecordService.Queries.PreviewRow;
using System.Text.Json;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.DeleteRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetLightRecords;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetPagedRecords;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecordByHost;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecordHistory;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace DynamicModules.WebAPI.Controllers.v3.Dynamic;

[ApiController]
[Route("api/v3/dynamic")]
public class RecordsController(IMediator mediator) : ControllerBase
{
    public record CreateRecordBody(
        Dictionary<string, JsonElement?> Values, string? HostKey = null, Dictionary<string, List<DetailRowInput>>? Details = null);
    public record UpdateRecordBody(
        Dictionary<string, JsonElement?> Values, string RowVersion, Dictionary<string, List<DetailRowInput>>? Details = null, string? AmendReason = null);

    public record PreviewRowBody(
        Dictionary<string, JsonElement?>? Values, Dictionary<string, JsonElement?>? Previous = null,
        Dictionary<string, JsonElement?>? HeaderValues = null, long? RecordId = null,
        HashSet<string>? ManualKeys = null);

    /// <summary>試算一列的系統帶值（key 可以是明細模組），不寫入。</summary>
    [HttpPost("modules/{key}/rows/preview")]
    public async Task<IActionResult> PreviewRow(string key, [FromBody] PreviewRowBody body) =>
        (await mediator.Send(new PreviewRowRequest(key, body.Values ?? [], body.Previous, body.HeaderValues, body.RecordId, body.ManualKeys))).ToActionResult(this);

    [HttpGet("modules/{key}/records/paged")]
    public async Task<IActionResult> Paged(
        string key, [FromQuery] int currentPage = 1, [FromQuery] int pagesSize = 10, [FromQuery] string? filter = null,
        [FromQuery(Name = "sortBy")] string[]? sortBy = null, [FromQuery(Name = "sortOrder")] string[]? sortOrder = null,
        [FromQuery] string? q = null, [FromQuery] bool mineOnly = false) =>
        (await mediator.Send(new GetPagedRecordsRequest(
            key, currentPage, pagesSize, filter, sortBy ?? [], sortOrder ?? [], q, RawApproval(), RawQuery("origin"), mineOnly))).ToActionResult(this);

    /// <summary>approval 取原始查詢值：預設 binder 會把純空白（%20、%09）轉成 null 而繞過驗證（簽核設計 §13.4.1）；只有空字串與不帶才是不篩選。</summary>
    private string? RawApproval() => RawQuery("approval");

    private string? RawQuery(string name) => Request.Query.TryGetValue(name, out var v) ? v.ToString() : null;

    /// <summary>
    /// sourceModule、sourceField 指明挑選器在哪個參照欄位上，候選只列符合該欄位目標狀態守衛與上層過濾的記錄；
    /// 上層過濾另帶 parentValue（本單上層欄位目前的值）。
    /// </summary>
    [HttpGet("modules/{key}/records/light")]
    public async Task<IActionResult> Light(string key, [FromQuery] string? keyword = null, [FromQuery] int page = 1, [FromQuery] int size = 20) =>
        (await mediator.Send(new GetLightRecordsRequest(
            key, keyword, page, size, RawQuery("sourceModule"), RawQuery("sourceField"), RawQuery("parentValue"),
            RawQuery("ids"), RawQuery("excludeIds"))))
        .ToActionResult(this);

    [HttpPost("modules/{key}/records")]
    public async Task<IActionResult> Create(string key, CreateRecordBody body) =>
        (await mediator.Send(new CreateRecordRequest(key, body.Values, body.HostKey, body.Details))).ToActionResult(this);

    [HttpGet("modules/{key}/records/by-host/{hostKey}")]
    public async Task<IActionResult> GetByHost(string key, string hostKey) =>
        (await mediator.Send(new GetRecordByHostRequest(key, hostKey))).ToActionResult(this);

    /// <summary>複製記錄（s4p2 K-04）：以這筆的表頭與明細建一筆起始狀態的新記錄；權限＝來源 Read＋模組 Add。</summary>
    [HttpPost("records/{id:long}/copy")]
    public async Task<IActionResult> Copy(long id) =>
        (await mediator.Send(new DynamicModules.Application.Dynamic.RecordService.Commands.CopyRecord.CopyRecordRequest(id))).ToActionResult(this);

    [HttpGet("records/{id:long}")]
    public async Task<IActionResult> Get(long id) =>
        (await mediator.Send(new GetRecordRequest(id))).ToActionResult(this);

    [HttpGet("records/{id:long}/effects")]
    public async Task<IActionResult> Effects(long id) =>
        (await mediator.Send(new DynamicModules.Application.Dynamic.EventService.GetRecordEffectsRequest(id))).ToActionResult(this);

    [HttpGet("records/{id:long}/history")]
    public async Task<IActionResult> History(
        long id, [FromQuery] int currentPage = 1, [FromQuery] int pagesSize = 20, [FromQuery] string? locale = null) =>
        (await mediator.Send(new GetRecordHistoryRequest(id, currentPage, pagesSize, locale))).ToActionResult(this);

    [HttpGet("records/{id:long}/amendments")]
    public async Task<IActionResult> Amendments(long id, [FromQuery] string? locale = null) =>
        (await mediator.Send(new DynamicModules.Application.Dynamic.AmendService.Queries.GetRecordAmendments.GetRecordAmendmentsRequest(id, locale))).ToActionResult(this);

    [HttpPut("records/{id:long}")]
    public async Task<IActionResult> Update(long id, UpdateRecordBody body) =>
        (await mediator.Send(new UpdateRecordRequest(id, body.Values, body.RowVersion, body.Details) { AmendReason = body.AmendReason })).ToActionResult(this);

    [HttpDelete("records/{id:long}")]
    public async Task<IActionResult> Delete(long id, [FromQuery] string rowVersion) =>
        (await mediator.Send(new DeleteRecordRequest(id, rowVersion))).ToActionResult(this);
}
