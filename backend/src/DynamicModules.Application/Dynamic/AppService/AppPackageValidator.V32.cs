using System.Text.Json;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using static DynamicModules.Application.Dynamic.TemplateService.TemplateGraph;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 32（s3c3，s3c 設計 §11.1）：頂層 traceTotals 與 relation headerTrace（K-04）、自動轉移不寫 lines（表頭條件，K-05，見 V16）、
// linePick 的 multiple／match／defaults（K-07）、defaultChain 一層的 when（K-08）、轉換明細的 anyOf 與條件的 onEmpty（K-11）。
// 31 以下帶了新鍵或新寫法整份拒絕（AppJson.Format32KeysInOlderFormat）。
public static partial class AppPackageValidator
{
    public const int CoreTwoFormatVersion = 32;

    /// <summary>
    /// 表頭追溯欄位（K-04）：參照欄位、目標是本積木包的非明細模組；格式 34 以下不收 linePick、derive（值由一般參照的挑選寫入），
    /// 格式 35 起可以手選（K-07 的表頭模式，候選是目標記錄本身，見 LinePickSelector）；
    /// 貢獻欄位不能用（整合欄位的 relation 只收 lineTrace，見 IntegrationLineTrace）。
    /// </summary>
    private static void HeaderTraceReferences(AppPackageData p, List<string> errors)
    {
        var modules = p.Modules.Where(m => m is not null).GroupBy(m => m.Code).ToDictionary(g => g.Key, g => g.First());
        foreach (var m in modules.Values)
            foreach (var f in FieldsOf(m).Where(f => RelationOf(f.Config) == ReferenceRelation.HeaderTrace))
            {
                var at = $"{m.Code}.{f.Code}.config";
                if (p.FormatVersion < CoreTwoFormatVersion) { errors.Add($"{at}.relation: formatVersion {CoreTwoFormatVersion} 才支援 headerTrace"); continue; }
                if (f.Type != FieldType.Reference) { errors.Add($"{at}.relation: 只有參照欄位可以設為 headerTrace"); continue; }
                if (p.FormatVersion < HeaderPickFormatVersion)
                    foreach (var key in new[] { "linePick", "derive" }.Where(k => f.Config.TryGetProperty(k, out _)))
                        errors.Add($"{at}.{key}: formatVersion {HeaderPickFormatVersion} 起 headerTrace 欄位才能設定 {key}");
                var target = ConfigObject(f.Config, "refTarget");
                var ok = target is { } t && ConfigString(t, "kind") == ReferenceTarget.ModuleKind && ConfigString(t, "app") is null
                         && modules.TryGetValue(ConfigString(t, "key") ?? "", out var tm) && !FieldsOf(tm).Any(IsDetailReference);
                if (!ok) errors.Add($"{at}.refTarget: headerTrace 的目標必須是本積木包的非明細模組");
            }
        for (var i = 0; i < p.Contributions.Count; i++)
            foreach (var f in p.Contributions[i]?.Fields.Where(f => f is not null && RelationOf(f.Config) == ReferenceRelation.HeaderTrace) ?? [])
                errors.Add($"contributions[{i}].fields[{f.Code}].config.relation: 貢獻欄位不能設為 headerTrace");
    }

    /// <summary>
    /// 頂層 traceTotals（K-04）：同整合的 traceTotals，但 target（&lt;模組&gt;.&lt;欄位&gt;，宣告了 traceTotal）與 module 都在本積木包；
    /// trace 是 module 上指向 target 所在模組的 lineTrace 或 headerTrace；sum 是 module 的數字欄位、不能是履約欄位；
    /// states 是狀態判斷所在模組（module 是明細時為它的表頭）的狀態代號；(target, module, trace) 唯一。
    /// 這一版不收 where（沒有用例，YAGNI；寫了就拒絕，不靜默忽略）。另外：accepts 空白的履約欄位至少要有一條頂層來源。
    /// </summary>
    private static void PackageTraceTotals(AppPackageData p, Dictionary<string, TemplateField> fields, List<string> errors,
        Dictionary<string, Common.MessageRef> refs)
    {
        var list = p.TraceTotals ?? [];
        if (list.Count > 0 && p.FormatVersion < CoreTwoFormatVersion) { errors.Add($"traceTotals: formatVersion {CoreTwoFormatVersion} 才支援頂層 traceTotals"); return; }
        var modules = p.Modules.Where(m => m is not null).GroupBy(m => m.Code).ToDictionary(g => g.Key, g => g.First());
        var workflowOf = p.Workflows.Where(w => w?.Module is not null).GroupBy(w => w.Module).ToDictionary(g => g.Key, g => g.First());
        var seen = new HashSet<string>();
        for (var i = 0; i < list.Count; i++)
        {
            var t = list[i];
            var at = $"traceTotals[{i}]";
            if (t is null) { errors.Add($"{at}: 不能是 null"); continue; }
            if (t.Where is not null) errors.Add($"{at}.where: 頂層 traceTotals 不收 where");
            var targetModule = SplitQualified(t.Target)?.Module;
            if (t.Target is null || targetModule is null || !fields.TryGetValue(t.Target, out var target) || ConfigObject(target.Config, "traceTotal") is null)
            {
                errors.Add($"{at}.target: 要寫本積木包宣告了 traceTotal 的欄位 <模組>.<欄位>");
                targetModule = null;
            }
            // 格式 42 起唯一鍵加上 sum（ac2r §5.9：同一條追溯上的兩個數字欄位要能加在同一個履約欄位上）
            else if (!seen.Add(p.FormatVersion >= PickFilterFormatVersion ? $"{t.Target}|{t.Module}|{t.Trace}|{t.Sum}" : $"{t.Target}|{t.Module}|{t.Trace}"))
                errors.Add($"{at}: 重複宣告 {t.Target} 的來源 {t.Module}（{t.Trace}）");
            if (!modules.TryGetValue(t.Module ?? "", out var module)) { errors.Add($"{at}.module: {t.Module} 不在積木包內"); continue; }
            var trace = SplitQualified(t.Trace) is { } tq && tq.Module == t.Module && fields.TryGetValue(t.Trace!, out var tf) ? tf : null;
            var traceTarget = trace is null ? null : ConfigObject(trace.Config, "refTarget");
            if (trace is null || trace.Type != FieldType.Reference || !ReferenceRelations.IsTrace(RelationOf(trace.Config))
                || traceTarget is null || ConfigString(traceTarget.Value, "app") is not null
                || targetModule is not null && ConfigString(traceTarget.Value, "key") != targetModule)
                errors.Add($"{at}.trace: 要是 {t.Module} 上指向 {targetModule ?? "target 所在模組"} 的 lineTrace 或 headerTrace 欄位");
            if (SplitQualified(t.Sum) is not { } sq || sq.Module != t.Module || !fields.TryGetValue(t.Sum!, out var sum) || !IsNumericField(sum))
                errors.Add($"{at}.sum: 要是 {t.Module} 的數字欄位");
            else if (ConfigObject(sum.Config, "traceTotal") is not null)
                Keyed(errors, refs, Common.MessageText.TraceTotalSumIsFulfillment, at, t.Sum!);
            if (t.States is null) continue;
            var stateModule = StateModuleOf(p, t.Module) ?? t.Module!;
            var options = workflowOf.TryGetValue(stateModule, out var wf) ? wf.States.Where(x => x is not null).Select(x => x.Option).ToHashSet() : [];
            if (t.States.Count == 0 || t.States.Any(x => !options.Contains(x)))
                errors.Add($"{at}.states: 要是 {stateModule} 狀態流程的狀態代號");
        }
        // accepts 空白（格式 32 起可省略）的履約欄位：沒有任何頂層來源就是永遠沒有來源，多半是寫錯
        var targeted = list.Where(t => t?.Target is not null).Select(t => t!.Target).ToHashSet(StringComparer.Ordinal);
        foreach (var m in modules.Values)
            foreach (var f in FieldsOf(m))
                if (ConfigObject(f.Config, "traceTotal") is { } tt
                    && !(tt.TryGetProperty("accepts", out var acc) && acc.ValueKind == JsonValueKind.Array && acc.GetArrayLength() > 0)
                    && !targeted.Contains(Qualify(m.Code, f.Code)))
                    errors.Add($"{m.Code}.{f.Code}.traceTotal: accepts 空白時，要有頂層 traceTotals 以它為 target");
    }

    /// <summary>套件欄位 linePick 的 s3c K-07 鍵（integration 欄位不收）；欄位層級（存在、型別）在安裝時由建欄規則再驗。</summary>
    private static readonly HashSet<string> CoreTwoLinePickKeys = new(StringComparer.Ordinal) { "multiple", "match", "defaults" };

    private static void CoreTwoLinePickShape(string at, JsonElement pick, List<string> errors)
    {
        if (pick.TryGetProperty("multiple", out var multiple) && multiple.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            errors.Add($"{at}: config.linePick.multiple 要是布林值");
        void Pairs(string key, string left, string right)
        {
            if (!pick.TryGetProperty(key, out var list)) return;
            if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0
                || list.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.Object || x.EnumerateObject().Any(p => p.Name != left && p.Name != right)
                    || ConfigString(x, left) is not { } l || !l.Contains('.') || ConfigString(x, right) is not { } r || !r.Contains('.')))
                errors.Add($"{at}: config.linePick.{key} 要是非空陣列，每項只有 {left} 與 {right}（限定欄位名 <模組>.<欄位>）");
        }
        Pairs("match", "field", "eq");
        Pairs("defaults", "from", "to");
    }

    /// <summary>帶值鏈一層的 when（s3c K-08）：field 是本模組欄位代號或 $parent.表頭欄位代號；eq（布林）與 in（選項代號）二擇一。型別由建欄規則驗。</summary>
    private static void DefaultChainWhenShape(string at, JsonElement link, List<string> errors)
    {
        if (!link.TryGetProperty("when", out var when)) return;
        var hasEq = when.ValueKind == JsonValueKind.Object && when.TryGetProperty("eq", out var eq) && eq.ValueKind is JsonValueKind.True or JsonValueKind.False;
        var hasIn = when.ValueKind == JsonValueKind.Object && when.TryGetProperty("in", out var list) && list.ValueKind == JsonValueKind.Array
            && list.GetArrayLength() > 0 && list.EnumerateArray().All(x => x.ValueKind == JsonValueKind.String);
        if (when.ValueKind != JsonValueKind.Object || ConfigString(when, "field") is not { Length: > 0 } || hasEq == hasIn
            || when.EnumerateObject().Any(x => x.Name is not ("field" or "eq" or "in")))
            errors.Add($"{at}: config.defaultChain[].when 要寫 field，並以 eq（布林）或 in（選項代號陣列）二擇一");
    }
}
