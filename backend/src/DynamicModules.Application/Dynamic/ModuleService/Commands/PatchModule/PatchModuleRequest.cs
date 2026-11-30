using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Audit;
using DynamicModules.Application.Common.Security;
using MediatR;

namespace DynamicModules.Application.Dynamic.ModuleService.Commands.PatchModule;

/// <summary>模組設定部分更新（#162）：沒送的鍵不改，送 null 代表清除。權限、交易、稽核與整份覆蓋的 UpdateModuleRequest 相同。</summary>
/// <param name="Patch">原始 JSON，由 <see cref="ModulePatchParser"/> 解析。</param>
public record PatchModuleRequest(string Key, JsonElement Patch)
    : IRequest<ServiceResult>, ITransactionalRequest, IDesignerRequest, IMasterDesignRequest, IAuditedRequest
{
    public AuditAction Audit => AuditAction.For("module.update", AuditTargets.Module, Key);
    public IReadOnlyList<MasterDesignTarget> MasterTargets => [new(ModuleKey: Key)];
    public PermissionAction RequiredDesignerAction => PermissionAction.Edit;
}
