using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;

namespace DynamicModules.Application.Dynamic.ViewService;

/// <summary>
/// 誰讀得到一個模組的檢視（檢視清單 <c>GetViewsHandler</c> 與 MCP 刪除預演的擋下項目遮罩共用，mcp3d 審查 r2 M4；安全，寫死）：
/// 模組可讀（啟用或關閉）、不是明細模組、有這個模組的讀取權；個別檢視再要是共用的或自己的。
/// </summary>
public sealed class ViewReadAccess(IDynamicAccessGuard guard)
{
    /// <summary>模組的檢視能不能讀。不能讀時 <see cref="AccessResult.Permissions"/> 為 null：模組讀不到或是明細回 NotFound，沒有讀取權回守衛的拒絕。</summary>
    public async Task<AccessResult> ModuleAsync(Module module, CancellationToken ct) =>
        !module.IsReadable() || ModuleRelations.IsDetail(module)
            ? new AccessResult(null, ServiceResult.NotFound(RecordMapper.ModuleNotFound))
            : await guard.AuthorizeAsync(module, PermissionAction.Read, ct);

    /// <summary>個別檢視：共用的或自己的（和 <c>IListViewRepository.ListVisibleAsync</c> 的條件相同）。</summary>
    public static bool OwnedOrShared(ListView view, string userId) => view.OwnerUserId is null || view.OwnerUserId == userId;
}
