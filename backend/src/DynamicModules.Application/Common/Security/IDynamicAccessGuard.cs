using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Common.Security;

/// <summary>通過時 Permissions 有值；否則 Denied 是 Forbidden。</summary>
public sealed record AccessResult(EffectivePermissions? Permissions, ServiceResult? Denied);

public interface IDynamicAccessGuard
{
    /// <summary>
    /// 先查 DynamicProgram（不存在或未啟用 → Forbidden），再看目前使用者對該模組是否有 <paramref name="action"/>。
    /// <paramref name="module"/> 必須已載入 Blocks／Fields（有效權限要依幣別欄位判定 Pricing）。
    /// </summary>
    Task<AccessResult> AuthorizeAsync(Module module, PermissionAction action, CancellationToken ct);

    /// <summary>
    /// 明細模組的存取：動作軸、資料範圍、Pricing 取自 <paramref name="parent"/> 的 ProgramCode 與資料範圍，
    /// 欄位隱藏／唯讀與選項範圍取自 <paramref name="child"/> 自己的設定；表頭的 Program 必須啟用，明細自己的授權忽略。
    /// <paramref name="child"/> 必須已載入 Blocks／Fields。
    /// </summary>
    Task<AccessResult> AuthorizeDetailAsync(Module parent, Module child, PermissionAction action, CancellationToken ct);

    /// <summary>
    /// 讀取與列印匯出兩個動作一次判斷（vg1 U4）：判準與分開呼叫 <see cref="AuthorizeAsync"/>（<paramref name="parent"/> 有值時
    /// <see cref="AuthorizeDetailAsync"/>）相同，只是權限輸入只載入一次。沒有該動作的那一份是 null；要不要取交集由呼叫端決定。
    /// </summary>
    Task<(EffectivePermissions? Read, EffectivePermissions? Export)> AuthorizeReadAndExportAsync(Module? parent, Module module, CancellationToken ct);

    /// <summary>
    /// 狀態的可修改群組（gr1 設計 §4.1、§5.1）：<paramref name="header"/> 是表頭模組（明細由呼叫端換成表頭）、<paramref name="record"/> 是它的記錄。
    /// 狀態沒設群組清單時不查、直接 true；系統身分、系統管理員 true；否則逐個「使用者在裡面、在清單裡、有修改權」的群組展開該群組自己的範圍，
    /// 記錄落在任一個範圍內才 true。讀不到權限輸入回 false（fail closed）。只判斷可修改群組這一道，修改權與範圍由呼叫端照舊先判斷。
    /// </summary>
    Task<bool> StateEditAllowedAsync(Module header, Record record, CancellationToken ct);

    /// <summary>目前使用者在設計器（DYN00000）擁有的有效動作；使用者不存在或已停用（含停用的系統管理員）回空集合，有權限設定時含讀取。</summary>
    Task<IReadOnlySet<PermissionAction>> DesignerActionsAsync(CancellationToken ct);

    /// <summary>目前使用者有沒有「權限設定」（SYS00001 的 CanEdit）：不存在、已停用 → false；啟用的系統管理員 → true（權限軸設計 T5）。</summary>
    Task<bool> IsPermissionAdminAsync(CancellationToken ct);

    /// <summary>目前使用者有沒有「組織管理」（SYS00002 的 CanEdit，HRM 設計 §7.3）：不存在、已停用 → false；啟用的系統管理員 → true。</summary>
    Task<bool> IsOrganizationAdminAsync(CancellationToken ct);
}
