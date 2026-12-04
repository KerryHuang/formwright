using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Audit;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.ConversionService.Commands.SaveConversion;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.ConversionService.Commands.DeleteConversion;

public record DeleteConversionRequest(string Key) : IRequest<ServiceResult>, ITransactionalRequest, IDesignerRequest, IMasterDesignRequest, IAuditedRequest
{
    public AuditAction Audit => AuditAction.For("conversion.delete", AuditTargets.Conversion, Key);
    public IReadOnlyList<MasterDesignTarget> MasterTargets => [new(ConversionKey: Key)];
    public PermissionAction RequiredDesignerAction => PermissionAction.Edit;
}

/// <summary>刪除定義不影響已轉出的單據：追溯欄位存在單據自己身上。</summary>
public class DeleteConversionHandler(IConversionRepository conversions, IUnitOfWork uow)
    : IRequestHandler<DeleteConversionRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(DeleteConversionRequest request, CancellationToken ct)
    {
        var conversion = await conversions.GetByKeyAsync(request.Key, ct);
        if (conversion is null) return ServiceResult.NotFound(MessageRef.Of(MessageText.ConversionNotFound));
        // 扣量履約欄位只能由積木包升級或移除應用程式拿掉；設計器刪除等於清除，照 s2e §4.5 D-F3 擋（#240）
        if (conversion.Definition.Lines?.FulfillsFieldId is not null) return CreateConversionHandler.FulfillsLocked();
        conversions.Remove(conversion);
        await uow.CommitAsync(ct);
        return ServiceResult.Success();
    }
}
