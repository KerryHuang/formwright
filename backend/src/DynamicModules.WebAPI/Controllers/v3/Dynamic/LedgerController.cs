using DynamicModules.Application.Dynamic.LedgerService;
using DynamicModules.Application.Dynamic.EventService.CatchUp;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace DynamicModules.WebAPI.Controllers.v3.Dynamic;

/// <summary>分錄設定的設計器端點（設計 §11.2）。沖銷的執行期端點在 Records 之下。</summary>
[ApiController]
[Route("api/v3/dynamic")]
public class LedgerController(IMediator mediator) : ControllerBase
{
    [HttpGet("modules/{key}/ledger")]
    public async Task<IActionResult> Get(string key) =>
        (await mediator.Send(new GetLedgerRequest(key))).ToActionResult(this);

    [HttpPut("modules/{key}/ledger")]
    public async Task<IActionResult> Save(string key, LedgerInput body) =>
        (await mediator.Send(new SaveLedgerRequest(key, body))).ToActionResult(this);

    /// <summary>分錄的業務政策（s2g4 C-06）：排除條件開關與佔用守衛等級。</summary>
    [HttpPut("modules/{key}/ledger/policies")]
    public async Task<IActionResult> SavePolicies(string key, LedgerPoliciesInput body) =>
        (await mediator.Send(new SaveLedgerPoliciesRequest(key, body))).ToActionResult(this);

    /// <summary>可用量報表（s2g4 D-48）：first 只看單一第一維度（例：單一主檔記錄）。</summary>
    [HttpGet("allocations/{key}/availability")]
    public async Task<IActionResult> Availability(string key, [FromQuery] long? first)
    {
        // 篩選 where[<欄位 Id>]=<值>（審查 S2）：自己解析，字典綁定會把 first 也當成鍵
        var where = new Dictionary<long, string>();
        foreach (var (name, value) in Request.Query)
            if (name.StartsWith("where[", StringComparison.Ordinal) && name.EndsWith(']')
                && long.TryParse(name.AsSpan(6, name.Length - 7), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var fieldId))
                where[fieldId] = value.ToString();
        return (await mediator.Send(new Application.Dynamic.AllocationService.GetAvailabilityRequest(key, first, where))).ToActionResult(this);
    }

    /// <summary>單點可用量：dims 依餘額維度順序、逗號分隔，空白＝不限。</summary>
    [HttpGet("allocations/{key}/available")]
    public async Task<IActionResult> Available(string key, [FromQuery] string? dims) =>
        (await mediator.Send(new Application.Dynamic.AllocationService.GetAvailableRequest(key,
            (dims ?? "").Split(',').Select(d => long.TryParse(d, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : (long?)null).ToList())))
        .ToActionResult(this);

    /// <summary>依序建議（s2g5 C-06）：dims 是餘額維度扣掉最後一個（逗號分隔），qty 是要分配的量。</summary>
    [HttpGet("balances/{key}/suggest")]
    /// 省略或空白的 dims 是空集合（單維度餘額，審查 R16）；非空時每一項都要是 Id，格式錯的項目照舊變成 null 由 handler 拒絕。
    public async Task<IActionResult> Suggest(string key, [FromQuery] string? dims, [FromQuery] decimal qty) =>
        (await mediator.Send(new Application.Dynamic.AllocationService.GetSuggestionRequest(key,
            string.IsNullOrWhiteSpace(dims) ? []
                : dims.Split(',').Select(d => long.TryParse(d, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : (long?)null).ToList(),
            qty)))
        .ToActionResult(this);

    /// <summary>明細模組的可用量提示描述（s2g4 D-47）。</summary>
    [HttpGet("modules/{key}/availability-hints")]
    public async Task<IActionResult> AvailabilityHints(string key) =>
        (await mediator.Send(new Application.Dynamic.AllocationService.GetAvailabilityHintsRequest(key))).ToActionResult(this);

    [HttpDelete("modules/{key}/ledger")]
    public async Task<IActionResult> Delete(string key) =>
        (await mediator.Send(new DeleteLedgerRequest(key))).ToActionResult(this);

    [HttpPost("records/{id:long}/reverse")]
    public async Task<IActionResult> Reverse(long id, ReverseBody? body) =>
        (await mediator.Send(new ReverseRecordRequest(id, body?.Values))).ToActionResult(this);

    /// <summary>補連動（s2e §4.14）：對這筆來源記錄執行一次整合事件的建立效果。</summary>
    [HttpPost("records/{id:long}/catch-up")]
    public async Task<IActionResult> CatchUp(long id, CatchUpBody body) =>
        (await mediator.Send(new CatchUpRecordRequest(id, body.Event))).ToActionResult(this);

    /// <summary>手動動作（s2g4 C-09）：對這筆記錄執行一個觸發是 action 的自動動作；警告確認走 X-Acknowledge 標頭。</summary>
    [HttpPost("records/{id:long}/actions/{eventKey}")]
    public async Task<IActionResult> RunAction(long id, string eventKey) =>
        (await mediator.Send(new Application.Dynamic.EventService.Manual.RunRecordActionRequest(id, eventKey))).ToActionResult(this);

    [HttpGet("records/{id:long}/ledger")]
    public async Task<IActionResult> RecordLedger(long id) =>
        (await mediator.Send(new GetRecordLedgerRequest(id))).ToActionResult(this);
}

public record ReverseBody(Dictionary<string, System.Text.Json.JsonElement?>? Values);

public record CatchUpBody(string Event);
