using System.Text.Json;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using static DynamicModules.Application.Dynamic.TemplateService.TemplateGraph;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 28（hr1a，HRM 設計 §7.2、§18.1）：欄位 config.fromUser（帶入使用者的部門）；27 以下帶了整份拒絕。
public static partial class AppPackageValidator
{
    public const int FromUserFormatVersion = 28;

    private static readonly HashSet<string> FromUserKeys = new(StringComparer.Ordinal) { "field", "mode" };

    /// <summary>形狀：{ field: 同模組欄位代號, mode: follow|snapshot }，不收其他鍵；本欄必須是參照核心部門的參照欄位。</summary>
    private static void FromUserShape(string at, TemplateField f, JsonElement value, List<string> errors)
    {
        if (value.ValueKind != JsonValueKind.Object) { errors.Add($"{at}: config.fromUser 要寫 {{ field, mode }}"); return; }
        foreach (var inner in value.EnumerateObject().Where(x => !FromUserKeys.Contains(x.Name)))
            errors.Add($"{at}: config.fromUser 不認得 \"{inner.Name}\"");
        if (ConfigString(value, "field") is null) errors.Add($"{at}: config.fromUser.field 要寫同模組的使用者欄位代號");
        if (ConfigString(value, "mode") is not { } mode || !FromUserConfig.Modes.Contains(mode))
            errors.Add($"{at}: config.fromUser.mode 只能是 follow 或 snapshot");
        if (f.Type != FieldType.Reference || ConfigObject(f.Config, "refTarget") is not { } rt
            || ConfigString(rt, "kind") != ReferenceTarget.EntityKind || ConfigString(rt, "key") != Dynamic.References.DepartmentReferenceProvider.Key)
            errors.Add($"{at}: config.fromUser 只能設在參照核心部門（entity department）的欄位");
        if (ConfigString(f.Config, "relation") is { } relation && relation != "lookup")
            errors.Add($"{at}: config.fromUser 不能用在明細或追溯參照");
    }

    /// <summary>引用：依據是同模組的使用者欄位；明細模組不支援（hr1a 實作時決定）。</summary>
    private static void FromUserReferences(AppPackageData p, List<string> errors)
    {
        if (p.FormatVersion < FromUserFormatVersion) return;
        foreach (var m in p.Modules.Where(m => m is not null))
        {
            var fields = m.Blocks.Where(b => b is not null).SelectMany(b => b.Fields).Where(f => f is not null).ToList();
            var isDetail = fields.Any(f => ConfigString(f.Config, "relation") == "detail");
            foreach (var f in fields)
            {
                if (ConfigObject(f.Config, "fromUser") is not { } from || ConfigString(from, "field") is not { } basis) continue;
                if (isDetail) errors.Add($"{m.Code}.{f.Code}.fromUser: 明細模組不支援帶入部門");
                if (fields.FirstOrDefault(x => x.Code == basis) is not { Type: FieldType.User })
                    errors.Add($"{m.Code}.{f.Code}.fromUser: {basis} 必須是同模組的使用者欄位");
            }
        }
    }
}
