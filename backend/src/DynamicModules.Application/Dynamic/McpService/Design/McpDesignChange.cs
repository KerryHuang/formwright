using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using MediatR;

namespace DynamicModules.Application.Dynamic.McpService.Design;

/// <summary>
/// AI 設計器寫入的冪等外殼（mcp3 設計 §7.1、T-01）：設計器請求都是稽核請求、不是冪等請求，<c>McpWriteAuditBehavior</c> 接不了它們，
/// 所以每次寫入工具呼叫送一個外殼。外殼是 <see cref="IIdempotentRequest"/>（因此也是交易型請求），<b>不是</b>稽核請求、設計器請求：
/// <c>McpWriteAuditBehavior</c> 照舊接手、寫 <c>mcp.&lt;工具&gt;</c> 一列並與設計變更同交易，冪等照 <c>IdempotencyBehavior</c>（MCP 通道雜湊加後綴）；
/// 巢狀送出的設計器請求照常過設計器、共用主檔、權限設定、驗證的 behavior，各寫一列子稽核。任一失敗外殼就回該失敗、整筆回滾。
/// 只在 MCP 通道使用，畫面通道送出直接回 Forbidden（程式錯誤防線）。
/// </summary>
/// <param name="Tool">工具名稱（<c>McpToolCatalog</c> 的 snake_case 名稱），決定交給哪個命令。</param>
/// <param name="Arguments">工具參數原樣（已拆掉確認碼）；命令照 <see cref="McpDesignArgs"/> 解析。</param>
public sealed record McpDesignChangeRequest(string Tool, JsonElement Arguments) : IRequest<ServiceResult>, IIdempotentRequest
{
    /// <summary>
    /// 工具在執行前的檢查已經拒絕（整份定義沒有試算，#275）：不執行命令、直接回這個結果，不再查一次權限。
    /// 冪等回放與確認碼在外層 behavior 先處理，順序不變。不進請求雜湊：同一份參數重送要能回放。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public ServiceResult? Refused { get; init; }
}

/// <summary>一個設計寫入工具的命令（mcp3 設計 §7.1）：做 MCP 專屬的收緊（§7.3、§7.4）後，以 <c>ISender</c> 送既有設計器請求。</summary>
public interface IMcpDesignCommand
{
    string Tool { get; }
    Task<ServiceResult> ExecuteAsync(JsonElement arguments, CancellationToken ct);
}

public sealed class McpDesignChangeHandler(IRequestChannel channel, IEnumerable<IMcpDesignCommand> commands, McpPolicies policies, McpUsage usage)
    : IRequestHandler<McpDesignChangeRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(McpDesignChangeRequest request, CancellationToken ct)
    {
        if (channel.Channel != RequestChannel.Mcp) return ServiceResult.Forbidden();
        if (request.Refused is { } refused) return refused;
        // 不認得的工具：只有程式錯誤會走到這裡，fail closed
        var command = commands.FirstOrDefault(c => string.Equals(c.Tool, request.Tool, StringComparison.Ordinal));
        if (command is null) return ServiceResult.Forbidden();
        if (await LoopAsync(request, ct) is { } loop) return loop;
        return await command.ExecuteAsync(request.Arguments, ct);
    }

    /// <summary>
    /// 寫入迴圈在交易寫入鎖內重查（codex 審查 R5）：執行器的預檢在交易外，兩個並行呼叫可能都查到「還差一次」而一起越過門檻；
    /// 這裡在鎖內再數一次，已達門檻就不寫。冪等回放在 <c>IdempotencyBehavior</c> 就回了，不會走到這裡，所以不計次也不被擋。
    /// </summary>
    private async Task<ServiceResult?> LoopAsync(McpDesignChangeRequest request, CancellationToken ct)
    {
        if (channel.TokenId is not { } tokenId || Domain.Mcp.McpToolCatalog.Find(request.Tool) is not { } tool
            || Writes.McpWriteTargets.LoopTarget(tool, request.Arguments) is not { } target) return null;
        var (triggers, minutes) = await policies.ReadLoopAsync(ct);
        var count = await usage.CountLoopWritesAsync(tokenId, tool.LoopTargetKind, target, minutes, ct);
        return count < triggers ? null : McpDesignResults.WriteLoop(count, minutes);
    }
}

/// <summary>
/// 權限探測（mcp3b）：在讀取現況、比對版本、算影響之前，先讓既有的 <c>DesignerAccessBehavior</c>（設計器動作軸）與
/// <c>MasterDesignerBehavior</c>（共用主檔要系統管理員）照同一份規則判斷，沒權限的人拿不到版本不符、影響筆數這類資訊。
/// 不是交易、不是稽核請求，handler 什麼都不做；真正的寫入仍由巢狀的設計器請求再判斷一次。
/// </summary>
public sealed record McpDesignAccessProbe(PermissionAction RequiredDesignerAction, IReadOnlyList<MasterDesignTarget> MasterTargets)
    : IRequest<ServiceResult>, IDesignerRequest, IMasterDesignRequest;

public sealed class McpDesignAccessProbeHandler : IRequestHandler<McpDesignAccessProbe, ServiceResult>
{
    public Task<ServiceResult> Handle(McpDesignAccessProbe request, CancellationToken ct) => Task.FromResult(ServiceResult.Success());
}

/// <summary>外殼與命令回的失敗結果（機器碼給工具對照成 MCP 錯誤）。</summary>
public static class McpDesignResults
{
    /// <summary>衝突的機器碼：影響既有資料（§7.3 (3)）；參數 <c>kind</c>、<c>count</c>。</summary>
    public const string AffectsExistingData = "affectsExistingData";

    /// <summary>版本不符（§7.4）：機器碼沿用 <c>stale</c>，訊息是設計專用的一句。</summary>
    public static ServiceResult Stale() => ServiceResult.Conflict(McpMessages.DesignStale, "stale");

    public static ServiceResult Affects(FieldService.DesignImpact impact) =>
        ServiceResult.Conflict(McpMessages.AffectsExistingData(impact.Kind, impact.Count), AffectsExistingData, impact);

    /// <summary>交易內重查到寫入迴圈（R5）：機器碼 <c>write_loop</c>，參數帶次數與時間窗，工具據此組 §11 的訊息。</summary>
    public static ServiceResult WriteLoop(int count, int minutes) =>
        ServiceResult.Conflict(McpMessages.DesignWriteLoop(count, minutes), Tools.McpErrorCodes.WriteLoop, new LoopHit(count, minutes));

    public sealed record LoopHit(int Count, int Minutes);

    /// <summary>衝突的機器碼：刪除被擋（mcp3d，§7.7、§11）；<c>Data</c> 是刪除前檢查，工具據此把擋下項目放進 <c>fields.blockers</c>。</summary>
    public const string DeleteBlockedCode = "deleteBlocked";

    /// <summary>刪除被擋（§7.7）：訊息照 <see cref="DeleteService.DeleteMessages.Blocked"/>，不建確認碼、不刪。</summary>
    public static ServiceResult DeleteBlocked(DeleteService.Data.DeleteCheckResponse check) =>
        ServiceResult.ConflictWith(DeleteService.DeleteMessages.Blocked, check, DeleteBlockedCode);

    /// <summary>引用 AI 看不到的欄位（§7.3 (2)）：invalid，鍵指向該設定。</summary>
    public static ServiceResult Masked(string key) => ServiceResult.Invalid(key, McpMessages.AiMaskedReference);
}
