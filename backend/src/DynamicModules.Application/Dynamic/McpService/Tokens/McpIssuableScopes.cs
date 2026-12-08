using DynamicModules.Application.Common.Security;
using DynamicModules.Domain.Mcp;

namespace DynamicModules.Application.Dynamic.McpService.Tokens;

/// <summary>
/// 目前使用者能建立的權杖範圍（mcp3 設計 §6.2、T-07）：<c>me/mcp</c> 的勾選框與建立權杖的驗證共用這一份。
/// <c>design.read</c> 要政策 <c>mcp.designToolsEnabled</c> 為是（讀不到當成否），且使用者有任何設計器動作（<see cref="IDynamicAccessGuard.DesignerActionsAsync"/>
/// 非空；停用帳號是空集合）；<c>design.write</c> 另要設計器動作含新增、修改、刪除任一（mcp3b）。政策關閉時不查設計器權限。
/// </summary>
public sealed class McpIssuableScopes(McpPolicies policies, IDynamicAccessGuard guard)
{
    public async Task<IReadOnlyList<string>> ForCurrentUserAsync(CancellationToken ct)
    {
        if (!await policies.ReadDesignToolsEnabledAsync(ct)) return McpScopes.Issuable(designRead: false);
        var actions = await guard.DesignerActionsAsync(ct);
        return McpScopes.Issuable(designRead: actions.Count > 0, designWrite: CanWriteDesign(actions));
    }

    /// <summary>可以用 <c>design.write</c>：設計器動作含新增、修改、刪除任一（mcp3 設計 §14.3 I-07）。建權杖與每次設計寫入（R1）共用這一份。</summary>
    public static bool CanWriteDesign(IReadOnlySet<PermissionAction> actions) =>
        actions.Contains(PermissionAction.Add) || actions.Contains(PermissionAction.Edit) || actions.Contains(PermissionAction.Delete);
}
