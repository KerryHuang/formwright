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
public class MatchDisclosure(IPermissionRepository permissions, IProgramRepository programs, RollupSourceMasks sources, ICurrentUser user,
    ApprovalHiddenFields hiddenFields, IModuleRepository modules, IRecordRepository records)
{
    /// <summary>
    /// 看得到這筆記錄時回它的有效權限（含隱藏欄位）與範圍判斷那一次查詢讀到的記錄；看不到回 null。
    /// 呼叫端手上那筆（例：以系統身分比對到的）只用來定位，揭露的值要取自回傳的記錄（#539）。
    /// </summary>
    public async Task<(EffectivePermissions View, Record Seen)?> SeenAsync(Module module, Record record, CancellationToken ct) =>
        record.DeleteFlag || await ModuleViewAsync(module, ct) is not { } view
            || await records.ReadInScopeAsync(view, module, record, ct) is not { } seen ? null : (view, seen);

    /// <summary>
    /// 模組層級的讀取：模組可讀、不是明細、program 啟用、有讀取權時回有效權限（記錄範圍由呼叫端用 <see cref="RecordScopeCheck"/> 判斷）；
    /// 否則 null。給要對很多筆記錄判斷的路徑快取用（檢查試跑，fix2 N2）。
    /// </summary>
    public async Task<EffectivePermissions?> ModuleViewAsync(Module module, CancellationToken ct)
    {
        if (!module.IsReadable() || ModuleRelations.IsDetail(module)) return null;
        if (await programs.GetAsync(module.ProgramCode, ct) is not { Active: true }) return null;
        var inputs = await permissions.LoadInputsAsync(user.UserId, module, ct);
        if (inputs is null) return null;
        var (ok, mask) = await sources.LoadAsync(module, inputs, user.UserId, ct);
        if (!ok) return null;
        var effective = PermissionResolver.Resolve(module, inputs, null, mask, PermissionAction.Read);
        return effective.Can(PermissionAction.Read) ? effective : null;
    }

    /// <summary>
    /// 原操作者看不到的欄位：一般模組用自己的欄位例外，明細照表頭＋明細的規則（同 AuthorizeDetailAsync，<see cref="ApprovalHiddenFields.ForDetailUserAsync"/>）。
    /// 讀不到權限輸入、找不到表頭、或表頭本身也是明細（子表）時回 null，呼叫端當成全部看不到（fail closed）。
    /// </summary>
    public async Task<IReadOnlySet<long>?> HiddenFieldsAsync(Module module, CancellationToken ct)
    {
        if (!ModuleRelations.IsDetail(module)) return await hiddenFields.ForUserAsync(module, user.UserId, ct);
        if (ModuleRelations.ParentKeyOf(module) is not { } parentKey) return null;
        if (await modules.GetByKeyAsync(parentKey, includeChildren: true, ct) is not { } parent || ModuleRelations.IsDetail(parent)) return null;
        return await hiddenFields.ForDetailUserAsync(parent, module, user.UserId, ct);
    }

    /// <summary>記錄的標題：看得到這筆、且組成標題的欄位都看得到才回標題；否則 null。</summary>
    public async Task<string?> TitleAsync(Module module, Record record, CancellationToken ct) =>
        await SeenAsync(module, record, ct) is { } s && !module.TitleFieldIds().Any(s.View.HiddenFieldIds.Contains) ? s.Seen.Title : null;
}
