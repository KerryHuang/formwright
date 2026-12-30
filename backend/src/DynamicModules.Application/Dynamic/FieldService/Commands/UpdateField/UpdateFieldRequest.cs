using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Audit;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.Application.Common.Security;
using MediatR;

namespace DynamicModules.Application.Dynamic.FieldService.Commands.UpdateField;

/// <param name="Designer">從設計器畫面來的（控制器帶 true）：共用主檔上屬於貢獻者的欄位要合乎貢獻欄位的規則（共用主檔 §5.4、§15.2）；內部重播不帶。</param>
/// <param name="ExcludeFromAi">「不提供給 AI」：null＝不改（舊前端；套件、範本的欄位沒標 true 時）；和現值不同時要權限設定（mcp1a 計畫判斷 4）。
/// 套件、範本只會送 true（只加不減，名稱多語設計 §8.1）。</param>
/// <param name="SkipLookupCycleCheck">只給升級內部路徑（逐欄套用中間狀態可能有暫時的查表循環，改在全部套完後驗最終設定一次，#502）；控制器與 MCP 不帶。</param>
/// <param name="PackageFormulaUpgrade">只給積木包升級套用欄位項目時帶：履約加總引用的公式欄位可以改公式（型別、位數、結果型別不變），改完整批重算（ac2r 設計 §18）；控制器與 MCP 不帶。</param>
public record UpdateFieldRequest(long FieldId, FieldType Type, I18nText Label, FieldConfig Config, long BlockId, bool Designer = false,
    bool? ExcludeFromAi = null, bool SkipLookupCycleCheck = false, bool PackageFormulaUpgrade = false) : IRequest<ServiceResult>, ITransactionalRequest, IDesignerRequest, IMasterDesignRequest, IAuditedRequest
{
    public AuditAction Audit => AuditAction.For("field.update", AuditTargets.Field, FieldId);
    public IReadOnlyList<MasterDesignTarget> MasterTargets => [new(FieldId: FieldId)];
    public PermissionAction RequiredDesignerAction => PermissionAction.Edit;
}
