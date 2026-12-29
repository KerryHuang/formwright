using DynamicModules.Domain.Authorization;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.Modules;
using MediatR;

namespace DynamicModules.Application.Dynamic.RecordService.Queries.GetRecordByHost;

public class GetRecordByHostHandler(IModuleRepository modules, IRecordRepository records, IDynamicAccessGuard guard,
    ReferenceResolver resolver, ScaleFromResolver scales)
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
        if (await records.GetByHostAsync(module.Id, request.HostKey, ct) is not { } located
            || await records.ReadInScopeAsync(p, located, ct) is not { } record)
            return ServiceResult.NotFound(RecordMapper.RecordNotFound);
        var refs = await resolver.ResolveAsync(module, p, [record], ct);
        return ServiceResult.Success(await scales.WithAmountScalesAsync(module, record,
            record.ToResponse(module.Key, p, module, refs.GetValueOrDefault(record.Id)), null, ct));
    }
}
