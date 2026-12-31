using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Audit;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Application.Dynamic.ConversionService.Commands.SaveConversion;
using DynamicModules.Domain.Entities.Dynamic;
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
public class DeleteConversionHandler(IConversionRepository conversions, IAppRepository apps, IUnitOfWork uow)
    : IRequestHandler<DeleteConversionRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(DeleteConversionRequest request, CancellationToken ct)
    {
        var conversion = await conversions.GetByKeyAsync(request.Key, ct);
        if (conversion is null) return ServiceResult.NotFound(MessageRef.Of(MessageText.ConversionNotFound));
        // 帶扣量履約欄位的轉換：宣告它的積木包還開著時，設計器刪除等於清除 fulfills，照 s2e §4.5 D-F3 擋；
        // 擁有者已關閉或沒有擁有者時照常可刪（#240，2026-12-04 使用者裁決；#179 關閉庫存後刪掉再自建同代號）
        if (conversion.Definition.Lines?.FulfillsFieldId is not null && await OwnerOpenAsync(conversion, ct))
            return CreateConversionHandler.FulfillsLocked();
        conversions.Remove(conversion);
        await uow.CommitAsync(ct);
        return ServiceResult.Success();
    }

    /// <summary>
    /// 擁有者：整合登記的轉換（ConversionIds 含它的 id、代號仍在 Conversions，同 AppDeleteInspector 的認定）看整合所屬積木包；
    /// 沒有登記的（積木包自己的 conversions，開啟時不另外登記）看目標表頭模組所屬的積木包。
    /// 「開著」是積木包狀態 Open，不看整合狀態：整合 Suspended／Held／Disabled 時登記仍在、恢復後照用，客戶也還在用這個積木包。
    /// 登記 JSON 損壞讀不出來時不認那一列，退回看目標模組。
    /// </summary>
    private async Task<bool> OwnerOpenAsync(Conversion conversion, CancellationToken ct)
    {
        var registered = (await apps.ListIntegrationsAsync(ct)).Where(r => IntegrationRegistry.Items(r) is { } items
                && items.ConversionIds.Any(x => x.Value == conversion.Id && x.Key == conversion.Key && items.Conversions.Contains(x.Key)))
            .Select(r => r.AppId).ToHashSet();
        if (registered.Count > 0)
            return (await apps.ListAsync(ct)).Any(a => registered.Contains(a.Id) && a.Status == AppStatus.Open);
        return await apps.FindByModuleIdAsync(conversion.TargetModuleId, ct) is { Status: AppStatus.Open };
    }
}
