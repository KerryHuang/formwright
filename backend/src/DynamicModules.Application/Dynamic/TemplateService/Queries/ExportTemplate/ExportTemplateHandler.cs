using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Queries;
using DynamicModules.Application.Dynamic.ExportService.Queries.ExportRecords;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.TemplateService.Queries.ExportTemplate;

public class ExportTemplateHandler(
    IModuleRepository modules, TemplateExporter exporter, RequestLocale requestLocale, IMessageCatalog messages)
    : IRequestHandler<ExportTemplateRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(ExportTemplateRequest request, CancellationToken ct)
    {
        var module = await modules.GetByKeyAsync(request.Key, includeChildren: true, ct);
        if (module is null) return ServiceResult.NotFound(MessageRef.Of(MessageText.ModuleNotFound));
        var (package, errors) = await exporter.ExportAsync(module, ct);
        if (errors.Count > 0) return ServiceResult.ConflictWith(errors[0], new { errors });
        // 缺繁中的名稱補值，匯出的檔案才匯得回去（#190，同積木包匯出 #128）
        var filled = AppExportNameFill.ApplyTemplate(package, requestLocale.Current, messages);
        if (filled.Errors.Count > 0) return ServiceResult.ConflictWith(filled.Errors[0], new { errors = filled.Errors });
        List<string> others = package.Warnings ?? [];
        List<string> warnings = [.. others];
        if (filled.Fills.Count > 0)
            warnings.Add(messages.Get(requestLocale.Current, MessageText.ExportTemplateNameFilled,
                string.Join(messages.Get(requestLocale.Current, MessageText.ListSeparator), filled.Fills.SelectMany(g => g.Names).Distinct())));
        var file = filled.Package with { Warnings = warnings.Count > 0 ? warnings : null };
        return ServiceResult.Success(new ExportTemplateResult(
            new ExportFile($"{module.Key}.template.json", "application/json", JsonSerializer.SerializeToUtf8Bytes(file, TemplateJson.Options)),
            new AppExportWarnings(warnings, filled.Fills, others)));
    }
}
