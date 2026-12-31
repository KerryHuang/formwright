using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using static DynamicModules.Application.Dynamic.TemplateService.TemplateGraph;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 5 的整合（integrations）：只看套件就能判斷的檢查。夥伴的欄位與選項此時不一定已知，
// 這裡只檢查夥伴符號的前綴（應用程式 id 在 with、模組在該夥伴的 modules）；欄位層級在安裝時解析。
public static partial class AppPackageValidator
{
    // 技術限制，見設計 §10；整合數是政策 A16（DesignLimitErrors）
    public const int MaxPartners = 5, MaxIntegrationFields = 20;

    private static readonly HashSet<FieldType> IntegrationFieldTypes =
        [FieldType.Text, FieldType.Integer, FieldType.Decimal, FieldType.Date, FieldType.Reference];

    // 整合欄位的設定只收這幾個鍵：沒有公式、彙總、帶值、守衛、預設值，避免整合欄位牽動擁有者其他欄位；
    // relation 只收 lineTrace（格式 13，pb1 D-16），見 IntegrationFieldConfig
    private static readonly HashSet<string> IntegrationConfigKeys = new(StringComparer.Ordinal)
    {
        "required", "readOnly", "maxLength", "precision", "scale", "fullWidth", "showInList", "isFilterable", "isSortable", "refTarget", "onDelete",
        "relation", "linePick", "derive", "derivedFrom", "refGuard", "traceTotal", "formula", "resultType", "defaultChain", "rollup"
    };

    /// <summary>夥伴符號 &lt;應用程式 id&gt;/&lt;模組代號&gt;[.&lt;欄位或選項代號&gt;] 拆成 (id, 其餘)；不是夥伴符號回 null。</summary>
    public static (string App, string Remainder)? SplitPartner(string? symbol)
    {
        var slash = symbol?.IndexOf('/') ?? -1;
        return slash <= 0 || slash == symbol!.Length - 1 ? null : (symbol[..slash], symbol[(slash + 1)..]);
    }

    private static void IntegrationStructure(AppPackageData p, List<string> errors)
    {
        if (p.Integrations.Count > 0 && p.FormatVersion < 5) errors.Add("integrations: formatVersion 5 才支援 integrations");
    }

    private static void V5References(AppPackageData p, IntegrationOwner owner, MasterScope scope, List<string> errors,
        IReadOnlySet<string>? templateIds, Dictionary<string, MessageRef> refs)
    {
        if (p.Integrations.Count == 0) return;
        var workflowOf = p.Workflows.Where(w => w is not null && w.Module is not null).GroupBy(w => w.Module).ToDictionary(g => g.Key, g => g.First());
        var usedCodes = new HashSet<string>(p.Events.Select(e => e.Code).Concat(p.Checks.Select(c => c.Code)));
        // 整合轉換的代碼與套件內、其他整合內的轉換一起比重複（D-15）；套件內自己的重複由 V3 報
        var conversionCodes = p.Conversions.Where(c => c?.Code is not null).Select(c => c.Code).ToHashSet();
        var integrationCodes = new HashSet<string>();

        for (var i = 0; i < p.Integrations.Count; i++)
        {
            var g = p.Integrations[i];
            var at = $"integrations[{i}]";
            if (g is null) { errors.Add($"{at}: 不能是 null"); continue; }
            if (!Code().IsMatch(g.Code ?? "")) errors.Add($"{at}.code: 格式錯誤");
            else if (!integrationCodes.Add(g.Code!)) errors.Add($"{at}.code: 整合代號重複 {g.Code}");
            CheckText(g.Name, $"{at}.name", errors, p.FormatVersion);
            if (g.OnPartnerClosed is not (null or "skip" or "block")) errors.Add($"{at}.onPartnerClosed: 必須是 skip 或 block");

            // ---- with ----
            if (g.With.Count is 0 or > MaxPartners) errors.Add($"{at}.with: 夥伴要 1 到 {MaxPartners} 個");
            var partners = new Dictionary<string, HashSet<string>>();
            foreach (var w in g.With)
            {
                if (w is null || !AppId().IsMatch(w.Id ?? "")) { errors.Add($"{at}.with: 夥伴 id 格式錯誤"); continue; }
                if (w.Id == p.Manifest.Id) errors.Add($"{at}.with: 不能以自己為夥伴");
                if (templateIds?.Contains(w.Id!) == true) Keyed(errors, refs, MessageText.AppPartnerIsTemplate, i, w.Id!);
                if (w.Modules.Count == 0 || w.Modules.Any(m => !AppId().IsMatch(m ?? ""))) errors.Add($"{at}.with[{w.Id}].modules: 至少要有一個模組代號，且格式正確");
                if (!partners.TryAdd(w.Id!, [.. w.Modules])) errors.Add($"{at}.with: 夥伴 {w.Id} 重複");
            }

            // ---- fields ----
            if (g.Fields.Count > MaxIntegrationFields) errors.Add($"{at}.fields: 最多 {MaxIntegrationFields} 個");
            var ownFields = new Dictionary<string, FieldType>();
            foreach (var f in g.Fields)
            {
                if (f is null) { errors.Add($"{at}.fields: 不能有 null"); continue; }
                var fat = $"{at}.fields[{f.Module}.{f.Code}]";
                if (!owner.HasModule(f.Module)) { errors.Add($"{fat}: 擁有者模組 {f.Module} 不在積木包內"); continue; }
                if (!owner.HasBlock(f.Module, f.Block)) errors.Add($"{fat}.block: 區塊 {f.Block} 不在模組 {f.Module}");
                if (!Code().IsMatch(f.Code ?? "")) errors.Add($"{fat}.code: 格式錯誤");
                else if (owner.Fields.ContainsKey(Qualify(f.Module, f.Code)) || ownFields.ContainsKey(Qualify(f.Module, f.Code)))
                    errors.Add($"{fat}.code: 與模組既有欄位重複");
                else ownFields[Qualify(f.Module, f.Code)] = f.Type;
                CheckText(f.Label, $"{fat}.label", errors, p.FormatVersion);
                if (!IntegrationFieldTypes.Contains(f.Type) && !(f.Type == FieldType.Formula && p.FormatVersion >= AllocationFormatVersion)
                    && !(f.Type == FieldType.Boolean && p.FormatVersion >= SubLineFormatVersion) && !IntegrationRollupAllowed(f, p.FormatVersion))
                    errors.Add($"{fat}.type: 整合欄位只能是文字、整數、小數、日期或參照（格式 21 起可為公式、格式 22 起可為布林、格式 40 起可為彙總）");
                IntegrationFieldConfig(fat, f, partners, scope, errors, p.FormatVersion, refs);
                IntegrationRollup(fat, f, owner, g.Fields.TakeWhile(x => !ReferenceEquals(x, f)), errors);
            }
            if (g.BlockWhenSet is { } guarded)
            {
                if (p.FormatVersion < ReturnFormatVersion) errors.Add($"{at}.blockWhenSet: formatVersion {ReturnFormatVersion} 才支援 blockWhenSet");
                if (guarded.Count == 0 || guarded.Any(x => !ownFields.ContainsKey(x ?? "")))
                    errors.Add($"{at}.blockWhenSet: 至少列一個，且都要是本整合新增的欄位（<模組>.<欄位>）");
            }
            IntegrationDefaultChains(g, at, owner, ownFields, partners, scope, errors);
            IntegrationConversions(g, at, owner, ownFields, partners, conversionCodes, p.FormatVersion, errors);
            IntegrationTraceTotals(g, at, owner, partners, workflowOf, p.FormatVersion, errors, refs);

            // ---- events、checks：符號空間 = 擁有者（含本整合新增的欄位）+ 夥伴符號 ----
            var typeOf = (string name) => ownFields.TryGetValue(name, out var t) ? t : owner.TypeOf(name);
            var partnerErrors = new List<string>();
            void CheckPartnerModule(string module)
            {
                if (SplitPartner(module) is not { } sp) return;
                if (!partners.TryGetValue(sp.App, out var allowed)) partnerErrors.Add($"夥伴 {sp.App} 沒有在 with 宣告");
                else if (!allowed.Contains(sp.Remainder.Split('.')[0])) partnerErrors.Add($"夥伴模組 {sp.Remainder.Split('.')[0]} 沒有列在 with[{sp.App}].modules");
            }
            // 主檔符號（requires.masters）先交給 MasterScope；其餘帶 / 的才是夥伴符號
            var lookups = MasterLookups(scope, partnerErrors,
                code =>
                {
                    if (SplitPartner(code) is not null) { CheckPartnerModule(code); return code; }
                    return owner.HasModule(code) ? code : null;
                },
                name =>
                {
                    if (SplitPartner(name) is not null) { CheckPartnerModule(name); return 1; }
                    return owner.HasField(name) || ownFields.ContainsKey(name) ? 1 : null;
                },
                name =>
                {
                    if (SplitPartner(name) is not null) { CheckPartnerModule(name); return 1; }
                    return owner.HasOption(name) ? 1 : null;
                },
                typeOf);

            foreach (var e in g.Events)
            {
                var eat = $"{at}.events[{e?.Code}]";
                if (e is null) { errors.Add($"{at}.events: 不能有 null"); continue; }
                if (!AppId().IsMatch(e.Code ?? "")) errors.Add($"{eat}.code: 格式錯誤");
                else if (!usedCodes.Add(e.Code!)) errors.Add($"{eat}.code: 事件代號與積木包內其他事件或檢查重複");
                CheckText(e.Name, $"{eat}.name", errors, p.FormatVersion);
                if (e.Trigger is null || e.Effects.Count == 0) { errors.Add($"{eat}: 缺少觸發設定或效果"); continue; }
                // 夥伴觸發事件（格式 17，§4.10）：來源寫夥伴符號，模組要列在 with；版本與效果限制在 Format17Structure
                var partnerSource = SplitPartner(e.Source) is not null && p.FormatVersion >= PartnerEventFormatVersion;
                if (partnerSource) CheckPartnerModule(e.Source!);
                else if (!owner.HasModule(e.Source)) { errors.Add($"{eat}.source: 事件的來源必須是擁有者的模組"); continue; }
                if (e.Effects.Any(x => x is null || x.Kind == "custom")) { errors.Add($"{eat}.effects: 不收自訂效果，也不能有 null"); continue; }
                if (NullItemErrors(e, eat) is { Count: > 0 } nullItems) { errors.AddRange(nullItems); continue; }
                IntegrationEventEssentials(e, eat, errors);
                if (!partnerSource && owner.Seen && e.Trigger.On == "transition" && !workflowOf.ContainsKey(e.Source!)) errors.Add($"{eat}.trigger: 來源模組 {e.Source} 沒有狀態機");
                foreach (var w in e.Trigger.Watch ?? [])
                    if (partnerSource ? !(w ?? "").StartsWith(e.Source + ".", StringComparison.Ordinal)
                        : !(owner.HasField(w) || ownFields.ContainsKey(w ?? "")) || SplitQualified(w!)!.Value.Module != e.Source)
                        errors.Add($"{eat}.trigger.watch: {w} 必須是來源模組 {e.Source} 的欄位");
                foreach (var error in AppEffectsCodec.ToInput(e, lookups).Errors) errors.Add($"{eat}: {error}");
            }
            foreach (var c in g.Checks)
            {
                var cat = $"{at}.checks[{c?.Code}]";
                if (c is null) { errors.Add($"{at}.checks: 不能有 null"); continue; }
                if (!AppId().IsMatch(c.Code ?? "")) errors.Add($"{cat}.code: 格式錯誤");
                else if (!usedCodes.Add(c.Code!)) errors.Add($"{cat}.code: 檢查代號與積木包內其他事件或檢查重複");
                CheckText(c.Name, $"{cat}.name", errors, p.FormatVersion);
                if (c.Assert?.Limit is null) { errors.Add($"{cat}.assert: 缺少上限設定"); continue; }
                // 建檢查時一定擋（CheckValidator）；沒有字數上限，長的照收
                if (c.Message?.HasText(I18nText.FallbackLocale) != true) errors.Add($"{cat}.message: {I18nText.FallbackLocale} 為必填");
                if (!owner.HasModule(c.Module)) { errors.Add($"{cat}.module: 檢查的模組必須是擁有者的模組"); continue; }
                foreach (var error in AppEffectsCodec.ToInput(c, lookups).Errors) errors.Add($"{cat}: {error}");
            }
            foreach (var error in partnerErrors.Distinct()) errors.Add($"{at}: {error}");
        }

        // 沖銷的 ofEvent 必須是同一個整合或套件內的事件
        // null 的整合與事件上面已報錯，這裡略過（否則丟例外變 500）
        var allEventCodes = p.Events.Select(e => e.Code)
            .Concat(p.Integrations.Where(g => g is not null).SelectMany(g => g.Events.Where(e => e is not null).Select(e => e.Code))).ToHashSet();
        foreach (var g in p.Integrations.Where(g => g is not null))
            foreach (var e in g.Events.Where(e => e is not null))
                foreach (var fx in e.Effects.Where(x => x is { Kind: "reverse" }))
                    if (owner.Seen ? !allEventCodes.Contains(fx.OfEvent ?? "") : string.IsNullOrWhiteSpace(fx.OfEvent)) errors.Add($"integrations[{g.Code}].events[{e.Code}]: 沖銷的事件 {fx.OfEvent} 不在積木包內");
    }

    /// <summary>
    /// 自動動作缺了就建不起來的內容（EventValidator 一定擋）：觸發種類、狀態轉移的 to，與每個效果的代碼、種類、目標。
    /// 匯入就擋，存著的宣告少了它們也不可信——少了 to，入口守衛會把每一次轉移都判成沒有觸發（#578）。
    /// </summary>
    private static void IntegrationEventEssentials(AppEvent e, string at, List<string> errors)
    {
        if (e.Trigger.On is not ("create" or "update" or "transition" or EventTrigger.ActionOn or EventTrigger.ScheduleOn))
            errors.Add($"{at}.trigger.on: 必須是 create、update、transition、action 或 schedule");
        if (e.Trigger.On == "transition" && string.IsNullOrWhiteSpace(e.Trigger.To)) errors.Add($"{at}.trigger.to: 狀態轉移觸發必須指定目標狀態");
        if (e.Trigger.From?.Any(string.IsNullOrWhiteSpace) == true) errors.Add($"{at}.trigger.from: 狀態代號不能是空白");
        foreach (var fx in e.Effects)
        {
            if (string.IsNullOrWhiteSpace(fx.Code)) errors.Add($"{at}.effects: 效果缺少代碼");
            if (fx.Kind is not ("create" or "update" or "reverse" or EventEffect.ClaimKind or EventEffect.ReleaseKind))
                errors.Add($"{at}.effects[{fx.Code}].kind: 必須是 create、update、reverse、claim 或 release");
            if (string.IsNullOrWhiteSpace(fx.Target)) errors.Add($"{at}.effects[{fx.Code}].target: 缺少目標模組");
        }
    }

    /// <summary>
    /// 格式 21（s2g4 ⚠️2，設計 §15.3 D-50）：整合欄位可以是履約欄位（traceTotal，只收 manual 與 accepts，整數或小數、唯讀）或公式（formula、resultType，
    /// 只引用同模組的欄位，含同一個整合新增的）。夥伴關閉時隨整合停用，不牽動擁有者其他欄位。
    /// </summary>
    private static void IntegrationComputed(string at, AppIntegrationField f, List<string> errors, int formatVersion)
    {
        if (f.Config.ValueKind != JsonValueKind.Object) return;
        var traceTotal = ConfigObject(f.Config, "traceTotal");
        var formula = ConfigString(f.Config, "formula");
        if ((traceTotal is not null || formula is not null || f.Config.TryGetProperty("resultType", out _)) && formatVersion < AllocationFormatVersion)
        {
            errors.Add($"{at}: 整合欄位的 traceTotal、formula 要 formatVersion {AllocationFormatVersion}");
            return;
        }
        if (traceTotal is { } tt)
        {
            if (f.Type is not (FieldType.Integer or FieldType.Decimal) || !(f.Config.TryGetProperty("readOnly", out var ro) && ro.ValueKind == JsonValueKind.True))
                errors.Add($"{at}: 整合的履約欄位要是唯讀的整數或小數");
            if (tt.TryGetProperty("max", out _) || tt.TryGetProperty("min", out _))
                errors.Add($"{at}: 整合的履約欄位不收 traceTotal.max、traceTotal.min");
            TraceTotalShape($"{at}.config.traceTotal", tt, errors);
        }
        if (f.Type == FieldType.Formula && string.IsNullOrWhiteSpace(formula)) errors.Add($"{at}: 公式欄位要有 config.formula");
        if (formula is not null && f.Type != FieldType.Formula) errors.Add($"{at}: config.formula 只能用在公式欄位");
    }

    /// <summary>
    /// 格式 22（s2g5 T-G50）：整合欄位的帶值鏈。ref 是擁有者同模組的參照欄位（含同一個整合新增的）；field 是擁有者欄位、
    /// 夥伴符號（要列在 with）或主檔符號（requires.masters）。型別相符與欄位是否啟用在安裝時由新增欄位的驗證判斷，不符整合不啟用。
    /// </summary>
    private static void IntegrationDefaultChains(AppIntegrationDecl g, string at, IntegrationOwner owner,
        Dictionary<string, FieldType> ownFields, Dictionary<string, HashSet<string>> partners, MasterScope scope, List<string> errors)
    {
        foreach (var f in g.Fields.Where(f => f is not null && f.Config.ValueKind == JsonValueKind.Object))
        {
            if (ConfigArray(f.Config, "defaultChain") is not { } chain) continue;
            var fat = $"{at}.fields[{f.Module}.{f.Code}].config.defaultChain";
            foreach (var link in chain.EnumerateArray().Where(l => l.ValueKind == JsonValueKind.Object))
            {
                if (link.TryGetProperty("onCreateOnly", out var createOnly) && createOnly.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    errors.Add($"{fat}: onCreateOnly 要是布林");
                if (ConfigString(link, "flagged") is { } flagged)
                {
                    // 目標模組的布林欄位：符號要在參照目標模組內（<積木包 id>/<模組>.<欄位>）；是不是布林由安裝時建欄規則驗
                    var target = f.Config.TryGetProperty("refTarget", out var rt) && rt.ValueKind == JsonValueKind.Object ? rt : (JsonElement?)null;
                    var prefix = target is { } t && ConfigString(t, "app") is { } a && ConfigString(t, "key") is { } k ? $"{a}/{k}." : null;
                    if (prefix is null || !flagged.StartsWith(prefix, StringComparison.Ordinal) || flagged.Length == prefix.Length)
                        errors.Add($"{fat}: flagged 要是參照目標模組的欄位（{prefix ?? "<積木包 id>/<模組>."}<欄位>）");
                    if (link.EnumerateObject().Any(x => x.Name is not ("flagged" or "onCreateOnly")))
                        errors.Add($"{fat}: flagged 層只能寫 flagged（可加 onCreateOnly）");
                    continue;
                }
                if (ConfigString(link, "ref") is { } r && !r.StartsWith("$parent.", StringComparison.Ordinal))
                {
                    var name = Qualify(f.Module, r);
                    var isRef = owner.Fields.TryGetValue(name, out var def) ? def.Type == FieldType.Reference
                        : ownFields.TryGetValue(name, out var mine) ? mine == FieldType.Reference : !owner.Seen && owner.HasField(name);
                    if (!isRef) errors.Add($"{fat}: ref {r} 必須是 {f.Module} 的參照欄位");
                }
                if (ConfigString(link, "field") is not { } source) continue;
                if (SplitPartner(source) is { } sp)
                {
                    var module = sp.Remainder.Split('.')[0];
                    var ok = partners.TryGetValue(sp.App, out var allowed) ? allowed.Contains(module) : scope.Declares(sp.App);
                    if (!ok) errors.Add($"{fat}: field {source} 的應用程式或模組沒有列在 with 或 requires.masters");
                }
                else if (!owner.HasField(source) && !ownFields.ContainsKey(source)) errors.Add($"{fat}: field {source} 不在積木包內");
            }
        }
    }

    private static void IntegrationFieldConfig(
        string at, AppIntegrationField f, Dictionary<string, HashSet<string>> partners, MasterScope scope, List<string> errors, int formatVersion,
        Dictionary<string, MessageRef> refs)
    {
        if (f.Config.ValueKind != JsonValueKind.Object)
        {
            if (f.Type == FieldType.Reference) errors.Add($"{at}: 參照欄位缺少 refTarget");
            return;
        }
        foreach (var prop in f.Config.EnumerateObject())
        {
            if (!IntegrationConfigKeys.Contains(prop.Name)) errors.Add($"{at}: 整合欄位的 config 不收 \"{prop.Name}\"");
            else if (prop.Name == "required" && prop.Value.ValueKind == JsonValueKind.True)
                errors.Add($"{at}: 整合欄位不得必填（夥伴關閉後擁有者的表單會存不了）");
            else if (prop.Name == "refTarget" && prop.Value.ValueKind == JsonValueKind.Object)
                foreach (var inner in prop.Value.EnumerateObject().Where(x => !RefTargetKeys.Contains(x.Name)))
                    errors.Add($"{at}: config.refTarget 不認得 \"{inner.Name}\"");
        }
        if (f.Config.TryGetProperty("relation", out _)) IntegrationLineTrace(at, f, partners, errors, formatVersion);
        IntegrationComputed(at, f, errors, formatVersion);
        IntegrationLinePick(at, f, partners, errors, formatVersion, refs);
        IntegrationDerivedFrom(at, f, errors, formatVersion);
        IntegrationRefGuard(at, f, errors, formatVersion);
        if (f.Config.TryGetProperty("defaultChain", out var chain))
        {
            if (formatVersion < SubLineFormatVersion) errors.Add($"{at}: 整合欄位的 defaultChain 要 formatVersion {SubLineFormatVersion}");
            else
            {
                ToleranceShape(at, "defaultChain", chain, errors);
                if (chain.ValueKind == JsonValueKind.Array && chain.EnumerateArray().Any(l => l.ValueKind == JsonValueKind.Object
                        && (l.TryGetProperty("lookup", out _) || (ConfigString(l, "ref") ?? "").StartsWith("$parent.", StringComparison.Ordinal))))
                    errors.Add($"{at}: 整合欄位的 defaultChain 每一層只收本模組參照欄位的 ref 與 field（不收 lookup、$parent）");
            }
        }
        if (f.Type != FieldType.Reference) return;
        var target = ConfigObject(f.Config, "refTarget");
        if (target is null) { errors.Add($"{at}: 參照欄位缺少 refTarget"); return; }
        var app = ConfigString(target.Value, "app");
        var key = ConfigString(target.Value, "key");
        if (ConfigString(target.Value, "kind") != ReferenceTarget.ModuleKind || app is null)
            errors.Add($"{at}: 整合的參照欄位必須指向夥伴應用程式的模組（refTarget 要有 kind = module 與 app）");
        else if (!partners.ContainsKey(app) && scope.Declares(app))
        {
            // 也可以指向 requires.masters 的主檔模組（§10），with 不必列主檔
            if (scope.ModuleError(app, key ?? "") is { } error) errors.Add($"{at}: {error}");
        }
        else if (!partners.TryGetValue(app, out var modulesOfPartner) || key is null || !modulesOfPartner.Contains(key))
            errors.Add($"{at}: 夥伴模組 {app}/{key} 沒有列在 with");
    }
}
