using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.ExportService.Queries.ExportRecords;
using DynamicModules.Application.Dynamic.ReportService.Commands.CopyReport;
using DynamicModules.Application.Dynamic.ReportService.Commands.CreateReport;
using DynamicModules.Application.Dynamic.ReportService.Commands.DeleteReport;
using DynamicModules.Application.Dynamic.ReportService.Commands.SetReportShares;
using DynamicModules.Application.Dynamic.ReportService.Commands.UpdateReport;
using DynamicModules.Application.Dynamic.ReportService.Data;
using DynamicModules.Application.Dynamic.ReportService.Queries.DrillReport;
using DynamicModules.Application.Dynamic.ReportService.Queries.ExportReport;
using DynamicModules.Application.Dynamic.ReportService.Queries.GetReport;
using DynamicModules.Application.Dynamic.ReportService.Queries.GetReportCatalog;
using DynamicModules.Application.Dynamic.ReportService.Queries.GetReportShareTargets;
using DynamicModules.Application.Dynamic.ReportService.Queries.GetReports;
using DynamicModules.Application.Dynamic.ReportService.Queries.PreviewReport;
using DynamicModules.Application.Dynamic.ReportService.Queries.RunReport;
using DynamicModules.Domain.Reports;
using MediatR;
using Microsoft.AspNetCore.Mvc;
using System.Text.Json.Serialization;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.WebAPI.Controllers.v3.Dynamic;

/// <summary>自助報表。定義用 JsonElement 接，缺清單時交給 handler 驗證回 400，不被 MVC 的非 null 檢查先擋成另一種格式。</summary>
[ApiController]
[Route("api/v3/dynamic/reports")]
public class ReportsController(IMediator mediator) : ControllerBase
{
    /// <summary>Name 收多語物件，或字串（＝只有繁中，舊畫面相容，名稱多語設計 §6.1）。</summary>
    public record SaveBody([property: JsonConverter(typeof(I18nTextOrStringJsonConverter))] I18nText? Name, JsonElement? Definition);

    public record SharesBody(List<long>? GroupIds);

    public record RunBody(ReportDateRange? Range, List<long>? DepartmentIds = null, bool? IncludeSubDepartments = null);

    /// <summary>MeasureId：點的是哪個量值的格子（量值有期間窗口時，下鑽用同一個窗口，s3b4 §7.3）；Statement：列結構報表的哪一格（§8.5）。</summary>
    public record DrillBody(List<string>? GroupKeys, ReportDateRange? Range, List<long>? DepartmentIds = null, bool? IncludeSubDepartments = null,
        string? MeasureId = null, StatementDrill? Statement = null);

    private IActionResult Bad(string key, string message) =>
        ServiceResult.Invalid(new Dictionary<string, string[]> { [key] = [message] }).ToActionResult(this);

    private static ReportDefinition? ParseDefinition(JsonElement? json)
    {
        if (json is not { ValueKind: JsonValueKind.Object } el) return null;
        try { return ReportDefinition.Parse(el.GetRawText()); }
        catch (JsonException) { return null; }
    }

    [HttpGet]
    public async Task<IActionResult> List() => (await mediator.Send(new GetReportsRequest())).ToActionResult(this);

    /// <summary>分享對話框的群組選項（只有 id 與名稱）；任何登入者可讀。</summary>
    [HttpGet("share-targets")]
    public async Task<IActionResult> ShareTargets() => (await mediator.Send(new GetReportShareTargetsRequest())).ToActionResult(this);

    [HttpGet("catalog")]
    public async Task<IActionResult> Catalog([FromQuery] string? locale = null) =>
        (await mediator.Send(new GetReportMainModulesRequest(locale))).ToActionResult(this);

    [HttpGet("catalog/{moduleKey}")]
    public async Task<IActionResult> ModuleCatalog(string moduleKey, [FromQuery] string? locale = null) =>
        (await mediator.Send(new GetReportCatalogRequest(moduleKey, locale))).ToActionResult(this);

    /// <summary>系統資料來源（任務、任務事件）；不併進 catalog，現在的設計器拿 catalog 當主模組選單（J11）。</summary>
    [HttpGet("datasets")]
    public async Task<IActionResult> Datasets([FromQuery] string? locale = null) =>
        (await mediator.Send(new GetReportDatasetsRequest(locale))).ToActionResult(this);

    [HttpGet("datasets/{dataset}/catalog")]
    public async Task<IActionResult> DatasetCatalog(string dataset, [FromQuery] string? locale = null) =>
        (await mediator.Send(new GetReportDatasetCatalogRequest(dataset, locale))).ToActionResult(this);

    [HttpGet("{id:long}")]
    public async Task<IActionResult> Get(long id) => (await mediator.Send(new GetReportRequest(id))).ToActionResult(this);

    [HttpPost]
    public async Task<IActionResult> Create(SaveBody body) =>
        ParseDefinition(body.Definition) is not { } d
            ? Bad("definition", "報表定義格式錯誤")
            : (await mediator.Send(new CreateReportRequest(body.Name, d))).ToActionResult(this);

    [HttpPut("{id:long}")]
    public async Task<IActionResult> Update(long id, SaveBody body) =>
        ParseDefinition(body.Definition) is not { } d
            ? Bad("definition", "報表定義格式錯誤")
            : (await mediator.Send(new UpdateReportRequest(id, body.Name, d))).ToActionResult(this);

    [HttpDelete("{id:long}")]
    public async Task<IActionResult> Delete(long id) => (await mediator.Send(new DeleteReportRequest(id))).ToActionResult(this);

    [HttpPost("{id:long}/copy")]
    public async Task<IActionResult> Copy(long id) => (await mediator.Send(new CopyReportRequest(id))).ToActionResult(this);

    [HttpPut("{id:long}/shares")]
    public async Task<IActionResult> SetShares(long id, SharesBody body) =>
        body.GroupIds is null
            ? Bad("groupIds", "必填")
            : (await mediator.Send(new SetReportSharesRequest(id, body.GroupIds))).ToActionResult(this);

    [HttpPost("{id:long}/run")]
    public async Task<IActionResult> Run(long id, RunBody body, [FromQuery] string? locale = null) =>
        (await mediator.Send(new RunReportRequest(id, body.Range, locale, body.DepartmentIds, body.IncludeSubDepartments ?? true))).ToActionResult(this);

    [HttpPost("preview")]
    public async Task<IActionResult> Preview(JsonElement? body, [FromQuery] string? locale = null) =>
        ParseDefinition(body) is not { } d
            ? Bad("definition", "報表定義格式錯誤")
            : (await mediator.Send(new PreviewReportRequest(d, locale))).ToActionResult(this);

    [HttpPost("{id:long}/drill")]
    public async Task<IActionResult> Drill(long id, DrillBody body, [FromQuery] string? locale = null) =>
        body.GroupKeys is null
            ? Bad("groupKeys", "必填")
            : (await mediator.Send(new DrillReportRequest(id, body.GroupKeys, body.Range, locale, body.DepartmentIds, body.IncludeSubDepartments ?? true, body.MeasureId, body.Statement))).ToActionResult(this);

    /// <summary>匯出帶報表頁目前的暫時篩選：rangeKind／rangeN、departmentIds（可重複）、includeSubDepartments（預設 true）。</summary>
    [HttpGet("{id:long}/export")]
    public async Task<IActionResult> Export(long id, [FromQuery] string? locale = null, [FromQuery] string? rangeKind = null,
        [FromQuery] int? rangeN = null, [FromQuery] List<long>? departmentIds = null, [FromQuery] bool includeSubDepartments = true)
    {
        // 只給 rangeN 不給 rangeKind 是呼叫端的錯，明確回 400，不靜默忽略
        if (rangeKind is null && rangeN is not null) return Bad("rangeKind", "指定 rangeN 時必須同時指定 rangeKind");
        var range = rangeKind is null ? null : new ReportDateRange(rangeKind, rangeN);
        var result = await mediator.Send(new ExportReportRequest(id, locale, range, departmentIds, includeSubDepartments));
        return result.IsSuccess && result.Data is ExportFile file
            ? File(file.Content, file.ContentType, file.FileName)
            : result.ToActionResult(this);
    }
}
