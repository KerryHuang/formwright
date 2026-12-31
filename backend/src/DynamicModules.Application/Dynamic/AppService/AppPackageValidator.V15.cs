using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Application.Dynamic.WorkflowService;
using static DynamicModules.Application.Dynamic.TemplateService.TemplateGraph;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 15（s2e-a）：狀態的 locksDownstream（鎖定下游，§4.7）。14 以下帶了整份拒絕（fail closed）；
// 旗標的結構規則（規則 1）與設計器存檔共用 StateLockRules。規則 2（規則或檢查讓重開失效）依賴安裝後的欄位 Id，
// 由開啟時的狀態流程存檔（SaveWorkflowRequest → StateLockGuard）把關。之後同版的新鍵也加在這裡。
public static partial class AppPackageValidator
{
    private const int TraceFormatVersion = 15;

    private static readonly HashSet<string> LinePickKeys = new(StringComparer.Ordinal) { "headerGuard", "where", "pickerFields", "remainingOnly" };
    private static readonly HashSet<string> LinePickWhereKeys = new(StringComparer.Ordinal) { "via", "field", "in", "op", "value", "compareTo" };
    private static readonly HashSet<string> LinePickGuardKeys = new(StringComparer.Ordinal) { "field", "in" };

    /// <summary>
    /// 整合欄位的 linePick／derive（s2e §4.3）：格式 15 起、只在 relation = lineTrace；derive 要有 linePick。
    /// headerGuard.field 與 derive.from 是夥伴符號（&lt;積木包 id&gt;/&lt;模組&gt;.&lt;欄位&gt;），where 同轉換明細條件，
    /// derive.to 是本欄位所在模組的欄位（&lt;模組&gt;.&lt;欄位&gt;）。欄位層級（存在、型別、參照目標）在安裝時由建欄規則再驗。
    /// </summary>
    private static void IntegrationLinePick(string at, AppIntegrationField f, Dictionary<string, HashSet<string>> partners, List<string> errors, int formatVersion, Dictionary<string, Common.MessageRef> refs)
    {
        var pick = ConfigObject(f.Config, "linePick");
        var derive = default(JsonElement);
        var hasDerive = f.Config.ValueKind == JsonValueKind.Object && f.Config.TryGetProperty("derive", out derive);
        if (pick is null && !hasDerive) return;
        if (formatVersion < TraceFormatVersion) { errors.Add($"{at}.config: formatVersion {TraceFormatVersion} 才支援 linePick、derive"); return; }
        if (RelationOf(f.Config) != Domain.Entities.Dynamic.ReferenceRelation.LineTrace) { errors.Add($"{at}.config: linePick、derive 只能設在 lineTrace 欄位"); return; }
        // 格式 19 起唯讀追溯可只設 derive（只鎖不推得，s2g1 C-19）
        var lockOnly = pick is null && formatVersion >= UnitFormatVersion
            && f.Config.TryGetProperty("readOnly", out var ro) && ro.ValueKind == JsonValueKind.True;
        if (pick is null && !lockOnly) { errors.Add($"{at}.config.derive: 要有 linePick 才能設 derive"); return; }
        bool Partner(string? symbol) => SplitPartner(symbol) is { } s && partners.ContainsKey(s.App) && s.Remainder.Contains('.');
        if (pick is { } picked)
        {
            // 格式 34（s3c4）：整合欄位也收 K-07 的 multiple、match（field 是夥伴符號、eq 是本模組或表頭的欄位）、defaults（from 夥伴符號、to 本模組欄位）
            var coreTwo = formatVersion >= SelfAndPartnerDeriveFormatVersion;
            foreach (var inner in picked.EnumerateObject().Where(x => !LinePickKeys.Contains(x.Name) && !(coreTwo && CoreTwoLinePickKeys.Contains(x.Name))))
                errors.Add($"{at}.config.linePick: 不認得 \"{inner.Name}\"");
            if (coreTwo) CoreTwoLinePickShape(at, picked, errors);
            var (guard, where) = LinePickParts($"{at}.config.linePick", picked, errors, refs);
            if (guard is { } g && !Partner(ConfigString(g, "field")))
                errors.Add($"{at}.config.linePick.headerGuard.field: 要寫夥伴符號 <積木包 id>/<模組>.<欄位>");
            if (where is { } w && ConfigString(w, "field") is null && !NumericWhere(w))
                errors.Add($"{at}.config.linePick.where: 要有 field 與至少一個 in");
            if (picked.TryGetProperty("pickerFields", out var pf) && (pf.ValueKind != JsonValueKind.Array || pf.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String)))
                errors.Add($"{at}.config.linePick.pickerFields: 要是追溯列模組的欄位代號陣列");
        }
        if (!hasDerive) return;
        if (derive.ValueKind != JsonValueKind.Array) { errors.Add($"{at}.config.derive: 要是陣列"); return; }
        foreach (var map in derive.EnumerateArray())
        {
            if (map.ValueKind != JsonValueKind.Object || !Partner(ConfigString(map, "from")))
                errors.Add($"{at}.config.derive.from: 要寫夥伴符號 <積木包 id>/<模組>.<欄位>");
            else if (ConfigString(map, "to") is not { } to || !to.StartsWith(f.Module + ".", StringComparison.Ordinal))
                errors.Add($"{at}.config.derive.to: 要是 {f.Module} 的欄位（{f.Module}.<欄位>）");
        }
    }

    private static void Format15Structure(AppPackageData p, List<string> errors, Dictionary<string, MessageRef> refs)
    {
        foreach (var w in p.Workflows.Where(w => w is not null))
        {
            var wat = $"workflows[{w.Module}]";
            var states = w.States.Where(s => s is not null).ToList();
            if (p.FormatVersion < TraceFormatVersion)
            {
                foreach (var s in states.Where(s => s.LocksDownstream is not null))
                    errors.Add($"{wat}.states[{s.Option}].locksDownstream: formatVersion {TraceFormatVersion} 才支援 locksDownstream");
                continue;
            }
            if (!states.Any(s => s.LocksDownstream == true)) continue;
            var ids = states.Select((s, i) => (s.Option, Id: (long)i + 1)).GroupBy(x => x.Option).ToDictionary(g => g.Key, g => g.First().Id);
            var shapes = states.Select(s => new StateLockRules.StateShape(ids[s.Option], s.ReadOnly, s.Cancelled == true, s.LocksDownstream == true)).ToList();
            var pairs = w.Transitions.Where(t => t is not null && ids.ContainsKey(t.From) && ids.ContainsKey(t.To))
                .Select(t => (ids[t.From], ids[t.To])).ToList();
            if (StateLockRules.Invalid(shapes, pairs, deadlock: false).Count > 0) Keyed(errors, refs, MessageText.StateLockInvalid);
        }
    }

    private static readonly HashSet<string> TraceTotalKeys = new(StringComparer.Ordinal) { "manual", "max", "min", "accepts" };

    /// <summary>
    /// 欄位 config.traceTotal 的形狀（s2e §4.4）：manual 是 baseline／none；max、min 是 {{ field }}；accepts 至少一個 {{ app, integration }}。
    /// <paramref name="acceptsOptional"/>（格式 32 起的模組欄位，s3c K-04）：accepts 可省略或空陣列（只收同積木包的頂層 traceTotals），寫了仍要每項 {{ app, integration }}。
    /// </summary>
    private static void TraceTotalShape(string at, JsonElement v, List<string> errors, bool acceptsOptional = false)
    {
        if (v.ValueKind != JsonValueKind.Object) { errors.Add($"{at}: config.traceTotal 必須是物件"); return; }
        foreach (var inner in v.EnumerateObject().Where(x => !TraceTotalKeys.Contains(x.Name)))
            errors.Add($"{at}: config.traceTotal 不認得 \"{inner.Name}\"");
        if (ConfigString(v, "manual") is { } manual && manual is not ("baseline" or "none"))
            errors.Add($"{at}: config.traceTotal.manual 必須是 baseline 或 none");
        foreach (var bound in new[] { "max", "min" })
            if (v.TryGetProperty(bound, out var b) && (b.ValueKind != JsonValueKind.Object || ConfigString(b, "field") is null))
                errors.Add($"{at}: config.traceTotal.{bound} 要寫 {{ \"field\": <同模組欄位代號> }}");
        if (acceptsOptional && !v.TryGetProperty("accepts", out _)) return;
        if (!v.TryGetProperty("accepts", out var accepts) || accepts.ValueKind != JsonValueKind.Array || accepts.GetArrayLength() == 0 && !acceptsOptional
            || accepts.EnumerateArray().Any(a => a.ValueKind != JsonValueKind.Object || ConfigString(a, "app") is null || ConfigString(a, "integration") is null))
            errors.Add($"{at}: config.traceTotal.accepts 至少要有一個 {{ app, integration }}");
    }

    /// <summary>
    /// 履約欄位的引用（s2e §4.4）：只能在明細模組的唯讀小數欄位、不能在分錄模組；max、min 是同一模組的數字欄位。
    /// </summary>
    private static void TraceTotalReferences(AppPackageData p, Dictionary<string, TemplateField> fields, List<string> errors)
    {
        var ledgers = p.Ledgers.Where(l => l is not null).Select(l => l.Module).ToHashSet();
        foreach (var m in p.Modules)
            foreach (var f in m.Blocks.SelectMany(b => b.Fields))
            {
                if (ConfigObject(f.Config, "traceTotal") is not { } tt) continue;
                var at = $"{m.Code}.{f.Code}.traceTotal";
                var detail = m.Blocks.SelectMany(b => b.Fields).Any(x => RelationOf(x.Config) == Domain.Entities.Dynamic.ReferenceRelation.Detail);
                // 格式 32 起可以在表頭模組（s3c K-04：發票已收金額）
                if (!detail && p.FormatVersion < CoreTwoFormatVersion) errors.Add($"{at}: 履約欄位只能在明細模組");
                if (f.Type != Domain.Entities.Dynamic.FieldType.Decimal) errors.Add($"{at}: 履約欄位必須是小數欄位");
                if (!f.Config.TryGetProperty("readOnly", out var ro) || ro.ValueKind != JsonValueKind.True) errors.Add($"{at}: 履約欄位必須唯讀");
                if (ledgers.Contains(m.Code)) errors.Add($"{at}: 分錄模組不能有履約欄位");
                foreach (var bound in new[] { "max", "min" })
                    if (ConfigObject(tt, bound) is { } b && ConfigString(b, "field") is { } code
                        && (!fields.TryGetValue(Qualify(m.Code, code), out var target) || !IsNumericField(target)))
                        errors.Add($"{at}.{bound}.field: {code} 必須是 {m.Code} 的數字欄位");
            }
    }

    /// <summary>
    /// 轉換明細的 fulfills（s2e §4.5 D-F1）：格式 15；模組要等於 lines.sourceModule；一般轉換的欄位要在本積木包且宣告 traceTotal
    /// （整合轉換的夥伴欄位在調和時才看得到，D-F2）；同一整合的 traceTotals 指向同一欄位時，恰好一條是經本轉換的來源
    /// （module＝lines.targetModule、trace＝lines.sourceLineField）。
    /// </summary>
    private static void FulfillsReferences(AppPackageData p, Dictionary<string, TemplateField> fields, List<string> errors)
    {
        void Check(AppConversion? c, string at, AppIntegrationDecl? g)
        {
            if (c?.Lines is not { Fulfills: { } fulfills } l) return;
            var fat = $"{at}.lines.fulfills";
            if (p.FormatVersion < TraceFormatVersion) { errors.Add($"{fat}: formatVersion {TraceFormatVersion} 才支援 lines.fulfills"); return; }
            var dot = fulfills.LastIndexOf('.');
            if (dot <= 0 || fulfills[..dot] != l.SourceModule) { errors.Add($"{fat}: 要寫 lines.sourceModule（{l.SourceModule}）的欄位"); return; }
            if (g is null)
            {
                if (!fields.TryGetValue(fulfills, out var f) || ConfigObject(f.Config, "traceTotal") is null)
                    errors.Add($"{fat}: {fulfills} 要是宣告了 traceTotal 的欄位");
                return;
            }
            var same = (g.TraceTotals ?? []).Where(t => t is not null && t.Target == fulfills).ToList();
            if (same.Count > 0 && same.Count(t => t.Module == l.TargetModule && t.Trace == l.SourceLineField) != 1)
                errors.Add($"{fat}: 同一整合的 traceTotals 指向 {fulfills} 時，要恰好一條的 module、trace 是本轉換的目標明細與來源明細欄位");
        }
        for (var i = 0; i < p.Conversions.Count; i++) Check(p.Conversions[i], $"conversions[{i}]", null);
        for (var i = 0; i < p.Integrations.Count; i++)
        {
            var list = p.Integrations[i]?.Conversions ?? [];
            for (var j = 0; j < list.Count; j++) Check(list[j], $"integrations[{i}].conversions[{j}]", p.Integrations[i]);
        }
    }

    private static bool IsNumericField(TemplateField f) =>
        f.Type is Domain.Entities.Dynamic.FieldType.Integer or Domain.Entities.Dynamic.FieldType.Decimal or Domain.Entities.Dynamic.FieldType.Currency
            or Domain.Entities.Dynamic.FieldType.Percent or Domain.Entities.Dynamic.FieldType.Rollup
        || f.Type == Domain.Entities.Dynamic.FieldType.Formula && ConfigString(f.Config, "resultType") is null or "number";

    /// <summary>
    /// 整合的 traceTotals（s2e §4.4「來源宣告」，套件驗證 400）：target 是 with 列出的夥伴模組的欄位；module 是本積木包模組；
    /// trace 是本整合新增、指向 target 模組的 lineTrace 欄位且在 module；sum 是 module 的數字欄位（可以是負數的公式，例如退回）；states 是狀態判斷所在模組的選項；
    /// 同一個 target 在格式 19 以前只能宣告一次，格式 20 起 (target, module, trace) 唯一（s2g2 C-11）。
    /// </summary>
    private static void IntegrationTraceTotals(
        AppIntegrationDecl g, string at, IntegrationOwner owner,
        Dictionary<string, HashSet<string>> partners, Dictionary<string, AppWorkflow> workflowOf, int formatVersion, List<string> errors,
        Dictionary<string, MessageRef> refs)
    {
        var list = g.TraceTotals ?? [];
        if (list.Count == 0) return;
        if (formatVersion < TraceFormatVersion) { errors.Add($"{at}.traceTotals: formatVersion {TraceFormatVersion} 才支援 traceTotals"); return; }
        var seen = new HashSet<string>();
        for (var i = 0; i < list.Count; i++)
        {
            var t = list[i];
            var tat = $"{at}.traceTotals[{i}]";
            if (t is null) { errors.Add($"{tat}: 不能是 null"); continue; }
            var target = SplitPartner(t.Target);
            var targetModule = target?.Remainder.Split('.') is [var tm, _] ? tm : null;
            if (target is null || targetModule is null || !partners.TryGetValue(target.Value.App, out var allowed) || !allowed.Contains(targetModule))
                errors.Add($"{tat}.target: 要寫 with 列出的夥伴模組欄位 <積木包 id>/<模組>.<欄位>");
            // 格式 20 起同一履約欄位可有多個來源（s2g2 C-11），唯一鍵放寬成 (target, module, trace)
            else if (!seen.Add(formatVersion >= ReturnFormatVersion ? $"{t.Target}|{t.Module}|{t.Trace}" : t.Target))
                errors.Add(formatVersion >= ReturnFormatVersion
                    ? $"{tat}: 同一個整合重複宣告 {t.Target} 的來源 {t.Module}（{t.Trace}）"
                    : $"{tat}.target: 同一個整合重複宣告 {t.Target}");
            if (!owner.HasModule(t.Module)) { errors.Add($"{tat}.module: {t.Module} 不在積木包內"); continue; }
            var trace = g.Fields.FirstOrDefault(f => f is not null && Qualify(f.Module, f.Code) == t.Trace);
            var traceTarget = trace is null ? null : ConfigObject(trace.Config, "refTarget");
            if (trace is null || trace.Module != t.Module || RelationOf(trace.Config) != Domain.Entities.Dynamic.ReferenceRelation.LineTrace
                || traceTarget is null || target is null || ConfigString(traceTarget.Value, "app") != target.Value.App
                || ConfigString(traceTarget.Value, "key") != targetModule)
                errors.Add($"{tat}.trace: 要是本整合新增、在 {t.Module}、指向 {t.Target?.Split('.')[0]} 的 lineTrace 欄位");
            if (!owner.Seen)
            {
                // 看不到擁有者：數字欄位、狀態代號存不存在不判斷，只驗有沒有寫
                if (!owner.HasField(t.Sum) || !t.Sum.StartsWith(t.Module + ".", StringComparison.Ordinal)) errors.Add($"{tat}.sum: 要是 {t.Module} 的數字欄位");
                if (t.States is { } written && (written.Count == 0 || written.Any(string.IsNullOrWhiteSpace))) errors.Add($"{tat}.states: 至少要有一個狀態代號");
                continue;
            }
            var (fields, module) = (owner.Fields, owner.Module(t.Module)!);
            if (!fields.TryGetValue(Qualify(t.Module, t.Sum?.Split('.').LastOrDefault() ?? ""), out var sum) || !t.Sum!.StartsWith(t.Module + ".", StringComparison.Ordinal)
                || !IsNumericField(sum))
                errors.Add($"{tat}.sum: 要是 {t.Module} 的數字欄位");
            else if (ConfigObject(sum.Config, "traceTotal") is not null)
                Keyed(errors, refs, MessageText.TraceTotalSumIsFulfillment, tat, t.Sum!);
            if (t.States is null) continue;
            var parent = module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => RelationOf(f.Config) == Domain.Entities.Dynamic.ReferenceRelation.Detail);
            var stateModule = parent is not null && ConfigObject(parent.Config, "refTarget") is { } pt ? ConfigString(pt, "key") ?? t.Module! : t.Module!;
            var options = workflowOf.TryGetValue(stateModule, out var wf) ? wf.States.Where(x => x is not null).Select(x => x.Option).ToHashSet() : [];
            if (t.States.Count == 0 || t.States.Any(x => !options.Contains(x)))
                errors.Add($"{tat}.states: 要是 {stateModule} 狀態流程的狀態代號");
        }
    }
}
