using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.FieldService.Queries.GetAnnotationEligibility;

/// <summary>資格判定只在後端（鐵則 2 單一來源）：與存檔後的守衛同一份 <see cref="AnnotationEligibility"/>。欄位不屬於這個模組回 404。</summary>
public class GetAnnotationEligibilityHandler(
    IModuleRepository modules, AnnotationEligibility eligibility, IMessageCatalog messages, RequestLocale locale)
    : IRequestHandler<GetAnnotationEligibilityRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(GetAnnotationEligibilityRequest request, CancellationToken ct)
    {
        var module = await modules.GetByKeyAsync(request.ModuleKey, includeChildren: true, ct);
        if (module is null) return ServiceResult.NotFound(MessageRef.Of(MessageText.ModuleNotFound));
        var field = request.FieldId is { } id ? module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == id) : null;
        if (request.FieldId is not null && field is null) return ServiceResult.NotFound(MessageRef.Of(MessageText.FieldNotFound));
        var reason = await eligibility.ReasonForAsync(module, field?.Id, field?.Type ?? request.Type, ct);
        return ServiceResult.Success(new AnnotationEligibilityResponse(reason is null, reason?.Resolve(messages, locale.Current)));
    }
}
