using DynamicModules.Application.Dynamic.MailService;
using DynamicModules.Application.Dynamic.OpsService;
using DynamicModules.Application.Dynamic.OpsService.Alerts;
using DynamicModules.Application.Dynamic.OpsService.Audit;
using DynamicModules.Application.Dynamic.OpsService.Backup;
using DynamicModules.Application.Dynamic.OpsService.Center;
using DynamicModules.Application.Dynamic.OpsService.Monitor;
using System.Text.Json;
using System.Security.Claims;
using DynamicModules.WebAPI.Ops;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace DynamicModules.WebAPI.Controllers.v3.Dynamic;

/// <summary>維運資訊（設計 docs/superpowers/specs/2026-11-11-ops-observability-design.md §10）。</summary>
[ApiController]
[Route("api/v3/dynamic")]
public class OpsController(IMediator mediator) : ControllerBase
{
    [HttpGet("system/ops/info")]
    public async Task<IActionResult> Info() => (await mediator.Send(new GetOpsInfoRequest())).ToActionResult(this);

    /// <summary>稽核清單（維運設計 §17.5）；時間 ISO 8601 UTC，cursor 是上一頁回的 nextCursor。</summary>
    [HttpGet("system/ops/audit")]
    public async Task<IActionResult> Audit(
        [FromQuery] DateTime? fromUtc, [FromQuery] DateTime? toUtc, [FromQuery] string? actorUserId, [FromQuery] string? action,
        [FromQuery] string? actionGroup, [FromQuery] string? channel, [FromQuery] string? result, [FromQuery] string? targetKind,
        [FromQuery] string? targetId, [FromQuery] string? cursor, [FromQuery] int? limit) =>
        (await mediator.Send(new ListAuditRequest(fromUtc, toUtc, actorUserId, action, actionGroup, channel, result, targetKind, targetId,
            cursor, limit))).ToActionResult(this);

    [HttpGet("system/ops/audit/actions")]
    public async Task<IActionResult> AuditActions() => (await mediator.Send(new GetAuditActionsRequest())).ToActionResult(this);

    [HttpGet("system/ops/audit/{id:long}")]
    public async Task<IActionResult> AuditDetail(long id) => (await mediator.Send(new GetAuditRequest(id))).ToActionResult(this);

    // 產品內備份（備份設計 §11）：沒有刪除、下載、改位置的 API
    [HttpGet("system/ops/backups")]
    public async Task<IActionResult> Backups([FromQuery] long? cursor) => (await mediator.Send(new GetBackupsRequest(cursor))).ToActionResult(this);

    [HttpGet("system/ops/backups/{id:long}")]
    public async Task<IActionResult> Backup(long id) => (await mediator.Send(new GetBackupRunRequest(id))).ToActionResult(this);

    /// <summary>立即備份：排進佇列就回 202 與那一筆，執行器下一輪領走。</summary>
    [HttpPost("system/ops/backups")]
    public async Task<IActionResult> RequestBackup()
    {
        var result = await mediator.Send(new RequestBackupRequest());
        return result.IsSuccess ? Accepted(result.Data) : result.ToActionResult(this);
    }

    /// <summary>監控總覽（維運設計 §17.5）：整體狀態、各檢查、未結事件數、需要處理清單、排程器、告警通道（o2c 前一律未設定）。</summary>
    [HttpGet("system/ops/overview")]
    public async Task<IActionResult> Overview() => (await mediator.Send(new GetOpsOverviewRequest())).ToActionResult(this);

    [HttpGet("system/ops/health-checks")]
    public async Task<IActionResult> HealthChecks() => (await mediator.Send(new ListHealthChecksRequest())).ToActionResult(this);

    /// <summary>改開關、間隔、門檻：欄位省略＝不變，送 null＝回到出廠值；version 是 GET 讀到的版本，別人先存過回 409 stale。</summary>
    [HttpPut("system/ops/health-checks/{code}")]
    public async Task<IActionResult> UpdateHealthCheck(string code, [FromBody] JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object) return BadRequest();
        if (Read<VersionBody>(body, "健康檢查") is not { } b) return BadRequest();
        return (await mediator.Send(new UpdateHealthCheckRequest(code,
            Field(body, "enabled", e => e.GetBoolean()), Field(body, "intervalMinutes", e => e.GetInt32()),
            Field(body, "warn", e => e.GetInt64()), Field(body, "critical", e => e.GetInt64()), b.Version))).ToActionResult(this);
    }

    public sealed record VersionBody(string? Version);

    [HttpPost("system/ops/health-checks/{code}/run")]
    public async Task<IActionResult> RunHealthCheck(string code) => (await mediator.Send(new RunHealthCheckRequest(code))).ToActionResult(this);

    [HttpGet("system/ops/health-checks/{code}/results")]
    public async Task<IActionResult> HealthCheckResults(string code, [FromQuery] DateTime? fromUtc, [FromQuery] DateTime? toUtc, [FromQuery] int? limit) =>
        (await mediator.Send(new GetHealthCheckResultsRequest(code, fromUtc, toUtc, limit))).ToActionResult(this);

    /// <summary>事件清單；status 可逗號分隔多個（open,acknowledged），cursor 是上一頁回的 nextCursor。</summary>
    [HttpGet("system/ops/incidents")]
    public async Task<IActionResult> Incidents([FromQuery] string? status, [FromQuery] string? category, [FromQuery] string? severity,
        [FromQuery] string? cursor, [FromQuery] int? limit) =>
        (await mediator.Send(new ListIncidentsRequest(status, category, severity, cursor, limit))).ToActionResult(this);

    [HttpGet("system/ops/incidents/{id:long}")]
    public async Task<IActionResult> Incident(long id) => (await mediator.Send(new GetIncidentRequest(id))).ToActionResult(this);

    [HttpPost("system/ops/incidents/{id:long}/acknowledge")]
    public async Task<IActionResult> Acknowledge(long id, IncidentStateBody body) =>
        (await mediator.Send(new AcknowledgeIncidentRequest(id, body.ExpectedStatus))).ToActionResult(this);

    [HttpPost("system/ops/incidents/{id:long}/resolve")]
    public async Task<IActionResult> Resolve(long id, IncidentStateBody body) =>
        (await mediator.Send(new ResolveIncidentRequest(id, body.ExpectedStatus, body.Note))).ToActionResult(this);

    public sealed record IncidentStateBody(string? ExpectedStatus, string? Note);

    /// <summary>維運中心分頁（O3 設計 §12.4，地端）：版別、網址是否設定、匿名回報與新版本查詢的狀態。</summary>
    [HttpGet("system/ops/center")]
    public async Task<IActionResult> Center() => (await mediator.Send(new GetOpsCenterStatusRequest())).ToActionResult(this);

    /// <summary>送出紀錄：新到舊、每頁 50 筆，beforeId 是上一頁回的 nextBeforeId；清單不含原文。</summary>
    [HttpGet("system/ops/center/sent")]
    public async Task<IActionResult> CenterSent([FromQuery] long? beforeId) =>
        (await mediator.Send(new ListOpsCenterSentRequest(beforeId))).ToActionResult(this);

    /// <summary>一筆送出紀錄的原文（送出時的 JSON 原樣）。</summary>
    [HttpGet("system/ops/center/sent/{id:long}")]
    public async Task<IActionResult> CenterSentDetail(long id) => (await mediator.Send(new GetOpsCenterSentRequest(id))).ToActionResult(this);

    /// <summary>立即檢查新版本：雲端版、未設定網址、開關關閉回 409；60 秒內重按回 429。</summary>
    [HttpPost("system/ops/center/check-update")]
    public async Task<IActionResult> CenterCheckUpdate() => (await mediator.Send(new CheckOpsCenterUpdateRequest())).ToActionResult(this);

    /// <summary>SMTP 告警通道設定（維運設計 §17.5）：啟用、收件信箱、信件語系；連線在寄信設定（system/mail-settings）。</summary>
    [HttpGet("system/ops/channels/smtp")]
    public async Task<IActionResult> SmtpChannel() => (await mediator.Send(new GetSmtpChannelRequest())).ToActionResult(this);

    /// <summary>存告警通道：mailLocale 省略＝不變、null＝回出廠；version 是 GET 讀到的版本，別人先存過回 409 stale。Demo 站 403。</summary>
    [HttpPut("system/ops/channels/smtp")]
    public async Task<IActionResult> UpdateSmtpChannel([FromBody] JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object) return BadRequest();
        var b = Read<SmtpChannelBody>(body, "告警通道");
        if (b is null) return BadRequest();
        var localeSet = body.TryGetProperty("mailLocale", out var locale);
        if (localeSet && locale.ValueKind is not (JsonValueKind.Null or JsonValueKind.String)) throw new BadHttpRequestException("欄位 mailLocale 的型別不對");
        return (await mediator.Send(new UpdateSmtpChannelRequest(b.Enabled, b.ToAddresses, localeSet,
            localeSet && locale.ValueKind == JsonValueKind.String ? locale.GetString() : null, b.Version))).ToActionResult(this);
    }

    /// <summary>用已儲存的寄信設定寄測試信到全部收件信箱（不能臨時填地址）；失敗 422 帶 stage 與 serverCode。Demo 站 403。</summary>
    [HttpPost("system/ops/channels/smtp/test")]
    public async Task<IActionResult> TestSmtpChannel() => (await mediator.Send(new SendSmtpTestRequest())).ToActionResult(this);

    public sealed record SmtpChannelBody(bool Enabled, IReadOnlyList<string>? ToAddresses, string? Version);

    /// <summary>核心寄信設定（帳號信與告警信共用的 SMTP 連線）：密碼不回傳，只回 hasPassword／passwordUnreadable。</summary>
    [HttpGet("system/mail-settings")]
    public async Task<IActionResult> MailSettings() => (await mediator.Send(new GetMailSettingsRequest())).ToActionResult(this);

    /// <summary>帳號信寄送紀錄（帳號安全設計 §6.6）：新到舊、每頁 50 筆；Demo 站多帶收件匣的整封信。</summary>
    [HttpGet("system/mail-outbox")]
    public async Task<IActionResult> MailOutbox([FromQuery] int page = 1) =>
        (await mediator.Send(new Application.Dynamic.AccountService.Email.ListMailOutboxRequest(page))).ToActionResult(this);

    /// <summary>存寄信設定：password 省略或 null＝不變、""＝清除；version 是 GET 讀到的版本，別人先存過回 409 stale。Demo 站 403。</summary>
    [HttpPut("system/mail-settings")]
    public async Task<IActionResult> UpdateMailSettings([FromBody] JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object) return BadRequest();
        var b = Read<MailSettingsBody>(body, "寄信設定");
        if (b is null) return BadRequest();
        return (await mediator.Send(new UpdateMailSettingsRequest(b.Host, b.Port, b.Security, b.UserName, b.Password, b.FromAddress, b.FromName, b.Version)))
            .ToActionResult(this);
    }

    /// <summary>用已儲存的寄信設定寄測試信到寄件地址本身；失敗 422 帶 stage 與 serverCode。Demo 站 403。</summary>
    [HttpPost("system/mail-settings/test")]
    public async Task<IActionResult> TestMailSettings() => (await mediator.Send(new SendMailSettingsTestRequest())).ToActionResult(this);

    public sealed record MailSettingsBody(string? Host, int Port, string? Security, string? UserName, string? Password, string? FromAddress,
        string? FromName, string? Version);

    private static T? Read<T>(JsonElement body, string what)
    {
        try
        {
            return body.Deserialize<T>(JsonBody);
        }
        catch (JsonException)
        {
            throw new BadHttpRequestException($"{what}的欄位型別不對");
        }
    }

    private static readonly JsonSerializerOptions JsonBody = new(JsonSerializerDefaults.Web);

    /// <summary>JSON 欄位的三態：沒有這個鍵＝不變；值是 null＝回出廠值；型別不對當成不合法的值（交給 400）。</summary>
    private static Optional<T> Field<T>(JsonElement body, string name, Func<JsonElement, T> read) where T : struct
    {
        if (!body.TryGetProperty(name, out var e)) return Optional<T>.Unset;
        if (e.ValueKind == JsonValueKind.Null) return new(true, null);
        try
        {
            return new(true, read(e));
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException)
        {
            throw new BadHttpRequestException($"欄位 {name} 的型別不對");
        }
    }

    /// <summary>前端回報程式錯誤：登入與否都收（SessionMiddleware 的可選登入分支）；只記 log，回 204。</summary>
    [HttpPost("ops/client-errors")]
    [TypeFilter(typeof(ClientErrorGuardFilter))]
    public async Task<IActionResult> ClientErrors(ClientErrorReport report)
    {
        var result = await mediator.Send(new ReportClientErrorRequest(report, User.FindFirstValue(ClaimTypes.NameIdentifier), Request.Host.Value));
        return result.IsSuccess ? NoContent() : result.ToActionResult(this);
    }
}
