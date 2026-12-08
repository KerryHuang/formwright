using DynamicModules.Application.Common.Security;
using DynamicModules.Domain.Mcp;

namespace DynamicModules.Application.Dynamic.McpService.Tokens;

/// <summary>
/// 目前使用者能建立的權杖範圍（mcp3 設計 §6.2、T-07）：<c>me/mcp</c> 的勾選框與建立權杖的驗證共用這一份。
/// <c>design.read</c> 要政策 <c>mcp.designToolsEnabled</c> 為是（讀不到當成否），且使用者有任何設計器動作（<see cref="IDynamicAccessGuard.DesignerActionsAsync"/>
/// 非空；停用帳號是空集合）。政策關閉時不查設計器權限。
/// </summary>
public sealed class McpIssuableScopes(McpPolicies policies, IDynamicAccessGuard guard)
{
    public async Task<IReadOnlyList<string>> ForCurrentUserAsync(CancellationToken ct)
    {
        if (!await policies.ReadDesignToolsEnabledAsync(ct)) return McpScopes.Issuable(designRead: false);
        return McpScopes.Issuable(designRead: (await guard.DesignerActionsAsync(ct)).Count > 0);
    }
}
