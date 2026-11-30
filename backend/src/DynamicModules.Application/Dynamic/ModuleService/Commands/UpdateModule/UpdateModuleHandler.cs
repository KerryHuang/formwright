using DynamicModules.Application.Common;
using MediatR;

namespace DynamicModules.Application.Dynamic.ModuleService.Commands.UpdateModule;

/// <summary>整份覆蓋：每個欄位都算有送（任務開關 null 代表不改）。守衛與套用見 <see cref="ModuleSettingsApplier"/>。</summary>
public class UpdateModuleHandler(ModuleSettingsApplier applier) : IRequestHandler<UpdateModuleRequest, ServiceResult>
{
    public Task<ServiceResult> Handle(UpdateModuleRequest request, CancellationToken ct) =>
        applier.ApplyAsync(request.Key, new ModuleSettingsChange(
            request.Name, request.Icon, request.Section, request.TitleFieldId, request.TitleTemplate,
            request.TasksEnabled is { } on ? on : default(Setting<bool>)), ModuleSettingsKeys.Put, ct);
}
