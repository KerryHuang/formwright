using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.PlanService;
using DynamicModules.Application.Dynamic.TemplateService;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Plans;
using DynamicModules.Domain.ValueObjects;
using static DynamicModules.Application.Dynamic.TemplateService.TemplateGraph;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 41（s4p4，s4p 設計 §8.1、§12.1）：計畫 plans[]（K-06、K-07）。40 以下帶了整份拒絕（AppJson）。
public static partial class AppPackageValidator
{
    public const int PlanFormatVersion = 41;

    /// <summary>一份套件最多幾個計畫（技術限制：設定頁與每個檢查週期都要整批載入）。</summary>
    public const int MaxPlans = 10;
    /// <summary>一個計畫最多幾個數量來源、幾個產出（技術限制）。</summary>
    public const int MaxPlanSources = 10, MaxPlanOutputs = 10;

    /// <summary>一個符號解析出的欄位：所在模組符號、欄位；主檔不在目錄（只能檢查前綴）時 Field 是 null。</summary>
    private readonly record struct PlanField(string Module, TemplateField? Field);

    private static void Format41Structure(AppPackageData p, Dictionary<string, TemplateField> fields, MasterScope scope, List<string> errors, Dictionary<string, MessageRef> refs)
    {
        if (p.Plans is not { } plans) return;
        // 主檔沒有自己的流程與整合，範本開啟後不再更新，都承載不了計畫（執行紀錄、履約來源要靠升版基準核對）
        if (p.Manifest.IsMaster || p.Manifest.IsTemplate) { errors.Add("plans: 主檔與範本積木包不能宣告計畫"); return; }
        if (plans.Count > MaxPlans) errors.Add($"plans: 最多 {MaxPlans} 個");
        var codes = new HashSet<string>(StringComparer.Ordinal);
        var logModules = new HashSet<string>(StringComparer.Ordinal);
        foreach (var plan in plans)
        {
            var at = $"plans[{plan.Code}]";
            if (!CodePattern().IsMatch(plan.Code ?? "")) errors.Add($"{at}.code: 代號格式不對");
            else if (!codes.Add(plan.Code!)) errors.Add($"{at}.code: 重複");
            CheckAllLocales(plan.Name, $"{at}.name", errors, p.FormatVersion);
            if (plan.Action is not null) CheckAllLocales(plan.Action, $"{at}.action", errors, p.FormatVersion);
            if (plan.Hint is not null) CheckAllLocales(plan.Hint, $"{at}.hint", errors, p.FormatVersion);
            if (plan.Guide is not null && !(Uri.TryCreate(plan.Guide, UriKind.Absolute, out var guide) && guide.Scheme == Uri.UriSchemeHttps))
                Keyed(errors, refs, MessageText.PlanGuideUrl, $"{at}.guide");
            if (plan.Kind != PlanKinds.Reorder && !(plan.Kind == PlanKinds.Net && p.FormatVersion >= NetPlanFormatVersion))
                errors.Add($"{at}.kind: 只能是 {PlanKinds.Reorder}{(p.FormatVersion >= NetPlanFormatVersion ? $" 或 {PlanKinds.Net}" : "")}");
            if (plan.Subject?.Module is null || plan.RunLog?.Header is null || plan.RunLog.Columns is null || plan.RunLog.Results is null
                || plan.RunLog.Module is null || plan.RunLog.Lines is null || plan.RunLog.Columns.Supply is null)
            {
                errors.Add($"{at}: 要有 subject.module 與 runLog 的 module、lines、header、columns、results");
                continue;
            }
            new PlanChecker(p, fields, scope, plan, at, errors, refs).Run();
            foreach (var m in new[] { plan.RunLog.Module, plan.RunLog.Lines })
                if (!logModules.Add(m)) errors.Add($"{at}.runLog: 模組 {m} 已經是別的計畫的執行紀錄");
        }
    }

    /// <summary>還沒有文字的格式語系。</summary>
    internal static List<string> MissingLocales(I18nText text) => FormatLocales.Where(l => !text.HasText(l)).ToList();

    /// <summary>計畫自己的文字四語都要有。結果與說明的選項是客戶能在設計器改的，匯入照一般選項只要繁中；內建套件由 <see cref="AppCatalogChecks"/> 要求四語。</summary>
    private static void CheckAllLocales(I18nText? text, string at, List<string> errors, int version)
    {
        CheckText(text, at, errors, version);
        if (text is not null && MissingLocales(text) is { Count: > 0 } missing)
            errors.Add($"{at}: 缺少語系 {string.Join("、", missing)}");
    }

    /// <summary>淨需求計畫與夥伴產出（格式 43）的規則在 AppPackageValidator.V43.cs。</summary>
    private sealed partial class PlanChecker(
        AppPackageData p, Dictionary<string, TemplateField> fields, MasterScope scope, AppPlan plan, string at, List<string> errors, Dictionary<string, MessageRef> refs, bool seen = true)
    {
        private readonly Dictionary<string, string> parents = TemplateInstantiator.DetailParentsOf(AppPackageAdapter.ToTemplate(p));
        private readonly HashSet<string> own = p.Modules.Select(m => m.Code).ToHashSet(StringComparer.Ordinal);
        private string Subject => plan.Subject.Module;
        private AppPlanRunLog Log => plan.RunLog;

        public void Run()
        {
            if (!ModuleExists(Subject, "subject.module")) return;
            Condition(plan.Subject.Where, "subject.where");
            Kind();
            if (!Net) Numeric(OnSubject(plan.Threshold, "threshold"), "threshold");
            if (plan.Lot is not null) Numeric(OnSubject(plan.Lot, "lot"), "lot");
            Sources(plan.Supply, "supply");
            Rows();
            if (Net) Sources(plan.Demand ?? [], "demand");
            Outputs();
            if (own.Contains(Log.Module) && !parents.ContainsKey(Log.Module) && parents.GetValueOrDefault(Log.Lines) == Log.Module) RunLog();
            else errors.Add($"{at}.runLog: module 要是本積木包的非明細模組、lines 要是它的明細模組");
            if (plan.Schedule is { } s)
            {
                if (!TimeOnly.TryParseExact(s.Time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) errors.Add($"{at}.schedule.time: 要寫 HH:mm");
                if (s.Active == true) errors.Add($"{at}.schedule.active: 只能是 false；啟用是客戶的設定");
                if (!string.IsNullOrEmpty(s.RunAs)) errors.Add($"{at}.schedule.runAs: 只能是空白；執行身分是客戶的設定");
            }
        }

        // ---- 符號 ----

        private bool ModuleExists(string? symbol, string key)
        {
            if (symbol is not null && own.Contains(symbol)) return true;
            if (!seen && (Own(symbol) || SplitPartner(symbol) is { } named && Own(named.Remainder))) return true;
            if (MasterScope.Parse(symbol) is { Tail: null } s && scope.ModuleError(s.App, s.Module) is not { } error) return true;
            else error = MasterScope.Parse(symbol) is { Tail: null } m ? scope.ModuleError(m.App, m.Module)! : $"模組 {symbol} 不在積木包內";
            errors.Add($"{at}.{key}: {error}");
            return false;
        }

        private PlanField? Resolve(string? symbol, string key)
        {
            if (symbol is not null && TemplateQualified.ModuleOf(symbol) is { } module)
            {
                if (fields.TryGetValue(symbol, out var f)) return new PlanField(module, f);
                if (!seen && !string.IsNullOrWhiteSpace(TemplateQualified.FieldOf(symbol)) && (Own(module) || SplitPartner(module) is { } named && Own(named.Remainder))) return new PlanField(module, null);
                if (MasterScope.Parse(symbol) is not null)
                {
                    var (field, error) = scope.Field(symbol);
                    if (error is null) return new PlanField(module, field);
                    errors.Add($"{at}.{key}: {error}");
                    return null;
                }
            }
            errors.Add($"{at}.{key}: 找不到欄位 {symbol}");
            return null;
        }

        /// <summary>欄位要在指定的模組上；退役的欄位不能引用。</summary>
        private TemplateField? On(string? symbol, string module, string key)
        {
            if (Resolve(symbol, key) is not { } r) return null;
            if (r.Module != module && module != UnseenSubject) { errors.Add($"{at}.{key}: 要是 {module} 的欄位"); return null; }
            if (r.Field?.Active == false) { errors.Add($"{at}.{key}: 欄位 {symbol} 已停用"); return null; }
            return r.Field;
        }

        private TemplateField? OnSubject(string? symbol, string key) => On(symbol, Subject, key);

        private void Type(TemplateField? f, string key, params FieldType[] types)
        {
            if (f is not null && !types.Contains(f.Type)) errors.Add($"{at}.{key}: 欄位型別不對（要是 {string.Join("、", types.Select(t => t.ToString().ToLowerInvariant()))}）");
        }

        private void Numeric(TemplateField? f, string key)
        {
            if (f is null || f.Type is FieldType.Integer or FieldType.Decimal or FieldType.Currency) return;
            if (f.Type == FieldType.Formula && ConfigString(f.Config, "resultType") == "number") return;
            errors.Add($"{at}.{key}: 要是數字欄位或結果是數字的公式");
        }

        private static bool Flag(TemplateField f, string key) =>
            f.Config.ValueKind == JsonValueKind.Object && f.Config.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.True;

        internal static string? TargetOf(TemplateField f) =>
            f.Type == FieldType.Reference && ConfigObject(f.Config, "refTarget") is { } t && ConfigString(t, "kind") == ReferenceTarget.ModuleKind
                ? ConfigString(t, "app") is { } app ? $"{app}/{ConfigString(t, "key")}" : ConfigString(t, "key") : null;

        private void RefersTo(TemplateField? f, string module, string key)
        {
            // 主檔定義裡的參照指向同主檔的模組時不帶主檔 id
            if (f is null) return;
            var target = TargetOf(f);
            if (target != module && !(module.Contains('/') && target == module[(module.IndexOf('/') + 1)..])) errors.Add($"{at}.{key}: 要是指向 {module} 的參照欄位");
        }

        private void Condition(JsonElement? condition, string key)
        {
            if (condition is not { } raw) return;
            if (raw.ValueKind != JsonValueKind.Object) { errors.Add($"{at}.{key}: 要是條件物件"); return; }
            var qualified = QualifyCondition(raw, Subject);
            var known = new Dictionary<string, TemplateField>(StringComparer.Ordinal);
            foreach (var leaf in ConditionLeaves(qualified))
                foreach (var name in new[] { LeafField(leaf), LeafFieldRef(leaf) }.OfType<string>().Distinct())
                {
                    var before = errors.Count;
                    if (On(name, Subject, key) is { } f) known[name] = f;
                    else if (errors.Count == before) return;   // 主檔不在目錄：只檢查得了前綴
                }
            var problems = new List<string>();
            TemplateValidator.ValidateCondition(qualified, known, "", problems, strict: true);
            errors.AddRange(problems.Distinct().Select(x => $"{at}.{key}: {x}"));
        }

        // ---- 來源 ----

        private void Sources(List<AppPlanSource> sources, string list)
        {
            if (sources.Count is 0 or > MaxPlanSources) errors.Add($"{at}.{list}: 要 1 到 {MaxPlanSources} 個");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var s in sources)
            {
                var key = $"{list}[{s.Code}]";
                if (!CodePattern().IsMatch(s.Code ?? "") || !seen.Add(s.Code!)) errors.Add($"{at}.{key}.code: 代號格式不對或重複");
                var integration = s.Integration is null ? null : p.Integrations.FirstOrDefault(g => g.Code == s.Integration);
                if (s.Integration is not null && integration is null) errors.Add($"{at}.{key}.integration: 沒有整合 {s.Integration}");
                DatesAndOrigins(s, key, list == "demand");
                if (s.Balance is not null)
                {
                    if (list == "demand") Keyed(errors, refs, MessageText.PlanKeyWrongKind, $"{at}.{key}.balance", "supply");
                    if (s.Module is not null || s.Subject is not null || s.Qty is not null || s.HeaderStates is not null)
                        errors.Add($"{at}.{key}: balance 不能和 module、subject、qty、headerStates 一起寫");
                    if (s.Measure is not (PlanMeasures.OnHand or PlanMeasures.Available)) errors.Add($"{at}.{key}.measure: 要是 {PlanMeasures.OnHand} 或 {PlanMeasures.Available}");
                    if (SplitPartner(s.Balance) is { } partner)
                    {
                        if (integration is null) errors.Add($"{at}.{key}: 引用夥伴的餘額要寫 integration");
                        else if (integration.With.FirstOrDefault(w => w.Id == partner.App)?.Modules.Contains(partner.Remainder) != true)
                            errors.Add($"{at}.{key}.balance: {s.Balance} 沒有列在整合 {integration.Code} 的 with");
                    }
                    else if (p.Ledgers.All(l => l.Module != s.Balance)) errors.Add($"{at}.{key}.balance: {s.Balance} 不是有餘額的帳");
                    continue;
                }
                if (s.Measure is not null) errors.Add($"{at}.{key}.measure: 只能和 balance 一起寫");
                if (PartnerSource(s, key, integration)) continue;
                if (s.Module is null || !own.Contains(s.Module)) { errors.Add($"{at}.{key}.module: 要是本積木包的模組"); continue; }
                RefersTo(On(s.Subject, s.Module, $"{key}.subject"), Subject, $"{key}.subject");
                var qty = On(s.Qty, s.Module, $"{key}.qty");
                Numeric(qty, $"{key}.qty");
                if (qty is not null && !Flag(qty, "isFilterable") && !Flag(qty, "isSortable")) errors.Add($"{at}.{key}.qty: 靠索引加總，isFilterable 或 isSortable 至少要開一個");
                if (s.HeaderStates is not { Count: > 0 } states) { errors.Add($"{at}.{key}.headerStates: 至少一個狀態"); continue; }
                var header = parents.GetValueOrDefault(s.Module, s.Module);
                var holders = p.Modules.First(m => m.Code == header).Blocks.SelectMany(b => b.Fields)
                    .Where(f => f.Type == FieldType.Enum && states.All(x => f.Options.Any(o => o.Code == x))).ToList();
                if (holders.Count != 1 || states.Distinct(StringComparer.Ordinal).Count() != states.Count)
                    errors.Add($"{at}.{key}.headerStates: 要是 {header} 同一個下拉欄位的選項代號、不重複");
            }
        }

        private void Rows()
        {
            if (Net)
            {
                if (Log.Rows != PlanRows.Demand) errors.Add($"{at}.runLog.rows: 只能是 {PlanRows.Demand}");
            }
            else if (Log.Rows != PlanRows.BelowMin) errors.Add($"{at}.runLog.rows: 只能是 {PlanRows.BelowMin}");
            else if (plan.Supply.All(s => s.Balance is null)) errors.Add($"{at}.runLog.rows: {PlanRows.BelowMin} 要有一個餘額來源");
        }

        // ---- 產出 ----

        private void Outputs()
        {
            if (plan.Outputs.Count is 0 or > MaxPlanOutputs) errors.Add($"{at}.outputs: 要 1 到 {MaxPlanOutputs} 個");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var o in plan.Outputs)
            {
                var key = $"outputs[{o.Code}]";
                if (!CodePattern().IsMatch(o.Code ?? "") || !seen.Add(o.Code!)) errors.Add($"{at}.{key}.code: 代號格式不對或重複");
                Condition(o.When, $"{key}.when");
                if (o.Plan is not null) Keyed(errors, refs, MessageText.PlanKeyWrongKind, $"{at}.{key}.plan", "planOutputs");
                Output(o, key);
            }
            if (plan.Outputs.Select(o => o.Unit is null).Distinct().Count() > 1) errors.Add($"{at}.outputs: unit 要全部有或全部沒有");
            var otherwise = plan.Otherwise ?? [];
            for (var i = 0; i < otherwise.Count; i++)
            {
                Condition(otherwise[i].When, $"otherwise[{i}].when");
                if (PlanResults.Outcomes.Contains(otherwise[i].Result ?? "") || Notes.Contains(otherwise[i].Result ?? "")
                    || !Log.Results.ContainsKey(otherwise[i].Result ?? ""))
                    errors.Add($"{at}.otherwise[{i}].result: 要是 runLog.results 裡自訂的代碼");
                if (otherwise[i].When is null != (i == otherwise.Count - 1)) errors.Add($"{at}.otherwise: 最後一項（而且只有它）不寫 when，當成保底");
            }
            if (otherwise.Count == 0 && (Net || plan.Outputs.Any(o => o.When is not null))) errors.Add($"{at}.otherwise: 產出有 when 時要有保底的 otherwise");
        }

        private void Output(AppPlanOutput o, string key)
        {
            if (PerSubject(o, key)) return;
            if (o.Per != PlanOutputs.PerRun) errors.Add($"{at}.{key}.per: 只能是 {PlanOutputs.PerRun}{(Net ? $" 或 {PlanOutputs.PerSubject}" : "")}");
            if (o.Overflow is not (null or PlanOutputs.Split)) errors.Add($"{at}.{key}.overflow: 只能是 {PlanOutputs.Split}");
            if (o.OrderBy is not null) OnSubject(o.OrderBy, $"{key}.orderBy");
            if (!Own(o.Target) || !DetailOf(o.Lines, o.Target))
            {
                errors.Add($"{at}.{key}: target 要是本積木包的模組、lines 要是它的明細模組");
                return;
            }
            if (o.Target == plan.RunLog?.Module) errors.Add($"{at}.{key}.target: 不能是執行紀錄");
            Sets(o.Set ?? [], o.Target!, $"{key}.set", o, header: true);
            var rows = o.LineSet ?? [];
            Sets(rows, o.Lines!, $"{key}.lineSet", o, header: false);
            if (rows.Count(s => s.From == PlanValues.Subject) != 1 || rows.Count(s => s.From == PlanValues.Qty) != 1)
                errors.Add($"{at}.{key}.lineSet: 要帶 {PlanValues.Subject} 與 {PlanValues.Qty} 各一次");
            if (o.Unit is not { } unit) return;
            if (rows.Count(s => s.From == PlanValues.Unit) != 1) errors.Add($"{at}.{key}.lineSet: 有 unit 時要帶 {PlanValues.Unit} 一次");
            Unit(unit, $"{key}.unit");
        }

        private void Sets(List<AppPlanSet> sets, string module, string key, AppPlanOutput o, bool header)
        {
            if (sets.Select(s => s.To).Distinct(StringComparer.Ordinal).Count() != sets.Count) errors.Add($"{at}.{key}: 同一個欄位只能帶一次");
            foreach (var s in sets)
            {
                var to = OnAdded(s.To, module, s.Integration, $"{key}.to");
                // 沒有它就產不出單據，不能跟著整合有時帶、有時不帶（D-116）
                if (s.Integration is not null && (s.From is PlanValues.Subject or PlanValues.Qty || s.From == PlanValues.Unit && o.Unit is not null))
                    Keyed(errors, refs, MessageText.PlanKeyWrongKind, $"{at}.{key}.integration: {s.From}", $"{PlanValues.Date}, {PlanValues.Origin}, {Subject}.*");
                if (to is { Type: FieldType.Formula or FieldType.Rollup or FieldType.AutoNumber or FieldType.Attachment }) errors.Add($"{at}.{key}.to: {s.To} 不能帶值");
                switch (s.From)
                {
                    // 淨需求的需求日與來源是每個對象自己的，每次執行一張的表頭沒有唯一的值
                    case PlanValues.Date or PlanValues.Origin when Net && header: Keyed(errors, refs, MessageText.PlanKeyWrongKind, $"{at}.{key}.from: {s.From}", "lineSet"); break;
                    case PlanValues.Date: Type(to, $"{key}.to", FieldType.Date); break;
                    case PlanValues.Origin when Net && plan.RunLog is not null: OriginTarget(to, $"{key}.to"); break;
                    case PlanValues.Subject or PlanValues.Unit or PlanValues.Qty when header: errors.Add($"{at}.{key}.from: 表頭只能帶 {PlanValues.Date}"); break;
                    case PlanValues.Subject: RefersTo(to, Subject, $"{key}.to"); break;
                    case PlanValues.Qty: Type(to, $"{key}.to", FieldType.Integer, FieldType.Decimal); break;
                    case PlanValues.Unit when o.Unit is null: errors.Add($"{at}.{key}.from: 沒有宣告 unit"); break;
                    case PlanValues.Unit: Type(to, $"{key}.to", FieldType.Reference); break;
                    case not null when header: errors.Add($"{at}.{key}.from: 表頭只能帶 {PlanValues.Date}"); break;
                    default:
                        var from = OnSubject(s.From, $"{key}.from");
                        if (from is not null && to is not null && from.Type != to.Type) errors.Add($"{at}.{key}: {s.From} 與 {s.To} 型別不同");
                        else if (from is { Type: FieldType.Reference } && to is not null && !SameTarget(from, Subject, to)) errors.Add($"{at}.{key}: {s.From} 與 {s.To} 參照的對象不同");
                        break;
                }
            }
        }

        /// <summary>主檔定義裡的參照指向同主檔的模組時不帶主檔 id。</summary>
        private static bool SameTarget(TemplateField from, string fromModule, TemplateField to)
        {
            var (a, b) = (TargetOf(from), TargetOf(to));
            if (a is null || b is null) return a == b && ConfigObject(from.Config, "refTarget")?.GetRawText() == ConfigObject(to.Config, "refTarget")?.GetRawText();
            return a == b || fromModule.Contains('/') && b == $"{fromModule[..fromModule.IndexOf('/')]}/{a}";
        }

        private void Unit(AppPlanUnit unit, string key)
        {
            var field = OnSubject(unit.Field, $"{key}.field");
            var fallback = OnSubject(unit.Fallback, $"{key}.fallback");
            var units = TemplateQualified.ModuleOf(unit.Decimals ?? "");
            if (units is null) { errors.Add($"{at}.{key}.decimals: 找不到欄位 {unit.Decimals}"); return; }
            RefersTo(field, units, $"{key}.field");
            RefersTo(fallback, units, $"{key}.fallback");
            Type(On(unit.Decimals, units, $"{key}.decimals"), $"{key}.decimals", FieldType.Integer);
            Type(On(unit.Active, units, $"{key}.active"), $"{key}.active", FieldType.Boolean);
            if (unit.Ratio is not { Module: not null } ratio) { errors.Add($"{at}.{key}.ratio: 要有 module、match、value、active"); return; }
            if (!ModuleExists(ratio.Module, $"{key}.ratio.module")) return;
            if (ratio.Match.Count != 2 || ratio.Match.Count(m => m.Eq == PlanValues.Subject) != 1 || ratio.Match.Count(m => m.Eq == PlanValues.Unit) != 1)
                errors.Add($"{at}.{key}.ratio.match: 要有 {PlanValues.Subject} 與 {PlanValues.Unit} 各一條");
            foreach (var m in ratio.Match) RefersTo(On(m.Field, ratio.Module, $"{key}.ratio.match"), m.Eq == PlanValues.Subject ? Subject : units, $"{key}.ratio.match");
            Numeric(On(ratio.Value, ratio.Module, $"{key}.ratio.value"), $"{key}.ratio.value");
            Type(On(ratio.Active, ratio.Module, $"{key}.ratio.active"), $"{key}.ratio.active", FieldType.Boolean);
        }

        // ---- 執行紀錄 ----

        private void RunLog()
        {
            var h = Log.Header;
            var c = Log.Columns;
            var used = new List<string>();
            TemplateField? Header(string? symbol, string key, params FieldType[] types)
            {
                var f = On(symbol, Log.Module, $"runLog.header.{key}");
                Type(f, $"runLog.header.{key}", types);
                if (symbol is not null) used.Add(symbol);
                return f;
            }
            Options(Header(h.Status?.Field, "status", FieldType.Enum), "runLog.header.status", h.Status?.Succeeded, h.Status?.Failed);
            Options(Header(h.Trigger?.Field, "trigger", FieldType.Enum), "runLog.header.trigger", h.Trigger?.Manual, h.Trigger?.Scheduled);
            Header(h.Reason, "reason", FieldType.Text, FieldType.Textarea);
            Header(h.Date, "date", FieldType.Date);
            Header(h.StartedAt, "startedAt", FieldType.DateTime);
            Header(h.FinishedAt, "finishedAt", FieldType.DateTime);
            Header(h.Checked, "checked", FieldType.Integer);
            if (!Net) Header(h.Below, "below", FieldType.Integer);
            NetHeader(h, (symbol, key) => Header(symbol, key, FieldType.Integer));
            Header(h.Suggested, "suggested", FieldType.Integer);
            Header(h.OutputCount, "outputCount", FieldType.Integer);
            Header(h.Outputs, "outputs", FieldType.Text, FieldType.Textarea);

            var module = p.Modules.First(m => m.Code == Log.Module);
            var note = On(Log.Note, Log.Module, "runLog.note");
            if (note is not null)
            {
                Type(note, "runLog.note", FieldType.Text, FieldType.Textarea);
                if (note.Config.ValueKind == JsonValueKind.Object && note.Config.TryGetProperty("readOnly", out var ro) && ro.ValueKind == JsonValueKind.True || used.Contains(Log.Note) || module.TitleField == note.Code || TitleTemplate.Tokens(module.TitleTemplate).Contains(note.Code))
                    errors.Add($"{at}.runLog.note: 要是可編輯、不兼任結果、狀態、原因、識別或系統寫入的欄位");
            }

            TemplateField? Column(string? symbol, string key)
            {
                if (symbol is not null) used.Add(symbol);
                return On(symbol, Log.Lines, $"runLog.columns.{key}");
            }
            RefersTo(Column(c.Subject, "subject"), Subject, "runLog.columns.subject");
            if (!Net) Type(Column(c.Threshold, "threshold"), "runLog.columns.threshold", FieldType.Decimal);
            NetColumns(c, Column);
            Type(Column(c.Total, "total"), "runLog.columns.total", FieldType.Decimal);
            Type(Column(c.Qty, "qty"), "runLog.columns.qty", FieldType.Decimal);
            if (!c.Supply.Keys.ToHashSet().SetEquals(plan.Supply.Select(s => s.Code))) errors.Add($"{at}.runLog.columns.supply: 每個來源要剛好對到一個欄位");
            foreach (var (code, symbol) in c.Supply) Type(Column(symbol, $"supply.{code}"), $"runLog.columns.supply.{code}", FieldType.Decimal);
            if (c.Lot is null != plan.Lot is null) errors.Add($"{at}.runLog.columns.lot: 要和計畫的 lot 一起有或一起沒有");
            else if (c.Lot is not null) Type(Column(c.Lot, "lot"), "runLog.columns.lot", FieldType.Decimal);
            var hasUnit = plan.Outputs.Any(o => o.Unit is not null);
            if (c.Unit is not null != hasUnit || c.UnitQty is not null != hasUnit) errors.Add($"{at}.runLog.columns: unit、unitQty 要和產出的 unit 一起有或一起沒有");
            else if (hasUnit)
            {
                if (plan.Outputs[0].Unit?.Decimals is { } dec && TemplateQualified.ModuleOf(dec) is { } units) RefersTo(Column(c.Unit, "unit"), units, "runLog.columns.unit");
                Type(Column(c.UnitQty, "unitQty"), "runLog.columns.unitQty", FieldType.Decimal);
            }
            var result = Column(c.Result, "result");
            Type(result, "runLog.columns.result", FieldType.Enum);
            var notes = Column(c.Notes, "notes");
            Type(notes, "runLog.columns.notes", FieldType.MultiEnum);
            Type(Column(c.Output, "output"), "runLog.columns.output", FieldType.Text, FieldType.Textarea);
            if (used.Distinct(StringComparer.Ordinal).Count() != used.Count) errors.Add($"{at}.runLog: 一個欄位只能對應一個值");
            // 標題不經欄位遮罩：會依讀者遮住的欄位（產出單號、供給、合計）不能當標題（U-34、U-47）
            var masked = PlanCatalog.MaskedSymbols(Log).ToHashSet(StringComparer.Ordinal);
            foreach (var m in p.Modules.Where(m => m.Code == Log.Module || m.Code == Log.Lines))
                if (TitleTemplate.Tokens(m.TitleTemplate).Append(m.TitleField ?? "").Any(x => masked.Contains($"{m.Code}.{x}")))
                    errors.Add($"{at}.runLog: {m.Code} 的標題不能用產出單號、供給或合計欄位");

            foreach (var code in PlanResults.Outcomes.Concat(Notes).Where(x => !Log.Results.ContainsKey(x))) errors.Add($"{at}.runLog.results: 缺少 {code}");
            foreach (var (code, option) in Log.Results)
            {
                var holder = Notes.Contains(code) ? notes : result;
                if (holder is not null && holder.Options.All(o => o.Code != option)) errors.Add($"{at}.runLog.results.{code}: {option} 不是 {holder.Code} 的選項代號");
            }
            foreach (var problem in PlanRunLogRules.Violations(p, Log.Module, Log.Lines).Concat(PlanMaskRules.Violations(p, masked, [Log.Module, Log.Lines]))) errors.Add($"{at}.runLog: {problem}");
        }

        private void Options(TemplateField? f, string key, params string?[] codes)
        {
            if (f is null) return;
            if (codes.Any(x => f.Options.All(o => o.Code != x)) || codes.Distinct().Count() != codes.Length) errors.Add($"{at}.{key}: 要是這個欄位不同的選項代號");
        }
    }

    /// <summary>
    /// 執行紀錄的兩個模組不能是別的機制寫入的目標，也不能有會在別處改動時重算的欄位（s4p 設計 §8.3）：結果的每個值都是計畫當下寫死的。
    /// 設計器端的同一組限制在 PlanService 的守衛。
    /// </summary>
    private static class PlanRunLogRules
    {
        public static IEnumerable<string> Violations(AppPackageData p, string header, string lines)
        {
            var log = new[] { header, lines };
            foreach (var m in p.Modules.Where(m => log.Contains(m.Code)))
            {
                if (m.Copy is not null) yield return $"{m.Code} 不能設定 copy";
                foreach (var f in m.Blocks.SelectMany(b => b.Fields))
                {
                    if (f.Type is FieldType.Formula or FieldType.Rollup) yield return $"{m.Code}.{f.Code}: 不能有公式或彙總欄位";
                    foreach (var key in new[] { "traceTotal", "lookup", "defaultChain", "fill", "linePick", "derive", "scaleFrom", "parentDefaultField", "parentFilter", "refGuard", "editableAfterBooking" })
                        if (f.Config.ValueKind == JsonValueKind.Object && f.Config.TryGetProperty(key, out _)) yield return $"{m.Code}.{f.Code}: 不能設定 config.{key}";
                    if (f.Type != FieldType.Reference || RelationOf(f.Config) == ReferenceRelation.Detail) continue;
                    if (RelationOf(f.Config) is not (null or ReferenceRelation.Lookup)) yield return $"{m.Code}.{f.Code}: 不能是追溯欄位";
                    if (ConfigString(f.Config, "onDelete") is not (null or "restrict")) yield return $"{m.Code}.{f.Code}: 參照的刪除行為只能是 restrict";
                }
            }
            bool Hit(string? module) => module is not null && log.Contains(module);
            var events = p.Events.Concat(p.Integrations.SelectMany(g => g.Events));
            var conversions = p.Conversions.Concat(p.Integrations.SelectMany(g => g.Conversions ?? []));
            if (events.Any(e => Hit(e.Source) || e.Effects.Any(x => Hit(x.Target)))) yield return "不能是自動動作的來源或目標";
            if (conversions.Any(c => Hit(c.Source) || Hit(c.Target))) yield return "不能是轉換的來源或目標";
            if (p.Workflows.Any(w => Hit(w.Module))) yield return "不能有狀態流程";
            if (p.ApprovalFlows.Any(a => Hit(a.Module))) yield return "不能有簽核流程";
            if (p.Ledgers.Any(l => Hit(l.Module))) yield return "不能是流水帳";
            if ((p.Feeds ?? []).Any(f => Hit(f.Module))) yield return "不能是外部資料來源的目標";
            if ((p.PeriodLocks ?? []).Any(l => l.Members.Any(m => Hit(m.Module)))) yield return "不能加入期間鎖定";
            if ((p.TraceTotals ?? []).Concat(p.Integrations.SelectMany(g => g.TraceTotals ?? [])).Any(t => Hit(t.Module))) yield return "不能是履約來源";
            if (p.Integrations.SelectMany(g => g.Fields).Any(f => Hit(f.Module))) yield return "整合不能新增欄位到執行紀錄";
        }
    }

    /// <summary>
    /// 執行紀錄依讀者遮住的欄位不能被套件的其他定義引用（s4p 設計 D-97）。整份掃描，之後新增的宣告預設也擋；只放掉由讀者自己的權限決定看不看得到的部分
    /// （報表、儀表板、列印、檢視、權限設定）與計畫本身。設計器端的同一組限制是 PlanService 的 PlanMaskGuard。
    /// </summary>
    private static partial class PlanMaskRules
    {
        [GeneratedRegex(@"\.linePick\.pickerFields\[\d+\]$")]
        private static partial Regex PickerField();

        [GeneratedRegex(@"\$parent\.([\w-]+)")]
        private static partial Regex ParentToken();

        public static IEnumerable<string> Violations(AppPackageData p, IReadOnlySet<string> masked, string[] log)
        {
            var rest = p with
            {
                Plans = null, Reports = [], Dashboards = [], PrintTemplates = [], FieldAccess = [], OptionScopes = [], SeedRecords = null,
                Modules = p.Modules.Select(m => m with { Views = [], Permissions = [] }).ToList(),
            };
            var symbols = string.Join("|", masked.Where(s => !string.IsNullOrEmpty(s)).Select(Regex.Escape));
            var pattern = new Regex($@"(?<![\w/-])(?:{Regex.Escape(p.Manifest.Id)}/)?(?<symbol>{symbols})(?![\w-])", RegexOptions.CultureInvariant);
            return symbols.Length == 0 ? [] : Walk(JsonSerializer.SerializeToNode(rest, AppJson.StrictOptions), "", null, null).Distinct(StringComparer.Ordinal);

            // scope 是裸代號所屬的執行紀錄模組：模組自己的規則、檢查與任務規則的條件，以及彙總的條件（來源模組的欄位）
            // （手選明細的欄位設定則是目標模組）。parent 是執行紀錄，表示目前在它底下的子表裡，$parent.<代號> 指的是它的欄位
            IEnumerable<string> Walk(JsonNode? node, string path, string? scope, string? parent)
            {
                if (node is JsonArray list)
                    return list.SelectMany((x, i) => Walk(x, $"{path}[{i}]", scope, parent));
                if (node is JsonObject o)
                {
                    var module = path.StartsWith("modules[", StringComparison.Ordinal) && path.EndsWith(']') && !path.Contains('.');
                    var above = module ? LogParent(Text(o["code"])) : parent;
                    var owner = module ? Text(o["code"])
                        : Text(o["module"]) ?? (Text(o["sourceField"]) is { } source ? TemplateQualified.ModuleOf(source) : null);
                    var inner = owner is null ? scope : log.Contains(owner) ? owner : null;
                    return o.SelectMany(x => Walk(x.Value, path.Length == 0 ? x.Key : $"{path}.{x.Key}",
                        x.Key == "linePick" && Text((o["refTarget"] as JsonObject)?["key"]) is { } target && log.Contains(target) ? target : inner, above));
                }
                if (Text(node) is not { } text) return [];
                var hits = pattern.Matches(text).Select(m => m.Groups["symbol"].Value);
                if (scope is not null)
                {
                    var bare = path.EndsWith(".field", StringComparison.Ordinal) || path.EndsWith(".fieldRef", StringComparison.Ordinal)
                        || PickerField().IsMatch(path) ? [text]
                        : CheckService.CheckMessageFields.Token().Matches(text).Select(m => m.Groups[1].Value);
                    hits = hits.Concat(bare.Select(c => $"{scope}.{c}").Where(masked.Contains));
                }
                if (parent is not null) hits = hits.Concat(ParentToken().Matches(text).Select(m => $"{parent}.{m.Groups[1].Value}").Where(masked.Contains));
                return hits.Select(symbol => $"{path}: {symbol} 依讀者的權限隱藏，不能被引用");
            }

            // 明細參照指向執行紀錄的模組就是它的子表
            string? LogParent(string? code) => p.Modules.FirstOrDefault(m => m.Code == code)?.Blocks.SelectMany(b => b.Fields)
                .Where(f => f.Type == FieldType.Reference && RelationOf(f.Config) == ReferenceRelation.Detail)
                .Select(f => ConfigObject(f.Config, "refTarget") is { } t ? ConfigString(t, "key") : null).FirstOrDefault(k => k is not null && log.Contains(k));
        }

        private static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    }
}
