using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Application.Dynamic.WorkflowService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using static DynamicModules.Application.Dynamic.TemplateService.TemplateGraph;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 13（pb1 轉換核心）：狀態的 cancelled（取消類狀態）。舊格式帶了整份拒絕（TD-01）；
// 取消類要唯讀、不能是起始狀態，規則與設計器存檔共用 WorkflowSaveValidator.CancelledRuleErrors（D-04）。
// 參照的 config.relation = lineTrace（明細追溯，D-17）：只限參照欄位、必須唯讀、目標是本套件的明細模組；貢獻欄位不能用。
// 轉換的 lines.where（明細條件，D-09）。之後同版的新鍵也加在這裡。
public static partial class AppPackageValidator
{
    private const int CancelledFormatVersion = 13;

    /// <summary>明細追溯欄位不收的設定：預設值、帶入表頭欄位、帶值、目標狀態守衛、上層過濾（審查 S3）。</summary>
    private static readonly string[] LineTraceForbiddenKeys = ["defaultValue", "parentDefaultField", "fill", "refGuard", "parentFilter"];

    private static void Format13Structure(AppPackageData p, List<string> errors, Dictionary<string, MessageRef> refs)
    {
        foreach (var m in p.Modules.Where(m => m is not null))
            foreach (var f in FieldsOf(m).Where(f => RelationOf(f.Config) == ReferenceRelation.LineTrace))
            {
                var at = $"{m.Code}.{f.Code}.config";
                if (p.FormatVersion < CancelledFormatVersion)
                    errors.Add($"{at}.relation: formatVersion {CancelledFormatVersion} 才支援 lineTrace");
                else if (f.Type != FieldType.Reference) errors.Add($"{at}.relation: 只有參照欄位可以設為 lineTrace");
                else if (!(f.Config.TryGetProperty("readOnly", out var ro) && ro.ValueKind == System.Text.Json.JsonValueKind.True))
                    errors.Add($"{at}.readOnly: lineTrace 欄位必須唯讀");
                // 值只能由轉換寫入（D-17）：會寫值或限制取值的設定一律不收
                foreach (var key in LineTraceForbiddenKeys.Where(k => f.Config.ValueKind == System.Text.Json.JsonValueKind.Object && f.Config.TryGetProperty(k, out _)))
                    errors.Add($"{at}.{key}: lineTrace 欄位不能設定 {key}");
            }
        for (var i = 0; i < p.Conversions.Count; i++)
            if (p.FormatVersion < CancelledFormatVersion && p.Conversions[i]?.Lines?.Where is not null)
                errors.Add($"conversions[{i}].lines.where: formatVersion {CancelledFormatVersion} 才支援 lines.where");
        for (var i = 0; i < p.Contributions.Count; i++)
            foreach (var f in p.Contributions[i]?.Fields.Where(f => f is not null && RelationOf(f.Config) == ReferenceRelation.LineTrace) ?? [])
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

    /// <summary>lineTrace 的目標必須是本套件裡的明細模組（跨應用程式的明細追溯只能由整合欄位宣告，D-16）。</summary>
    private static void Format13References(AppPackageData p, Dictionary<string, TemplateField> fields, MasterScope scope, List<string> errors)
    {
        Format13WhereReferences(p, fields, scope, errors);
        var modules = p.Modules.Where(m => m is not null).ToDictionary(m => m.Code, m => m);
        foreach (var m in modules.Values)
            foreach (var f in FieldsOf(m).Where(f => f.Type == FieldType.Reference && RelationOf(f.Config) == ReferenceRelation.LineTrace))
            {
                var target = ConfigObject(f.Config, "refTarget");
                var ok = target is { } t && ConfigString(t, "kind") == ReferenceTarget.ModuleKind && ConfigString(t, "app") is null
                         && modules.TryGetValue(ConfigString(t, "key") ?? "", out var tm) && FieldsOf(tm).Any(IsDetailReference);
                if (!ok) errors.Add($"{m.Code}.{f.Code}.config.refTarget: lineTrace 的目標必須是本套件的明細模組");
            }
    }

    /// <summary>
    /// 明細條件 <c>lines.where</c>（D-09）：via 是來源明細的一般參照欄位、指向本套件或 requires.masters 主檔的模組；
    /// field 是來源明細（沒有 via）或 via 目標模組（主檔用主檔符號）的下拉欄位；in 至少一個、不重複，都是 field 的選項代號。
    /// 與設計器存檔（<see cref="ConversionService.ConversionValidator"/>）同一套規則；主檔不在目錄時只檢查前綴，開啟時由設計器指令再驗。
    /// </summary>
    private static void Format13WhereReferences(AppPackageData p, Dictionary<string, TemplateField> fields, MasterScope scope, List<string> errors)
    {
        TemplateField? Local(string? name, string module) =>
            name is not null && fields.TryGetValue(name, out var f) && SplitQualified(name)?.Module == module ? f : null;
        for (var i = 0; i < p.Conversions.Count; i++)
        {
            if (p.Conversions[i]?.Lines is not { Where: { } where, SourceModule: { } sourceModule }) continue;
            var at = $"conversions[{i}].lines.where";
            var owner = sourceModule;
            if (where.Via is not null)
            {
                var via = Local(where.Via, sourceModule);
                var target = via is { Type: FieldType.Reference } && !IsDetailReference(via)
                             && RelationOf(via.Config) is null or ReferenceRelation.Lookup
                             && ConfigObject(via.Config, "refTarget") is { } rt && ConfigString(rt, "kind") == ReferenceTarget.ModuleKind
                    ? (App: ConfigString(rt, "app"), Key: ConfigString(rt, "key"))
                    : default;
                if (target.Key is null || (target.App is not null && !scope.Declares(target.App)))
                {
                    errors.Add($"{at}.via: {where.Via} 必須是來源明細模組 {sourceModule} 的一般參照欄位，指向本套件或 requires.masters 主檔的模組");
                    continue;
                }
                owner = target.App is null ? target.Key : $"{target.App}/{target.Key}";
            }
            TemplateField? def;
            if (!owner.Contains('/'))
            {
                def = Local(where.Field, owner);
                if (def is null)
                {
                    errors.Add($"{at}.field: {where.Field} 必須是模組 {owner} 的欄位");
                    continue;
                }
            }
            else
            {
                if (MasterScope.Parse(where.Field) is not { Tail: not null } s || $"{s.App}/{s.Module}" != owner)
                {
                    errors.Add($"{at}.field: {where.Field} 必須是主檔模組 {owner} 的欄位（主檔符號）");
                    continue;
                }
                (def, var why) = scope.Field(where.Field!);
                if (why is not null)
                {
                    errors.Add($"{at}.field: {why}");
                    continue;
                }
            }
            if (def is not null && def.Type != FieldType.Enum) errors.Add($"{at}.field: 明細條件只能用下拉欄位，{where.Field} 不是");
            if (where.In.Count == 0 || where.In.Distinct().Count() != where.In.Count) errors.Add($"{at}.in: 至少要有一個選項代號，且不能重複");
            else if (def is not null)
                foreach (var code in where.In.Where(c => def.Options.All(o => o.Code != c)))
                    errors.Add($"{at}.in: {code} 不是 {where.Field} 的選項代號");
        }
    }
}
