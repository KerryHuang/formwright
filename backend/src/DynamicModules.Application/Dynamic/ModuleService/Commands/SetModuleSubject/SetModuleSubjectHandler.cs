using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Audit;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.ModuleService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using MediatR;

namespace DynamicModules.Application.Dynamic.ModuleService.Commands.SetModuleSubject;

public class SetModuleSubjectHandler(
    IModuleRepository modules, IRecordRepository records, Domain.FieldTypes.FieldTypeRegistry registry, IUnitOfWork uow, ICurrentUser user,
    IBusinessTime time, RequestLocale locale, AuditContext audit)
    : IRequestHandler<SetModuleSubjectRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(SetModuleSubjectRequest request, CancellationToken ct)
    {
        var module = await modules.GetByKeyAsync(request.Key, includeChildren: true, ct);
        if (module is null) return ServiceResult.NotFound(MessageRef.Of(MessageText.ModuleNotFound));
        audit.Target(module.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), module.NameI18n.Resolve(locale.SystemDefault));
        if (module.SubjectPersonFieldId == request.PersonFieldId && module.SubjectDepartmentFieldId == request.DepartmentFieldId)
        {
            audit.Skip();
            return ServiceResult.Success(module.ToDetail());
        }
        if (ModuleSubjectRules.IsDetail(module) && (request.PersonFieldId is not null || request.DepartmentFieldId is not null))
            return ServiceResult.Invalid("personFieldId", MessageRef.Of(MessageText.SubjectDetailModule), ModuleSubjectRules.InvalidFieldCode);

        var all = await modules.ListWithFieldsAsync(ct);
        Module? ByKey(string key) => all.FirstOrDefault(m => m.Key == key);
        if (request.PersonFieldId is { } person && !ModuleSubjectRules.PersonOk(module, person, ByKey))
            return Invalid("personFieldId", module, person);
        if (request.DepartmentFieldId is { } dept && !ModuleSubjectRules.DepartmentOk(module, dept))
            return Invalid("departmentFieldId", module, dept);

        // 別的模組的主體人員經參照指到本模組（只准一層）：本模組的主體人員要仍是使用者欄位，否則那些模組的範圍會落空
        var personIsUser = request.PersonFieldId is { } p
            && ModuleSubjectRules.FieldsOf(module).Any(f => f.Id == p && f.Type == FieldType.User);
        if (!personIsUser)
            foreach (var other in all.Where(m => m.Id != module.Id && m.SubjectPersonFieldId is not null))
                if (ModuleSubjectRules.FieldsOf(other).FirstOrDefault(f => f.Id == other.SubjectPersonFieldId) is
                    { Type: FieldType.Reference, Config.RefTarget: { Kind: ReferenceTarget.ModuleKind } target } via && target.Key == module.Key)
                    return Invalid("personFieldId", other, via.Id);

        audit.Describe(
            new { person = Label(module, module.SubjectPersonFieldId), department = Label(module, module.SubjectDepartmentFieldId) },
            new { person = Label(module, request.PersonFieldId), department = Label(module, request.DepartmentFieldId) });
        module.SubjectPersonFieldId = request.PersonFieldId;
        module.SubjectDepartmentFieldId = request.DepartmentFieldId;
        // 範圍述詞查索引；使用者欄位在 hr1b 前只有可篩選、可排序時才建索引，既有記錄補回（參照欄位本來就有）
        if (ModuleSubjectRules.FieldsOf(module).FirstOrDefault(f => f.Id == request.PersonFieldId) is { Type: FieldType.User } userField)
            await RecordService.RecordIndexBackfill.RebuildAsync(records, module, userField, registry, ct);
        module.TouchVersion(user.UserId, time.Now);
        await uow.CommitAsync(ct);
        return ServiceResult.Success(module.ToDetail());
    }

    private static ServiceResult Invalid(string key, Module module, long fieldId) =>
        ServiceResult.Invalid(key, MessageRef.Of(MessageText.SubjectInvalidField,
            ModuleSubjectRules.FieldsOf(module).FirstOrDefault(f => f.Id == fieldId)?.LabelI18n ?? (object)$"#{fieldId}"), ModuleSubjectRules.InvalidFieldCode);

    private string? Label(Module module, long? fieldId) =>
        fieldId is { } id ? ModuleSubjectRules.FieldsOf(module).FirstOrDefault(f => f.Id == id)?.LabelI18n.Resolve(locale.SystemDefault) ?? $"#{id}" : null;
}
