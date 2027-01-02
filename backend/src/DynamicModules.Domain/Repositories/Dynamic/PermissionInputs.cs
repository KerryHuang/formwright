using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Domain.Repositories.Dynamic;

/// <summary>
/// PermissionResolver 的輸入，一次讀齊。OptionScopes 含該模組所有選項的範圍列（不限群組）。
/// ActionScopes 是使用者所屬群組在這個模組的逐動作範圍（只有共用主檔模組有）；FieldGrants 是使用者所屬群組對限定可見欄位的可見列。
/// Org：組織快照，只有範圍用到本部門系列時才載入（沒載入時本部門系列當「本人」，fail closed）；SubjectVia：模組主體人員經參照時目標模組的主體欄位，
/// 讀不到時經參照的主體條件一律不成立（fail closed）。
/// AiMasked：請求來自 MCP 通道，「不提供給 AI」的欄位當隱藏欄位（mcp1a 計畫判斷 10；由 Application 的通道裝飾器設定，repository 一律 false）。
/// Newer：呼叫端手上的模組定義（同一個 scope 追蹤中的實體）比資料庫舊時，資料庫現在的定義（#638）；解析權限一律經 <see cref="Latest"/>。
/// </summary>
public sealed record PermissionInputs(
    AppUser User, IReadOnlyList<long> GroupIds,
    IReadOnlyList<GroupProgramPrivilege> GroupPrivileges, UserProgramPrivilege? UserPrivilege,
    IReadOnlyList<ModuleDataScope> Scopes, IReadOnlyList<FieldPermission> FieldPermissions,
    IReadOnlyList<FieldOptionScope> OptionScopes, IReadOnlySet<string> GroupMateUserIds,
    IReadOnlyList<ModuleActionScope>? ActionScopes = null, IReadOnlyList<FieldGrant>? FieldGrants = null, bool AiMasked = false,
    Organization.OrgSnapshot? Org = null, SubjectVia? SubjectVia = null, IReadOnlyList<Module>? Newer = null)
{
    /// <summary>判斷權限要用的定義：載入輸入時資料庫有更新的版次就是那一份，否則是 <paramref name="module"/>。</summary>
    public Module Latest(Module module) => Newer?.FirstOrDefault(m => m.Id == module.Id) ?? module;
}

/// <summary>主體人員經參照時（HRM 設計 §8.2）：目標模組、目標的主體人員欄位（使用者欄位）、目標的主體部門欄位（沒有則 null）。</summary>
public sealed record SubjectVia(long TargetModuleId, long TargetPersonFieldId, long? TargetDepartmentFieldId);
