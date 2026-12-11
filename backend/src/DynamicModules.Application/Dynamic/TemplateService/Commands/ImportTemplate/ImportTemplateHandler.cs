using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Audit;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.TemplateService.Queries.GetTemplates;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using MediatR;

namespace DynamicModules.Application.Dynamic.TemplateService.Commands.ImportTemplate;

public class ImportTemplateHandler(
    TemplateCatalog catalog, IModuleTemplateRepository templates, IUnitOfWork uow, ICurrentUser user, IBusinessTime time, AuditContext audit, DynamicModules.Application.Common.RequestLocale requestLocale)
    : IRequestHandler<ImportTemplateRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(ImportTemplateRequest request, CancellationToken ct)
    {
        var (package, _) = TemplateJson.Parse(request.Json);
        if (package is null)
            return ServiceResult.Invalid(new Dictionary<string, string[]> { ["template"] = ["範本不是有效的 JSON"] });

        // 明細追溯（D-17）只能由應用程式套件或整合宣告：範本格式不收（不放進 TemplateValidator，套件經 AppPackageAdapter 也跑它）。
        // 前段有錯就不往下查：null 項目只報一筆就提早結束，列舉模組與區塊會碰到 null
        var invalid = TemplateValidator.Validate(package);
        if (invalid.Count > 0)
            return ServiceResult.Invalid(new Dictionary<string, string[]> { ["template"] = invalid.ToArray() });
        var lineTraces = package.Modules.SelectMany(m => m.Blocks.SelectMany(b => b.Fields)
            .Where(f => ReferenceRelations.IsTrace(TemplateGraph.RelationOf(f.Config)))   // 表頭追溯（s3c K-04）同樣只能由套件宣告
            .Select(f => TemplateMessages.LineTraceNotSupported($"{m.Code}.{f.Code}.config.relation"))).ToArray();
        if (lineTraces.Length > 0)
            return ServiceResult.Invalid(new Dictionary<string, MessageRef[]> { ["template"] = lineTraces });

        if (catalog.BuiltIns.Any(p => p.Key == package.Key) || await templates.GetByKeyAsync(package.Key, ct) is not null)
            return ServiceResult.Conflict("範本代碼已存在");
        // 驗證過才補稽核目標：缺名稱的本文要回 400，不能在這裡遇到 null
        audit.Target(package.Key, package.Name.Resolve(requestLocale.SystemDefault));

        var entity = new ModuleTemplate { Key = package.Key, Json = request.Json };
        entity.StampCreated(user.UserId, time.Now);
        templates.Add(entity);
        await uow.CommitAsync(ct);

        return ServiceResult.Created(GetTemplatesHandler.Summarize(package, TemplateSource.Imported));
    }
}
