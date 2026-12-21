using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Domain.Entities.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.FieldService.Queries.GetAnnotationEligibility;

/// <summary>設計器問「這個欄位能不能勾入帳後仍可補」（fl1 D-11）：既有欄位帶 <see cref="FieldId"/>；新增中的欄位只帶型別。</summary>
public record GetAnnotationEligibilityRequest(string ModuleKey, long? FieldId, FieldType Type) : IRequest<ServiceResult>, IDesignerRequest
{
    public PermissionAction RequiredDesignerAction => PermissionAction.Read;
}

/// <summary>可以勾時 <see cref="Reason"/> 是 null；不行時是依請求語系的原因（同存檔時的 400 訊息）。</summary>
public record AnnotationEligibilityResponse(bool Eligible, string? Reason);
