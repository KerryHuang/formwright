using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.WorkflowService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using static DynamicModules.Application.Dynamic.TemplateService.TemplateGraph;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 13（pb1 轉換核心）：狀態的 cancelled（取消類狀態）。舊格式帶了整份拒絕（TD-01）；
// 取消類要唯讀、不能是起始狀態，規則與設計器存檔共用 WorkflowSaveValidator.CancelledRuleErrors（D-04）。
// 參照的 config.relation = lineTrace（明細追溯，D-17）：只限參照欄位、必須唯讀、目標是本套件的明細模組；貢獻欄位不能用。之後同版的新鍵也加在這裡。
public static partial class AppPackageValidator
{
    private const int CancelledFormatVersion = 13;

    private static void Format13Structure(AppPackageData p, List<string> errors, Dictionary<string, MessageRef> refs)
    {
        foreach (var m in p.Modules.Where(m => m is not null))
            foreach (var f in FieldsOf(m).Where(f => ConfigString(f.Config, "relation") == LineTraceRelation))
            {
                var at = $"{m.Code}.{f.Code}.config";
                if (p.FormatVersion < CancelledFormatVersion)
                    errors.Add($"{at}.relation: formatVersion {CancelledFormatVersion} 才支援 lineTrace");
                else if (f.Type != FieldType.Reference) errors.Add($"{at}.relation: 只有參照欄位可以設為 lineTrace");
                else if (!(f.Config.TryGetProperty("readOnly", out var ro) && ro.ValueKind == System.Text.Json.JsonValueKind.True))
                    errors.Add($"{at}.readOnly: lineTrace 欄位必須唯讀");
            }
        for (var i = 0; i < p.Contributions.Count; i++)
            foreach (var f in p.Contributions[i]?.Fields.Where(f => f is not null && ConfigString(f.Config, "relation") == LineTraceRelation) ?? [])
                errors.Add($"contributions[{i}].fields[{f.Code}].config.relation: 貢獻欄位不能設為 lineTrace");
        foreach (var w in p.Workflows.Where(w => w is not null))
        {
            var wat = $"workflows[{w.Module}]";
            var states = w.States.Where(s => s is not null).ToList();
            if (p.FormatVersion < CancelledFormatVersion)
            {
                foreach (var s in states.Where(s => s.Cancelled is not null))
                    errors.Add($"{wat}.states[{s.Option}].cancelled: formatVersion {CancelledFormatVersion} 才支援 cancelled");
                continue;
            }
            foreach (var (_, key) in WorkflowSaveValidator.CancelledRuleErrors(states.Select(s => (s.ReadOnly, s.Cancelled == true, s.Option == w.Initial))))
                Keyed(errors, refs, key);
        }
    }

    private const string LineTraceRelation = "lineTrace";

    /// <summary>lineTrace 的目標必須是本套件裡的明細模組（跨應用程式的明細追溯只能由整合欄位宣告，D-16）。</summary>
    private static void Format13References(AppPackageData p, List<string> errors)
    {
        var modules = p.Modules.Where(m => m is not null).ToDictionary(m => m.Code, m => m);
        foreach (var m in modules.Values)
            foreach (var f in FieldsOf(m).Where(f => f.Type == FieldType.Reference && ConfigString(f.Config, "relation") == LineTraceRelation))
            {
                var target = ConfigObject(f.Config, "refTarget");
                var ok = target is { } t && ConfigString(t, "kind") == ReferenceTarget.ModuleKind && ConfigString(t, "app") is null
                         && modules.TryGetValue(ConfigString(t, "key") ?? "", out var tm) && FieldsOf(tm).Any(IsDetailReference);
                if (!ok) errors.Add($"{m.Code}.{f.Code}.config.refTarget: lineTrace 的目標必須是本套件的明細模組");
            }
    }
}
