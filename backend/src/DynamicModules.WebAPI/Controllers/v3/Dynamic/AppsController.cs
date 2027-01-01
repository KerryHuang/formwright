using System.Globalization;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Commands;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.AppService.GroupMap;
using DynamicModules.Application.Dynamic.AppService.Queries;
using DynamicModules.Application.Dynamic.ExportService.Queries.ExportRecords;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace DynamicModules.WebAPI.Controllers.v3.Dynamic;

/// <summary>應用程式套件與開關：開啟把套件展開成客戶自己的模組，關閉只停止寫入、資料與引用仍可查閱。</summary>
[ApiController]
[Route("api/v3/dynamic")]
public class AppsController(IMediator mediator) : ControllerBase
{
    public record CloseBody(bool Cascade);
    public record IntegrationEnabledBody(bool Enabled);
    public record IntegrationNotifyBody(List<long>? GroupIds, string? Token);

    [HttpGet("apps/packages")]
    public async Task<IActionResult> Packages() => (await mediator.Send(new GetAppPackagesRequest())).ToActionResult(this);

    /// <summary>1 MiB 以上回 413 與說明（<see cref="RawBodyLimitFilter"/>），不進處理器。</summary>
    [HttpPost("apps/packages/import")]
    [TypeFilter(typeof(RawBodyLimitFilter), Arguments = [AppJson.MaxBytes])]
    public async Task<IActionResult> Import()
    {
        using var buffer = new MemoryStream();
        await Request.Body.CopyToAsync(buffer);
        return (await mediator.Send(new ImportAppPackageRequest(buffer.ToArray()))).ToActionResult(this);
    }

    [HttpGet("apps/packages/{id}")]
    public async Task<IActionResult> Package(string id) => (await mediator.Send(new GetAppPackageRequest(id))).ToActionResult(this);

    [HttpPost("apps/packages/{id}/preview")]
    public async Task<IActionResult> Preview(string id, OpenAppBody? body) =>
        (await mediator.Send(new PreviewOpenAppRequest(id, body ?? new OpenAppBody(null, null, null, null)))).ToActionResult(this);

    [HttpPost("apps/packages/{id}/open")]
    public async Task<IActionResult> Open(string id, OpenAppBody? body) =>
        (await mediator.Send(new OpenAppRequest(id, body ?? new OpenAppBody(null, null, null, null)))).ToActionResult(this);

    [HttpGet("apps")]
    public async Task<IActionResult> List() => (await mediator.Send(new GetAppsRequest())).ToActionResult(this);

    [HttpGet("apps/{key}")]
    public async Task<IActionResult> Get(string key) => (await mediator.Send(new GetAppRequest(key))).ToActionResult(this);

    [HttpPost("apps/{key}/upgrade/preview")]
    public async Task<IActionResult> UpgradePreview(string key, UpgradeBody? body) =>
        (await mediator.Send(new PreviewAppUpgradeRequest(key, body ?? new UpgradeBody(null, null)))).ToActionResult(this);

    /// <summary>套用升級（套件更新設計 §8.3）：token 和現在重算的不同回 409；勾了不能套用的或相依沒勾回 400。</summary>
    [HttpPost("apps/{key}/upgrade")]
    public async Task<IActionResult> Upgrade(string key, UpgradeApplyBody body) =>
        (await mediator.Send(new ApplyAppUpgradeRequest(key, body))).ToActionResult(this);

    [HttpPost("apps/{key}/close")]
    public async Task<IActionResult> Close(string key, CloseBody? body) =>
        (await mediator.Send(new CloseAppRequest(key, body?.Cascade ?? false))).ToActionResult(this);

    [HttpPost("apps/{key}/reopen")]
    public async Task<IActionResult> Reopen(string key) => (await mediator.Send(new ReopenAppRequest(key))).ToActionResult(this);

    [HttpPost("apps/{key}/integrations/{code}/retry")]
    public async Task<IActionResult> RetryIntegration(string key, string code) =>
        (await mediator.Send(new RetryIntegrationRequest(key, code))).ToActionResult(this);

    /// <summary>補連動的候選記錄（s2e §4.14）：after 游標分頁，回 hasMore 與 next，不回總數。</summary>
    [HttpGet("apps/{key}/integrations/{code}/catch-up-candidates")]
    public async Task<IActionResult> CatchUpCandidates(string key, string code, [FromQuery] string @event, [FromQuery] long? after, [FromQuery] int? size) =>
        (await mediator.Send(new Application.Dynamic.EventService.CatchUp.GetCatchUpCandidatesRequest(key, code, @event, after, size))).ToActionResult(this);

    [HttpPut("apps/{key}/integrations/{code}")]
    public async Task<IActionResult> SetIntegrationEnabled(string key, string code, IntegrationEnabledBody body) =>
        (await mediator.Send(new SetIntegrationEnabledRequest(key, code, body.Enabled))).ToActionResult(this);

    /// <summary>調整整合事件的變更通知群組（#576）：整份換掉，空清單是不通知任何人；token 是詳細頁給的版本，過期回 409（integrationNotifyStale）。</summary>
    [HttpPut("apps/{key}/integrations/{code}/events/{event}/notify")]
    public async Task<IActionResult> SetIntegrationNotify(string key, string code, string @event, IntegrationNotifyBody body) =>
        (await mediator.Send(new SetIntegrationNotifyRequest(key, code, @event, body.GroupIds, body.Token))).ToActionResult(this);

    /// <summary>
    /// 積木包群組目前對應到哪個權限群組（階段 5 設計 §9.3）。群組對應的三條路由不放在 apps/{key} 底下：積木包代號可以是 packages，會和 apps/packages/{id} 撞在一起。
    /// </summary>
    [HttpGet("app-group-maps/{key}")]
    public async Task<IActionResult> GroupMap(string key) => (await mediator.Send(new GetAppGroupMapRequest(key))).ToActionResult(this);

    /// <summary>調整對應的預覽：會加到目標群組的權限；套用要帶回 token。</summary>
    [HttpPost("app-group-maps/{key}/preview")]
    public async Task<IActionResult> GroupMapPreview(string key, GroupMapPreviewBody body) =>
        (await mediator.Send(new PreviewGroupMapRequest(key, body))).ToActionResult(this);

    /// <summary>套用對應：只新增或放寬；token 和現在重算的不同回 409（groupMapStale）。</summary>
    [HttpPut("app-group-maps/{key}/{groupCode}")]
    public async Task<IActionResult> SetGroupMap(string key, string groupCode, GroupMapApplyBody body) =>
        (await mediator.Send(new SetAppGroupMapRequest(key, groupCode, body))).ToActionResult(this);

    /// <summary>刪除前的唯讀預檢：能刪、不能刪都回 200 與 DeleteAppCheck（判斷同 DELETE）。</summary>
    [HttpGet("apps/{key}/delete-check")]
    public async Task<IActionResult> DeleteCheck(string key) =>
        (await mediator.Send(new GetAppDeleteCheckRequest(key))).ToActionResult(this);

    [HttpDelete("apps/{key}")]
    public async Task<IActionResult> Delete(string key, [FromQuery] int? purged) =>
        (await mediator.Send(new DeleteAppRequest(key, purged))).ToActionResult(this);

    /// <summary>由目前的成員模組重新產生套件檔；有警告時標頭 X-Export-Warning-Count 放筆數（清單無上限，不放標頭），內容用 export/warnings 取。</summary>
    [HttpGet("apps/{key}/export")]
    public async Task<IActionResult> Export(string key)
    {
        var result = await mediator.Send(new ExportAppRequest(key));
        if (!result.IsSuccess || result.Data is not AppExportResult export) return result.ToActionResult(this);
        if (export.Notes.Warnings.Count > 0)
            Response.Headers["X-Export-Warning-Count"] = export.Notes.Warnings.Count.ToString(CultureInfo.InvariantCulture);
        return File(export.File.Content, export.File.ContentType, export.File.FileName);
    }

    /// <summary>同一次匯出計算的完整警告（唯讀）；權限與匯出相同，匯不出時回同一個錯誤。</summary>
    [HttpGet("apps/{key}/export/warnings")]
    public async Task<IActionResult> ExportWarnings(string key)
    {
        var result = await mediator.Send(new ExportAppRequest(key));
        return result.IsSuccess && result.Data is AppExportResult export
            ? ServiceResult.Success(export.Notes).ToActionResult(this)
            : result.ToActionResult(this);
    }
}
