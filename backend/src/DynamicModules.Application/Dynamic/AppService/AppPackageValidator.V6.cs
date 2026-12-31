using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.AppService.SharedMasters;
using DynamicModules.Application.Dynamic.FieldService.Data;
using DynamicModules.Application.Dynamic.TemplateService;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Text;
using DynamicModules.Domain.ValueObjects;
using static DynamicModules.Application.Dynamic.TemplateService.TemplateGraph;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 6 的共用主檔（設計 2026-11-10-shared-master-design §4）：主檔套件、requires.masters、contributions[]、主檔符號。
// 結構層與「只看套件」的引用層一律檢查；主檔欄位層級（基本欄位是否存在、貢獻代號是否撞基本代號）
// 要有主檔套件的定義，呼叫端給了 masters 才檢查（目錄層與匯入），開啟時的實際資料由開啟流程再解析一次。
public static partial class AppPackageValidator
{
    // 技術限制，見設計 §10
    public const int MaxMasters = 8, MaxContributions = 20, MaxContributionFields = 50;
    public const string MasterModuleKeyPrefix = "master-";

    // ---- 結構層 ----

    private static void Format6Structure(AppPackageData p, List<string> errors, Dictionary<string, MessageRef> refs)
    {
        var m = p.Manifest;
        var masters = m.Requires.Masters;
        if (p.FormatVersion < 6)
        {
            // 舊讀取器靜默略過會讓客戶以為有共用主檔卻沒有（同整合 §3.1），一律整份拒絕
            if (m.Kind is not null) errors.Add("manifest.kind: formatVersion 6 才支援 kind");
            if (masters.Count > 0) errors.Add("manifest.requires.masters: formatVersion 6 才支援 requires.masters");
            if (p.Contributions.Count > 0) errors.Add("contributions: formatVersion 6 才支援 contributions");
            foreach (var mod in p.Modules.Where(x => x is not null))
            {
                if (mod.Extensible is not null) errors.Add($"{mod.Code}.extensible: formatVersion 6 才支援 extensible");
                if (mod.TitleTemplate is not null) errors.Add($"{mod.Code}.titleTemplate: formatVersion 6 才支援標題樣板");
                foreach (var f in FieldsOf(mod).Where(f => f.Active is not null))
                    errors.Add($"{mod.Code}.{f.Code}.active: formatVersion 6 才支援 active");
            }
            foreach (var c in p.Conversions.Where(c => c?.Header?.Set is { Count: > 0 }))
                errors.Add($"conversions[{c.Code}].header.set: formatVersion 6 才支援 header.set");
            return;
        }

        if (m.Kind is not (null or AppManifest.AppKindName or AppManifest.MasterKindName or AppManifest.TemplateKindName))
            Keyed(errors, refs, MessageText.AppKindInvalid);
        if (m.IsTemplate && p.Integrations.Count > 0) Keyed(errors, refs, MessageText.AppTemplateNoIntegrations);

        if (masters.Count > MaxMasters) errors.Add($"manifest.requires.masters: 最多 {MaxMasters} 個");
        var seen = new HashSet<string>();
        for (var i = 0; i < masters.Count; i++)
        {
            var r = masters[i];
            var at = $"manifest.requires.masters[{i}]";
            if (r is null || !AppId().IsMatch(r.Id ?? "")) { errors.Add($"{at}.id: 格式錯誤"); continue; }
            if (r.Modules.Count == 0 || r.Modules.Any(c => !AppId().IsMatch(c ?? "")))
                errors.Add($"{at}.modules: 至少要有一個模組代號，且格式正確");
            if (r.Id == m.Id) errors.Add($"{at}: 不能依賴自己");
            if (!seen.Add(r.Id!)) errors.Add($"{at}: 主檔 {r.Id} 重複");
            if (m.Requires.Apps.Any(a => a?.Id == r.Id)) errors.Add($"{at}: {r.Id} 不能同時列在 requires.apps 與 requires.masters");
        }

        var isMaster = m.IsMaster;
        foreach (var mod in p.Modules.Where(x => x is not null))
        {
            if (mod.Extensible == true && !isMaster) errors.Add($"{mod.Code}.extensible: 只有主檔積木包的模組可以設 extensible");
            // 格式 39 起（fl1）一般積木包也可以把自己的欄位標 active: false 退役：升版時停用（同設計器停用），新安裝建好後停用；只收 false
            if (!isMaster)
                foreach (var f in FieldsOf(mod).Where(f => f.Active is not null && !(f.Active == false && p.FormatVersion >= RetiredFieldFormatVersion)))
                    errors.Add($"{mod.Code}.{f.Code}.active: 只有主檔積木包的模組與 contributions 的欄位可以設 active"
                        + (p.FormatVersion >= RetiredFieldFormatVersion ? "（一般積木包的欄位只能設 false 退役）" : ""));
        }

        if (isMaster) MasterStructure(p, errors);
        else ContributionStructure(p, errors, refs);
    }

    /// <summary>主檔是穩定的基礎資料，不帶流程（§4.1）。</summary>
    private static void MasterStructure(AppPackageData p, List<string> errors)
    {
        void Reject(int count, string section)
        {
            if (count > 0) errors.Add($"{section}: 主檔積木包不收 {section}");
        }
        Reject(p.Workflows.Count, "workflows");
        Reject(p.Conversions.Count, "conversions");
        Reject(p.Events.Count, "events");
        if (p.FormatVersion < UnitFormatVersion) Reject(p.Checks.Count, "checks");   // 19 起收唯一類檢查，內容限制見 Format19Structure
        Reject(p.Ledgers.Count, "ledgers");
        Reject(p.PrintTemplates.Count, "printTemplates");
        Reject(p.Integrations.Count, "integrations");
        Reject(p.Contributions.Count, "contributions");
        Reject(p.TaskRules.Count, "taskRules");
        Reject(p.ApprovalFlows.Count, "approvalFlows");
        if (p.Manifest.Requires.Apps.Count > 0 || p.Manifest.Requires.Entities.Count > 0)
            errors.Add("manifest.requires: 主檔積木包的 requires 只能有 masters");
        if (!p.Modules.Any(x => x?.Extensible == true)) errors.Add("modules: 主檔積木包至少要有一個模組標 extensible");
        foreach (var mod in p.Modules.Where(x => x is not null && !(x.Key ?? "").StartsWith(MasterModuleKeyPrefix, StringComparison.Ordinal)))
            errors.Add($"{mod.Code}.key: 主檔模組的 key 必須以 {MasterModuleKeyPrefix} 開頭");
    }

    private static void ContributionStructure(AppPackageData p, List<string> errors, Dictionary<string, MessageRef> refs)
    {
        if (p.Contributions.Count > MaxContributions) errors.Add($"contributions: 最多 {MaxContributions} 個");
        for (var i = 0; i < p.Contributions.Count; i++)
        {
            var c = p.Contributions[i];
            var at = $"contributions[{i}]";
            if (c is null) { errors.Add($"{at}: 不能是 null"); continue; }
            if (c.Block is null) errors.Add($"{at}.block: 缺少區塊");
            else
            {
                if (!Code().IsMatch(c.Block.Code ?? "")) errors.Add($"{at}.block.code: 格式錯誤");
                CheckText(c.Block.Name, $"{at}.block.name", errors, p.FormatVersion);
            }
            if (c.Fields.Count > MaxContributionFields) errors.Add($"{at}.fields: 最多 {MaxContributionFields} 個");
            foreach (var f in c.Fields)
            {
                if (f is null) { errors.Add($"{at}.fields: 不能有 null"); continue; }
                var fat = $"{at}.fields[{f.Code}]";
                CheckText(f.Label, $"{fat}.label", errors, p.FormatVersion);
                if (f.Options.Any(o => o is null)) errors.Add($"{fat}.options: 不能有 null");
                foreach (var o in f.Options.Where(o => o is not null)) CheckText(o.Label, $"{fat}.options.{o.Code}", errors, p.FormatVersion);
                CheckConfigKeys($"{at}.fields", f, p.FormatVersion, errors, refs);
                CheckExcludeFromAi(f, fat, errors, p.FormatVersion);
                // 規則和設計器在貢獻者區塊加欄位共用（ContributionFieldRules）
                var hasConfig = f.Config.ValueKind == JsonValueKind.Object;
                var shape = ContributionFieldRules.ShapeErrors(f.Type,
                    required: hasConfig && f.Config.TryGetProperty("required", out var req) && req.ValueKind == JsonValueKind.True,
                    detail: hasConfig && RelationOf(f.Config) == ReferenceRelation.Detail,
                    cascade: hasConfig && ConfigString(f.Config, "onDelete") == "cascade");
                foreach (var (path, message) in shape) errors.Add($"{fat}{path}: {message}");
            }
            foreach (var perm in c.Permissions.Where(x => x is null)) errors.Add($"{at}.permissions: 不能有 null");
            foreach (var a in c.FieldAccess.Where(x => x is null)) errors.Add($"{at}.fieldAccess: 不能有 null");
        }
    }

    private static bool IsFormulaResultType(TemplateField f) => FieldRules.IsFormulaResultType(ConfigString(f.Config, "resultType"));

    private static IEnumerable<TemplateField> FieldsOf(TemplateModule m) =>
        m.Blocks.Where(b => b is not null).SelectMany(b => b.Fields).Where(f => f is not null);

    // ---- 引用層 ----

    /// <summary>
    /// 套件模組（含主檔模組）的停用欄位被同模組啟用中的公式或規則引用：開啟時停用會被設計器的規則擋下，匯入時就擋，訊息和貢獻欄位相同（審查待決 8）。
    /// </summary>
    private static void InactiveFieldReferences(AppPackageData p, List<string> errors)
    {
        foreach (var m in p.Modules.Where(m => m is not null))
        {
            var fields = m.Blocks.SelectMany(b => b.Fields).Where(f => f is not null && f.Code is not null).ToList();
            foreach (var f in fields.Where(f => f.Active == false))
            {
                var user = fields.FirstOrDefault(g => g.Active != false && g.Code != f.Code && FormulaOf(g) is { } fx && FormulaCodes(fx).Contains(f.Code))?.Code
                    ?? (m.Rules.Any(r => r.Active && (r.Targets.Contains($"field:{f.Code}")
                        || ConditionLeaves(r.Condition).Any(l => LeafField(l) == f.Code || LeafFieldRef(l) == f.Code))) ? "rules" : null);
                if (user is not null) errors.Add($"modules[{m.Code}].fields[{f.Code}].active: 此欄位被公式或規則引用，不能停用（{user}）");
            }
        }
    }

    private static void V6References(AppPackageData p, HashSet<string> groupCodes, MasterScope scope, List<string> errors)
    {
        var modules = p.Modules.ToDictionary(m => m.Code, m => m);
        var seen = new HashSet<string>();
        InactiveFieldReferences(p, errors);
        for (var i = 0; i < p.Contributions.Count; i++)
        {
            var c = p.Contributions[i];
            var at = $"contributions[{i}]";
            if (scope.ModuleError(c.Master ?? "", c.Module ?? "") is { } prefix) { errors.Add($"{at}: {prefix}"); continue; }
            if (!seen.Add($"{c.Master}/{c.Module}")) errors.Add($"{at}: 對 {c.Master}/{c.Module} 的貢獻重複（同一個主檔模組至多一筆）");
            var definition = scope.Definition(c.Master!, c.Module!);
            if (definition is not null && definition.Extensible != true) errors.Add($"{at}: 主檔模組 {c.Master}/{c.Module} 不接受貢獻（沒有標 extensible）");
            var baseFields = definition is null ? [] : FieldsOf(definition).Select(f => f.Code).ToHashSet();
            var baseOptions = definition is null ? [] : FieldsOf(definition).SelectMany(f => f.Options).Select(o => o.Code).ToHashSet();

            var codes = new Dictionary<string, TemplateField>();
            var optionCodes = new HashSet<string>();
            foreach (var f in c.Fields)
            {
                var fat = $"{at}.fields[{f.Code}]";
                if (!Code().IsMatch(f.Code ?? "")) { errors.Add($"{fat}.code: 格式錯誤"); continue; }
                if (!codes.TryAdd(f.Code!, f)) errors.Add($"{fat}.code: 欄位代號在這個貢獻裡重複");
                if (f.Type == FieldType.Formula && !FieldRules.IsFormulaResultType(ConfigString(f.Config, "resultType")))
                    errors.Add($"{fat}.config.resultType: {FieldRules.ResultTypeError}");
                if (baseFields.Contains(f.Code!)) errors.Add($"{fat}.code: 與主檔 {c.Master} 的基本欄位代號相同");
                foreach (var o in f.Options)
                {
                    if (!OptionCodePattern().IsMatch(o.Code ?? "")) errors.Add($"{fat}: 選項代號 {o.Code} 格式錯誤");
                    else if (!optionCodes.Add(o.Code!)) errors.Add($"{fat}: 選項代號 {o.Code} 在這個貢獻裡重複");
                    else if (baseOptions.Contains(o.Code!)) errors.Add($"{fat}: 選項代號 {o.Code} 與主檔 {c.Master} 的基本選項代號相同");
                }
            }

            // 貢獻欄位的符號空間：本貢獻的欄位，加上主檔模組的基本欄位（有定義時）
            bool Local(string code) => codes.ContainsKey(code) || baseFields.Contains(code);
            // 公式算出的型別和 resultType 不符（#99）：範圍是本貢獻的欄位加主檔基本欄位（定義未知時只看本貢獻）
            var formulaScope = (definition is null ? [] : FieldsOf(definition).Where(g => g.Code is not null))
                .GroupBy(g => g.Code!).ToDictionary(g => g.Key, g => g.First());
            foreach (var (code, g) in codes) formulaScope[code] = g;
            foreach (var f in codes.Values.Where(f => f.Type == FieldType.Formula && IsFormulaResultType(f)))
                if (TemplateValidator.FormulaResultTypeMismatch(f, formulaScope) is { } mismatch)
                    errors.Add($"{at}.fields[{f.Code}].config.resultType: {mismatch}");
            foreach (var f in codes.Values)
                ContributionFieldReferences($"{at}.fields[{f.Code}]", c, f, modules, scope, definition is not null, Local, errors);

            // 停用的欄位被啟用中的公式引用：開啟時停用會被設計器的規則擋下，匯入時就擋，訊息照設計器（貢獻不收規則，只看公式）
            foreach (var f in codes.Values.Where(f => f.Active == false))
                if (codes.Values.FirstOrDefault(g => g.Active != false && g.Code != f.Code && FormulaOf(g) is { } fx && FormulaCodes(fx).Contains(f.Code)) is { } user)
                    errors.Add($"{at}.fields[{f.Code}].active: 此欄位被公式或規則引用，不能停用（{user.Code}）");

            foreach (var perm in c.Permissions)
            {
                if (!groupCodes.Contains(perm.Group ?? "")) errors.Add($"{at}.permissions: 群組 {perm.Group} 沒有在 groups 宣告");
                if (perm.Privileges is null) errors.Add($"{at}.permissions: 權限 {perm.Group} 缺少 privileges");
                if (perm.Scope is { } dataScope && !Enum.IsDefined(dataScope)) errors.Add($"{at}.permissions: 權限 {perm.Group} 的資料範圍不正確");
            }
            var seenAccess = new HashSet<string>();
            for (var j = 0; j < c.FieldAccess.Count; j++)
            {
                var a = c.FieldAccess[j];
                var aat = $"{at}.fieldAccess[{j}]";
                // 對象：本貢獻的欄位，或主檔模組的基本欄位（pb0，§4.3）；主檔定義未知時留給開啟時解析（對不上算 unbound）
                var code = MasterScope.Parse(a.Field) is { Tail: { } tail } s && s.App == c.Master && s.Module == c.Module ? tail : null;
                var own = code is not null && (codes.ContainsKey(code) || definition is null || baseFields.Contains(code));
                if (!own) errors.Add($"{aat}.field: 只能限制本貢獻自己的欄位或主檔的基本欄位（{c.Master}/{c.Module}.<欄位代號>），{a.Field} 不是");
                else if (a.Access == FieldAccess.Hidden && definition is not null && definition.TitleField == code)
                    errors.Add($"{aat}: 標題欄位不能是隱藏");
                else if (a.Access == FieldAccess.Hidden && definition is not null && Domain.Modules.TitleTemplate.Tokens(definition.TitleTemplate).Contains(code!))
                    errors.Add($"{aat}: 標題樣板用到的欄位不能是隱藏");
                if (!groupCodes.Contains(a.Group ?? "")) errors.Add($"{aat}.group: 群組 {a.Group} 沒有在 groups 宣告");
                if (!Enum.IsDefined(a.Access)) errors.Add($"{aat}.access: 必須是 hidden 或 readOnly");
                if (!seenAccess.Add($"{a.Field}|{a.Group}")) errors.Add($"{aat}: {a.Field} 對群組 {a.Group} 重複設定");
            }
        }
    }

    private static void ContributionFieldReferences(
        string at, AppContribution c, TemplateField f, Dictionary<string, TemplateModule> modules, MasterScope scope,
        bool masterKnown, Func<string, bool> local, List<string> errors)
    {
        var config = f.Config;
        if (config.ValueKind != JsonValueKind.Object) return;
        if (f.Type != FieldType.Formula && config.TryGetProperty("formula", out var fx) && fx.ValueKind != JsonValueKind.Null)
            errors.Add($"{at}: 只有公式欄位可以設定公式");
        if (config.TryGetProperty("rollup", out var rx) && rx.ValueKind != JsonValueKind.Null) errors.Add($"{at}: 貢獻欄位不能設定彙總");
        if (ConfigString(config, "parentDefaultField") is not null) errors.Add($"{at}: 貢獻欄位不能設定 parentDefaultField");

        // 公式只能引用主檔基本欄位與本貢獻的欄位；主檔定義未知時，不是本貢獻的代號無從判斷，留給開啟時解析
        if (FormulaOf(f) is { } formula)
            foreach (var code in FormulaCodes(formula).Distinct().Where(code => !local(code) && masterKnown))
                errors.Add($"{at}: {ContributionFieldRules.FormulaOutOfScope(code)}");

        if (config.TryGetProperty("defaultValue", out var dv) && IsOptionField(f) && dv.ValueKind == JsonValueKind.String
            && OptionReference().Match(dv.GetString()!) is { Success: true } om && f.Options.All(o => o.Code != om.Groups[1].Value))
            errors.Add($"{at}: 預設值引用了不存在的選項 {dv.GetString()}");

        if (f.Type != FieldType.Reference) return;
        if (ConfigObject(config, "refTarget") is not { } target) { errors.Add($"{at}: 參照欄位缺少 refTarget"); return; }
        var key = ConfigString(target, "key");
        var app = ConfigString(target, "app");
        string? targetModule = null;   // 帶值、守衛的來源模組：本套件模組代號，或主檔模組符號
        if (ConfigString(target, "kind") != ReferenceTarget.ModuleKind)
            errors.Add($"{at}: {ContributionFieldRules.TargetNotAllowed}");
        else if (app is null)
        {
            if (key is null || !modules.ContainsKey(key)) errors.Add($"{at}: 目標模組 {key} 不在積木包內");
            else targetModule = key;
            if (ContributionFieldRules.TargetError(ContributionFieldRules.Target.OwnModule, ConfigString(config, "onDelete") == "setNull") is { } own)
                errors.Add($"{at}{own.Path}: {own.Message}");
        }
        else if (!scope.Declares(app)) errors.Add($"{at}: {ContributionFieldRules.TargetNotAllowed}（{app} 不是）");
        else if (scope.ModuleError(app, key ?? "") is { } error) errors.Add($"{at}: {error}");
        else targetModule = $"{app}/{key}";
        if (targetModule is null) return;

        (TemplateField? Field, string? Error) SourceField(string? name)
        {
            if (name is null) return (null, "缺少欄位");
            if (targetModule.Contains('/'))
                return MasterScope.Parse(name) is { } s && $"{s.App}/{s.Module}" == targetModule
                    ? scope.Field(name)
                    : (null, $"{name} 必須是 {targetModule} 的欄位");
            return SplitQualified(name) is { } q && q.Module == targetModule
                && modules[targetModule].Blocks.SelectMany(b => b.Fields).FirstOrDefault(x => x.Code == q.Field) is { } hit
                ? (hit, null)
                : (null, $"{name} 必須是 {targetModule} 的欄位（<模組代號>.<欄位代號>）");
        }

        if (ConfigObject(config, "fill") is { } fill && fill.TryGetProperty("map", out var map) && map.ValueKind == JsonValueKind.Array)
            foreach (var entry in map.EnumerateArray())
            {
                if (SourceField(ConfigString(entry, "from")).Error is { } fromError) errors.Add($"{at}.fill.map: 來源欄位 {fromError}");
                var to = ConfigString(entry, "to");
                // 主檔定義未知時基本欄位無從比對，只擋得掉格式不對的代號
                var ok = to is not null && Code().IsMatch(to) && (local(to) || !masterKnown);
                if (!ok)
                    errors.Add($"{at}.fill.map: 目的欄位 {to} 必須是本貢獻或主檔 {c.Master}/{c.Module} 的欄位");
            }

        foreach (var (guard, suffix) in RefGuardsOf(config))
        {
            var gat = $"{at}.refGuard{suffix}";
            var isBool = RefGuardIsBoolean(guard, gat, errors);
            var (statusField, statusError) = SourceField(ConfigString(guard, "field"));
            if (statusError is not null) errors.Add($"{gat}.field: {statusError}");
            else if (statusField is not null && statusField.Type != (isBool ? FieldType.Boolean : FieldType.Enum))
                errors.Add($"{gat}.field: 必須是{(isBool ? "布林" : "下拉")}欄位");
            if (isBool) continue;
            if (!guard.TryGetProperty("in", out var allowed) || allowed.ValueKind != JsonValueKind.Array || allowed.GetArrayLength() == 0)
                errors.Add($"{gat}.in: 至少要列一個允許的狀態（選項代號）");
            else if (statusField is not null)
                foreach (var option in allowed.EnumerateArray())
                    if (option.ValueKind != JsonValueKind.String || statusField.Options.All(o => o.Code != option.GetString()))
                        errors.Add($"{gat}.in: {option} 不是 {ConfigString(guard, "field")} 的選項代號");
        }
    }

    /// <summary>
    /// 報表、事件、檢查的代號查表加上主檔符號（§4.4）：帶 / 的模組、欄位、選項交給 MasterScope，前綴或欄位錯誤記進 masterErrors；
    /// 其餘照原本的查表。主檔定義未知時欄位型別回 null（同整合的夥伴符號）。
    /// </summary>
    private static AppReportCodec.Lookups MasterLookups(
        MasterScope scope, List<string> masterErrors, Func<string, string?> module, Func<string, long?> field, Func<string, long?> option,
        Func<string, FieldType?> typeOf)
    {
        bool IsMaster(string symbol) => MasterScope.Parse(symbol) is { } s && scope.Declares(s.App);
        return new AppReportCodec.Lookups(
            code =>
            {
                if (code is null) return null;   // 檔案漏寫：交給呼叫端報「沒有的模組」
                if (!IsMaster(code)) return module(code);
                var s = MasterScope.Parse(code)!.Value;
                var error = s.Tail is not null ? $"{code} 不是主檔模組符號（<主檔 id>/<模組代號>）" : scope.ModuleError(s.App, s.Module);
                if (error is not null) { masterErrors.Add(error); return null; }
                return code;
            },
            name =>
            {
                if (name is null) return null;
                if (!IsMaster(name)) return field(name);
                if (scope.Field(name).Error is { } error) { masterErrors.Add(error); return null; }
                return 1;
            },
            name =>
            {
                if (!IsMaster(name)) return option(name);
                if (scope.OptionError(name) is { } error) { masterErrors.Add(error); return null; }
                return 1;
            },
            name => name is null ? null : IsMaster(name) ? scope.TypeOf(name) : typeOf(name));
    }

    [System.Text.RegularExpressions.GeneratedRegex(CodeFormats.OptionCode)]
    private static partial System.Text.RegularExpressions.Regex OptionCodePattern();

    /// <summary>
    /// 主檔符號 &lt;主檔 id&gt;/&lt;模組代號&gt;[.&lt;欄位或選項代號&gt;] 的解析範圍：requires.masters 宣告的主檔與模組、
    /// 本套件自己的貢獻；有主檔定義時再加上主檔的基本欄位與基本選項。別的應用程式的貢獻永遠看不到（§4.4）。
    /// </summary>
    internal sealed class MasterScope
    {
        private readonly Dictionary<string, HashSet<string>> required = [];
        private readonly IReadOnlyDictionary<string, AppPackageData>? known;
        private readonly Dictionary<string, AppContribution> own = [];

        public MasterScope(AppPackageData p, IReadOnlyDictionary<string, AppPackageData>? masters)
        {
            foreach (var r in p.Manifest.Requires.Masters.Where(r => r?.Id is not null)) required.TryAdd(r.Id, [.. r.Modules]);
            known = masters;
            foreach (var c in p.Contributions.Where(c => c?.Master is not null && c.Module is not null))
                own.TryAdd($"{c.Master}/{c.Module}", c);
        }

        /// <summary>只有整合宣告、沒有整份積木包時（#578）：參照目標不是夥伴的一律當成 requires.masters 列過的主檔。</summary>
        public MasterScope(IEnumerable<string> partners, IEnumerable<JsonElement?> targets)
        {
            var with = partners.ToHashSet(StringComparer.Ordinal);
            foreach (var t in targets.OfType<JsonElement>())
                if (ConfigString(t, "app") is { Length: > 0 } app && ConfigString(t, "key") is { Length: > 0 } key && !with.Contains(app))
                    (required.TryGetValue(app, out var modules) ? modules : required[app] = []).Add(key);
        }

        public bool Declares(string? app) => app is not null && required.ContainsKey(app);

        /// <summary>主檔 id 不在目錄時回 null（只能檢查前綴）。</summary>
        public TemplateModule? Definition(string app, string module) =>
            known is not null && known.TryGetValue(app, out var master) ? master.Modules.FirstOrDefault(m => m.Code == module) : null;

        public bool IsKnown(string app) => known is not null && known.ContainsKey(app);

        /// <summary>「主檔 id/模組代號」的前綴錯誤；沒錯回 null。</summary>
        public string? ModuleError(string app, string module)
        {
            if (!required.TryGetValue(app, out var modules)) return $"主檔 {app} 沒有列在 requires.masters";
            if (!modules.Contains(module)) return $"主檔模組 {app}/{module} 沒有列在 requires.masters 的 modules";
            if (IsKnown(app) && Definition(app, module) is null) return $"主檔 {app} 沒有模組 {module}";
            return null;
        }

        public AppContribution? Contribution(string app, string module) => own.GetValueOrDefault($"{app}/{module}");

        /// <summary>解析主檔欄位符號。Field 是 null 而 Error 也是 null 代表主檔不在目錄、只檢查了前綴。</summary>
        public (TemplateField? Field, string? Error) Field(string symbol)
        {
            if (Parse(symbol) is not { Tail: { } code } s) return (null, $"{symbol} 不是主檔欄位符號（<主檔 id>/<模組代號>.<欄位代號>）");
            if (ModuleError(s.App, s.Module) is { } error) return (null, error);
            if (Contribution(s.App, s.Module)?.Fields.FirstOrDefault(f => f?.Code == code) is { } mine) return (mine, null);
            if (Definition(s.App, s.Module) is { } def)
                return FieldsOf(def).FirstOrDefault(f => f.Code == code) is { } baseField
                    ? (baseField, null)
                    : (null, $"{symbol} 不是主檔 {s.App} 的基本欄位，也不是本積木包貢獻的欄位");
            return (null, null);
        }

        public string? OptionError(string symbol)
        {
            if (Parse(symbol) is not { Tail: { } code } s) return $"{symbol} 不是主檔選項符號（<主檔 id>/<模組代號>.<選項代號>）";
            if (ModuleError(s.App, s.Module) is { } error) return error;
            if (Contribution(s.App, s.Module)?.Fields.Any(f => f?.Options.Any(o => o?.Code == code) == true) == true) return null;
            if (Definition(s.App, s.Module) is { } def && !FieldsOf(def).Any(f => f.Options.Any(o => o.Code == code)))
                return $"{symbol} 不是主檔 {s.App} 的基本選項，也不是本積木包貢獻的選項";
            return null;
        }

        public FieldType? TypeOf(string symbol) => Field(symbol).Field?.Type;

        public static (string App, string Module, string? Tail)? Parse(string? symbol)
        {
            if (SplitPartner(symbol) is not { } sp) return null;
            var dot = sp.Remainder.IndexOf('.');
            return dot < 0 ? (sp.App, sp.Remainder, null) : (sp.App, sp.Remainder[..dot], sp.Remainder[(dot + 1)..]);
        }
    }
}
