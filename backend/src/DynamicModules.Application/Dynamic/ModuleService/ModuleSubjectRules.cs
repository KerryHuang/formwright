using DynamicModules.Application.Dynamic.References;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.ModuleService;

/// <summary>
/// 記錄主體（資料範圍依據）的欄位規則（HRM 設計 §8.2、§8.4，H-08）。資料完整性守衛，寫死：
/// <list type="bullet">
/// <item>人員：本模組啟用中的使用者欄位；或啟用中的參照欄位，目標模組本身的主體人員是使用者欄位（只准一層，T-04）。</item>
/// <item>部門：本模組啟用中的部門參照欄位。</item>
/// <item>明細模組的範圍跟著表頭，不能另設。</item>
/// </list>
/// 設計器指令、套件安裝與升級共用，不各寫一份。
/// </summary>
public static class ModuleSubjectRules
{
    public const string InvalidFieldCode = "dynamic.subject.invalidField";
    public const string FieldInUseCode = "dynamic.subject.fieldInUse";

    public static IEnumerable<Field> FieldsOf(Module m) => m.Blocks.SelectMany(b => b.Fields);

    /// <summary>主體人員欄位是否成立；<paramref name="moduleByKey"/> 找參照目標模組（要含欄位）。</summary>
    public static bool PersonOk(Module module, long fieldId, Func<string, Module?> moduleByKey)
    {
        if (FieldsOf(module).FirstOrDefault(f => f.Id == fieldId) is not { Status: FieldStatus.Active } field) return false;
        if (field.Type == FieldType.User) return true;
        if (field is not { Type: FieldType.Reference, Config.RefTarget: { Kind: ReferenceTarget.ModuleKind, Key: { } targetKey } }
            || field.Config.Relation is ReferenceRelation.Detail or ReferenceRelation.LineTrace
            || targetKey == module.Key)
            return false;
        return moduleByKey(targetKey) is { } target && TargetPersonIsUser(target);
    }

    /// <summary>目標模組的主體人員是啟用中的使用者欄位（經參照時只准一層）。</summary>
    public static bool TargetPersonIsUser(Module target) =>
        target.SubjectPersonFieldId is { } id
        && FieldsOf(target).FirstOrDefault(f => f.Id == id) is { Type: FieldType.User, Status: FieldStatus.Active };

    public static bool DepartmentOk(Module module, long fieldId) =>
        FieldsOf(module).FirstOrDefault(f => f.Id == fieldId) is
        {
            Status: FieldStatus.Active, Type: FieldType.Reference,
            Config.RefTarget: { Kind: ReferenceTarget.EntityKind, Key: DepartmentReferenceProvider.Key },
        };

    public static bool IsDetail(Module m) => ModuleRelations.IsDetail(m);

    /// <summary>被任何模組的主體引用的欄位 → 引用它的模組（刪除、停用守衛用）。</summary>
    public static Module? UsedBy(IEnumerable<Module> all, long fieldId) =>
        all.FirstOrDefault(m => m.SubjectPersonFieldId == fieldId || m.SubjectDepartmentFieldId == fieldId);
}
