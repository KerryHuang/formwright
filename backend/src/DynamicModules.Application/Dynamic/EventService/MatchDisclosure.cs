using System.Text.Json;
using DynamicModules.Application.Common.Security;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.EventService;

/// <summary>
/// 依鍵比對 reject 的對外揭露（s2g5 審查 R1、D-112）：比對本身以系統身分做，回給操作者的訊息只放他看得到的東西。
/// 判斷用「原操作者」（目前請求的使用者）自己的權限，不受事件的系統身分影響：目標模組可讀、program 啟用、有讀取權、記錄在讀取範圍內，
/// 才算看得到這筆；看得到時再依欄位可見性逐欄判斷。讀不到權限輸入一律當看不到（fail closed）。
/// </summary>
public class MatchDisclosure(IPermissionRepository permissions, IProgramRepository programs, RollupSourceMasks sources, ICurrentUser user)
{
    /// <summary>看得到這筆記錄時回它的有效權限（含隱藏欄位）；看不到回 null。</summary>
    public async Task<EffectivePermissions?> ViewAsync(Module module, Record record, CancellationToken ct)
    {
        if (!module.IsReadable() || ModuleRelations.IsDetail(module) || record.DeleteFlag) return null;
        if (await programs.GetAsync(module.ProgramCode, ct) is not { Active: true }) return null;
        var inputs = await permissions.LoadInputsAsync(user.UserId, module, ct);
        if (inputs is null) return null;
        var (ok, mask) = await sources.LoadAsync(module, inputs, user.UserId, ct);
        if (!ok) return null;
        var effective = PermissionResolver.Resolve(module, inputs, null, mask, PermissionAction.Read);
        return effective.Can(PermissionAction.Read) && effective.InScope(record.OwnerUserId) ? effective : null;
    }

    /// <summary>記錄的標題：看得到這筆、且組成標題的欄位都看得到才回標題；否則 null。</summary>
    public async Task<string?> TitleAsync(Module module, Record record, CancellationToken ct) =>
        await ViewAsync(module, record, ct) is { } view && !module.TitleFieldIds().Any(view.HiddenFieldIds.Contains) ? record.Title : null;
}
