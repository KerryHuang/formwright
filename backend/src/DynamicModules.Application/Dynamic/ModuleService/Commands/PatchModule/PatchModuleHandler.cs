using DynamicModules.Application.Common;
using MediatR;

namespace DynamicModules.Application.Dynamic.ModuleService.Commands.PatchModule;

public class PatchModuleHandler(ModuleSettingsApplier applier) : IRequestHandler<PatchModuleRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(PatchModuleRequest request, CancellationToken ct)
    {
        var (change, errors) = ModulePatchParser.Parse(request.Patch);
        return change is null
            ? ServiceResult.Invalid(errors)
            : await applier.ApplyAsync(request.Key, change, ModuleSettingsKeys.Patch, ct);
    }
}
