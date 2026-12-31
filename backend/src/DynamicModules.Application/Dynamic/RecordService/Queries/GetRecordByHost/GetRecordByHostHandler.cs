using DynamicModules.Domain.Authorization;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.Modules;
using MediatR;

namespace DynamicModules.Application.Dynamic.RecordService.Queries.GetRecordByHost;

public class GetRecordByHostHandler(IModuleRepository modules, IRecordGate gate, IDynamicAccessGuard guard, RecordComposer composer)
    : IRequestHandler<GetRecordByHostRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(GetRecordByHostRequest request, CancellationToken ct)
    {
        var module = await modules.GetByKeyAsync(request.ModuleKey, includeChildren: true, ct);
        if (!module.IsReadable() || ModuleRelations.IsDetail(module))
            return ServiceResult.NotFound(RecordMapper.ModuleNotFound);
        var access = await guard.AuthorizeAsync(module, PermissionAction.Read, ct);
        if (access.Permissions is not { } p) return access.Denied!;
        // 範圍外與不存在同一個回應，不洩漏記錄存在；值只採範圍判斷那一次查詢讀到的（#539）
        var view = gate.With(module, p);
        if (await view.ByHostAsync(request.HostKey, ct) is not { } record) return ServiceResult.NotFound(RecordMapper.RecordNotFound);
        return ServiceResult.Success((await composer.ComposeAsync(view, [record], ct))[0]);
    }
}
