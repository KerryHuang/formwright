using DynamicModules.Application.Dynamic.References;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using static DynamicModules.Application.Dynamic.TemplateService.TemplateGraph;

namespace DynamicModules.Application.Dynamic.TemplateService;

// 記錄主體（資料範圍依據，套件格式 31，HRM 設計 §8.2）：欄位要在本模組、型別對。
// 經參照時目標模組的主體人員要是使用者欄位（只准一層）：目標可能在別的套件，安裝時由 ModuleSubjectRules 對實際模組再判一次。
public static partial class TemplateValidator
{
    private static void ValidateSubject(TemplateModule m, Dictionary<string, TemplateField> fields, bool isDetail, List<string> errors)
    {
        if (m.Subject is not { } s) return;
        var mc = m.Code;
        if (isDetail) { errors.Add($"{mc}: 明細模組不能設定 subject（範圍跟著表頭）"); return; }
        if (s.Person is { } person)
        {
            if (!fields.TryGetValue(person, out var f)) errors.Add($"{mc}: subject.person 欄位 {person} 不存在");
            else if (f.Active == false) errors.Add($"{mc}: subject.person 欄位 {person} 不能是停用的欄位");
            else if (!(f.Type == FieldType.User || (f.Type == FieldType.Reference && ModuleTargetOf(f) is { } t && t.Key != m.Key && !IsDetailReference(f))))
                errors.Add($"{mc}: subject.person 欄位 {person} 必須是使用者欄位，或參照到其他模組的參照欄位");
        }
        if (s.Department is { } department)
        {
            if (!fields.TryGetValue(department, out var f)) errors.Add($"{mc}: subject.department 欄位 {department} 不存在");
            else if (f.Active == false) errors.Add($"{mc}: subject.department 欄位 {department} 不能是停用的欄位");
            else if (!(f.Type == FieldType.Reference && ConfigObject(f.Config, "refTarget") is { } t
                         && ConfigString(t, "kind") == ReferenceTarget.EntityKind && ConfigString(t, "key") == DepartmentReferenceProvider.Key))
                errors.Add($"{mc}: subject.department 欄位 {department} 必須是部門參照欄位");
        }
    }
}
