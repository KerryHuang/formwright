using System.Text.Json;
using System.Text.RegularExpressions;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.ModuleService.Data;
using DynamicModules.Application.Dynamic.TemplateService;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Text;
using DynamicModules.Domain.ValueObjects;
using static DynamicModules.Application.Dynamic.TemplateService.TemplateGraph;

namespace DynamicModules.Application.Dynamic.AppService;

/// <summary>
/// <see cref="ErrorRefs"/> 與 <see cref="Errors"/> 同序同長：有鍵的錯誤是 <see cref="MessageRef.Of"/>（回給使用者時依請求語系解析），其餘是字面值。
/// </summary>
public record AppValidation(IReadOnlyList<string> Errors, IReadOnlyList<string> Warnings)
{
    public IReadOnlyList<MessageRef> ErrorRefs { get; init; } = Errors.Select(MessageRef.Literal).ToList();
}

/// <summary>設計上限（政策 A16）的全系統生效值；<see cref="MaxModules"/> 也管 workflows 數。</summary>
public sealed record DesignLimits(int MaxGroups, int MaxModules, int MaxFieldsPerModule, int MaxOptionsPerField,
    int MaxRulesPerModule, int MaxViewsPerModule, int MaxIntegrations, int MaxApprovalFlows);

/// <summary>
/// v2 套件的結構層與引用層（純函式，啟動、匯入、開啟共用）。前一層有錯就不跑下一層。
/// 模組內部的檢查（代號、公式、彙總、規則、循環）交給既有的 TemplateValidator，經 AppPackageAdapter 轉接。
/// 錯誤格式「{位置}: {原因}」，模組內的位置沿用「{模組代號}.{欄位代號}」。
/// </summary>
public static partial class AppPackageValidator
{
    // 技術限制，見設計 §10（保護套件解析）；群組、模組、欄位、選項、規則、檢視、整合、簽核流程數是政策 A16，由 DesignLimitErrors 檢查
    public const int MaxConversions = 50, MaxReports = 50, MaxPrintTemplates = 100;
    public const int MaxAccessEntries = 2000;

    [GeneratedRegex(CodeFormats.MemberCode)]
    private static partial Regex Code();

    [GeneratedRegex(ModuleRules.ModuleKeyPattern)]
    private static partial Regex AppId();

    [GeneratedRegex(@"^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$")]
    private static partial Regex SemVer();

    private static readonly HashSet<string> ConfigKeys = new(StringComparer.Ordinal)
    {
        "required", "readOnly", "maxLength", "precision", "scale", "defaultValue", "defaultToday", "parentDefaultField",
        "fullWidth", "showInList", "isFilterable", "isSortable", "formula", "resultType", "format", "refTarget", "onDelete",
        "relation", "scope", "rollup", "fill", "refGuard", "parentFilter", "traceTotal", "toleranceField", "defaultChain", "lockWhenReferenced", "lookup", "scaleFrom", "perUnitOf", "derive", "linePick", "fromUser", "pattern", "editableAfterBooking"
    };

    private static readonly HashSet<string> RefTargetKeys = new(StringComparer.Ordinal) { "kind", "key", "app" };
    private static readonly HashSet<string> FillKeys = new(StringComparer.Ordinal) { "mode", "map" };
    private static readonly HashSet<string> RefGuardKeys = new(StringComparer.Ordinal) { "field", "in", "eq" };
    private static readonly HashSet<string> ParentFilterKeys = new(StringComparer.Ordinal) { "sourceField", "targetField", "scope" };
    private static readonly HashSet<string> FillMapKeys = new(StringComparer.Ordinal) { "from", "to", "convert" };
    private static readonly HashSet<string> RollupKeys = new(StringComparer.Ordinal) { "sourceField", "function", "aggregateField", "condition" };

    /// <param name="masters">已知的主檔套件（id → 套件），給了才做主檔欄位層級的檢查（目錄層、匯入）；
    /// 沒給時主檔符號只檢查前綴（主檔 id 與模組在 requires.masters）。</param>
    /// <param name="templateIds">已知的範本套件 id，給了才檢查 requires.apps 與整合夥伴不得是範本（V4、V5）。</param>
    public static AppValidation Validate(AppPackageData p, IReadOnlyDictionary<string, AppPackageData>? masters = null, IReadOnlySet<string>? templateIds = null) =>
        Check(p, masters, templateIds, declarationOnly: false);

    /// <param name="declarationOnly">讀回存著的整合宣告（<see cref="DeclarationError"/>）：積木包裡只有那個整合，擁有者的內容看不到。</param>
    private static AppValidation Check(AppPackageData p, IReadOnlyDictionary<string, AppPackageData>? masters, IReadOnlySet<string>? templateIds, bool declarationOnly)
    {
        var warnings = new List<string>();
        var refs = new Dictionary<string, MessageRef>(StringComparer.Ordinal);
        // 結構層會直接走訪模組、區塊、欄位，模組段要先掃；其餘清單的 null 由結構層逐段報
        var errors = NullsInLists(p.Modules, "modules");
        // 模組與欄位代號是後面各層查表的鍵，缺了或重複時查不了表，先單獨報（#551）
        if (errors.Count == 0) errors = CodeErrors(p);
        if (errors.Count == 0)
        {
            errors = Structure(p, refs, declarationOnly);
            // 結構層沒提到 null 時補掃：它可能漏看，也可能報成別的原因（例：群組「」不存在），真正的原因放最前面
            if (!errors.Any(e => e.Contains("null"))) errors.InsertRange(0, NullsInLists(p, ""));
        }
        if (errors.Count > 0) return new AppValidation(errors, warnings) { ErrorRefs = RefsOf(errors, refs) };
        errors = References(p, warnings, masters, templateIds, refs, declarationOnly);
        return new AppValidation(errors, warnings) { ErrorRefs = RefsOf(errors, refs) };
    }

    /// <summary>缺少或重複的模組代號、欄位代號，以及沒寫模組的流程；用詞和範本驗證相同。先報，後面的檢查才不會報成別的原因。</summary>
    private static List<string> CodeErrors(AppPackageData p)
    {
        var modules = p.Modules;
        var errors = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < modules.Count; i++)
        {
            var m = modules[i];
            if (m.Code is null) errors.Add($"modules[{i}].code: 缺少代號");
            else if (!seen.Add(m.Code)) errors.Add($"{m.Code}: 模組代號重複");
            var fields = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (f, at) in m.Blocks.SelectMany((b, j) => b.Fields.Select((f, k) => (f, $"blocks[{j}].fields[{k}]"))))
                if (f.Code is null) errors.Add($"{m.Code ?? $"modules[{i}]"}.{at}.code: 缺少代號");
                else if (!fields.Add(f.Code)) errors.Add($"{m.Code ?? $"modules[{i}]"}.{f.Code}: 欄位代號重複");
        }
        for (var i = 0; i < p.Workflows.Count; i++)
            if (p.Workflows[i] is { Module: null }) errors.Add($"workflows[{i}].module: 缺少模組代號");
        return errors;
    }

    /// <summary>有鍵的錯誤：<paramref name="errors"/> 放繁中（log、例外與既有斷言用），<paramref name="refs"/> 記同一句對應的鍵與參數。</summary>
    private static void Keyed(List<string> errors, Dictionary<string, MessageRef> refs, string key, params object[] args)
    {
        var r = MessageRef.Of(key, args);
        var text = r.Resolve(I18nText.FallbackLocale);
        errors.Add(text);
        refs[text] = r;
    }

    private static List<MessageRef> RefsOf(IReadOnlyList<string> errors, Dictionary<string, MessageRef> refs) =>
        errors.Select(e => refs.TryGetValue(e, out var r) ? r : MessageRef.Literal(e)).ToList();

    /// <summary>
    /// 設計上限（政策 A16）的套件數量檢查：上限由呼叫端從政策讀出後傳入（靜態的 Validate 在啟動時也會跑，那時不能讀資料庫），
    /// 匯入、開啟、主檔合併共用，同 TaskRuleLimitErrors。null 項略過，結構層已報錯。
    /// </summary>
    public static IReadOnlyList<string> DesignLimitErrors(AppPackageData p, DesignLimits l)
    {
        var errors = new List<string>();
        if (p.Groups.Count > l.MaxGroups) errors.Add($"groups: 最多 {l.MaxGroups} 個");
        if (p.Modules.Count > l.MaxModules) errors.Add($"modules: 最多 {l.MaxModules} 個");
        if (p.Workflows.Count > l.MaxModules) errors.Add($"workflows: 最多 {l.MaxModules} 個");
        if (p.Integrations.Count > l.MaxIntegrations) errors.Add($"integrations: 最多 {l.MaxIntegrations} 個");
        if (p.ApprovalFlows.Count > l.MaxApprovalFlows) errors.Add($"approvalFlows: 最多 {l.MaxApprovalFlows} 個");
        errors.AddRange(PerModuleLimitErrors(p.Modules, l));
        for (var i = 0; i < p.Contributions.Count; i++)
        {
            if (p.Contributions[i] is not { } c) continue;
            foreach (var f in c.Fields.Where(f => f is not null && f.Options.Count > l.MaxOptionsPerField))
                errors.Add($"contributions[{i}].fields[{f.Code}]: 選項最多 {l.MaxOptionsPerField} 個");
        }
        return errors;
    }

    /// <summary>
    /// 只有模組段的設計上限（AI 整份定義，mcp3 設計 §7.2、T-05）：模組數加上每個模組的欄位、規則、檢視、選項數，和套件同一份檢查與訊息。
    /// </summary>
    public static IReadOnlyList<string> ModuleLimitErrors(IReadOnlyList<TemplateModule> modules, DesignLimits l)
    {
        var errors = new List<string>();
        if (modules.Count > l.MaxModules) errors.Add($"modules: 最多 {l.MaxModules} 個");
        errors.AddRange(PerModuleLimitErrors(modules, l));
        return errors;
    }

    private static IEnumerable<string> PerModuleLimitErrors(IEnumerable<TemplateModule> modules, DesignLimits l)
    {
        foreach (var mod in modules.Where(x => x is not null))
        {
            var at = mod.Code ?? "?";
            var fields = mod.Blocks.Where(b => b is not null).SelectMany(b => b.Fields).Where(f => f is not null).ToList();
            if (fields.Count > l.MaxFieldsPerModule) yield return $"{at}: 欄位最多 {l.MaxFieldsPerModule} 個";
            if (mod.Rules.Count > l.MaxRulesPerModule) yield return $"{at}: 規則最多 {l.MaxRulesPerModule} 條";
            if (mod.Views.Count > l.MaxViewsPerModule) yield return $"{at}: 檢視最多 {l.MaxViewsPerModule} 個";
            foreach (var f in fields.Where(f => f.Options.Count > l.MaxOptionsPerField))
                yield return $"{at}.{f.Code}: 選項最多 {l.MaxOptionsPerField} 個";
        }
    }

    // ---- 結構層 ----

    private static List<string> Structure(AppPackageData p, Dictionary<string, MessageRef> refs, bool declarationOnly)
    {
        var errors = new List<string>();
        if (p.Format != AppPackageData.FormatName) errors.Add($"format: 必須是 \"{AppPackageData.FormatName}\"");
        if (p.FormatVersion is < AppPackageData.MinFormatVersion or > AppPackageData.CurrentFormatVersion)
            errors.Add($"formatVersion: 必須是 {AppPackageData.MinFormatVersion} 或 {AppPackageData.CurrentFormatVersion}");
        foreach (var section in p.UnsupportedSections()) errors.Add($"{section}: 此版本不支援 {section}");
        // 格式 2 的讀取器對這幾個 section 一律 fail-closed：靜默略過 workflows 會讓客戶開出缺了控管的單據流程
        if (p.FormatVersion < 3)
        {
            if (p.Workflows.Count > 0) errors.Add("workflows: formatVersion 3 才支援 workflows");
            if (p.Conversions.Count > 0) errors.Add("conversions: formatVersion 3 才支援 conversions");
            if (p.Reports.Count > 0) errors.Add("reports: formatVersion 3 才支援 reports");
            if (p.PrintTemplates.Count > 0) errors.Add("printTemplates: formatVersion 3 才支援 printTemplates");
        }
        if (p.FormatVersion < 4)
        {
            if (p.Events.Count > 0) errors.Add("events: formatVersion 4 才支援 events");
            if (p.Checks.Count > 0) errors.Add("checks: formatVersion 4 才支援 checks");
            if (p.Ledgers.Count > 0) errors.Add("ledgers: formatVersion 4 才支援 ledgers");
        }
        IntegrationStructure(p, errors);
        Format6Structure(p, errors, refs);
        Format7Structure(p, errors);
        Format8Structure(p, errors);
        Format13Structure(p, errors, refs);
        Format14Structure(p, errors);
        Format15Structure(p, errors, refs);
        Format18Structure(p, errors, refs, declarationOnly);
        Format19Structure(p, errors, refs);
        Format20Structure(p, errors, refs, declarationOnly);
        Format21Structure(p, errors);
        Format22Structure(p, errors);
        FeedStructure(p, errors);
        PeriodLockStructure(p, errors);
        if (p.Events.Count > MaxEvents) errors.Add($"events: 最多 {MaxEvents} 個");
        if (p.Checks.Count > MaxChecks) errors.Add($"checks: 最多 {MaxChecks} 個");
        if (p.Conversions.Count > MaxConversions) errors.Add($"conversions: 最多 {MaxConversions} 個");
        if (p.Reports.Count > MaxReports) errors.Add($"reports: 最多 {MaxReports} 個");
        if (p.PrintTemplates.Count > MaxPrintTemplates) errors.Add($"printTemplates: 最多 {MaxPrintTemplates} 個");

        var m = p.Manifest;
        if (!AppId().IsMatch(m.Id ?? "")) errors.Add($"manifest.id: 格式錯誤（小寫英文、數字、連字號，2 到 40 字，英文開頭）");
        if (!SemVer().IsMatch(m.Version ?? "")) errors.Add("manifest.version: 必須是 MAJOR.MINOR.PATCH");
        CheckText(m.Name, "manifest.name", errors, p.FormatVersion);
        if (m.Description is not null) CheckText(m.Description, "manifest.description", errors, p.FormatVersion);
        if (m.Icon is { Length: > 100 }) errors.Add("manifest.icon: 不能超過 100 字");
        if (m.Vendor is { Length: > 100 }) errors.Add("manifest.vendor: 不能超過 100 字");
        if (m.Requires.Apps.Count > 10) errors.Add("manifest.requires.apps: 最多 10 個");
        if (m.Requires.Entities.Count > 20) errors.Add("manifest.requires.entities: 最多 20 個");
        for (var i = 0; i < m.Requires.Apps.Count; i++)
        {
            var r = m.Requires.Apps[i];
            if (r is null || !AppId().IsMatch(r.Id ?? "")) errors.Add($"manifest.requires.apps[{i}].id: 格式錯誤");
            else if (r.Modules.Count == 0 || r.Modules.Any(c => !AppId().IsMatch(c ?? "")))
                errors.Add($"manifest.requires.apps[{i}].modules: 至少要有一個模組代號，且格式正確");
            if (r is not null && r.Id == m.Id) errors.Add($"manifest.requires.apps[{i}]: 不能依賴自己");
        }

        for (var i = 0; i < p.Groups.Count; i++)
        {
            var g = p.Groups[i];
            if (g is null) { errors.Add($"groups[{i}]: 不能是 null"); continue; }
            if (!Code().IsMatch(g.Code ?? "")) errors.Add($"groups[{i}].code: 格式錯誤");
            CheckText(g.Name, $"groups[{i}].name", errors, p.FormatVersion);
        }

        if (p.Modules.Count == 0 && !declarationOnly) errors.Add("modules: 至少要有一個模組");
        if (p.FieldAccess.Count > MaxAccessEntries) errors.Add($"fieldAccess: 最多 {MaxAccessEntries} 筆");
        if (p.OptionScopes.Count > MaxAccessEntries) errors.Add($"optionScopes: 最多 {MaxAccessEntries} 筆");

        foreach (var mod in p.Modules.Where(x => x is not null))
        {
            var at = mod.Code ?? "?";
            CheckText(mod.Name, $"{at}.name", errors, p.FormatVersion);
            if (mod.Section is { } section) TemplateValidator.CheckSection(section, $"{at}.section", p.FormatVersion >= LocaleCodeFormatVersion, errors);
            var fields = mod.Blocks.Where(b => b is not null).SelectMany(b => b.Fields).Where(f => f is not null).ToList();
            foreach (var b in mod.Blocks.Where(b => b is not null)) CheckText(b.Label, $"{at}.blocks.{b.Code}.label", errors, p.FormatVersion);
            foreach (var f in fields)
            {
                CheckText(f.Label, $"{at}.{f.Code}.label", errors, p.FormatVersion);
                foreach (var o in f.Options.Where(o => o is not null)) CheckText(o.Label, $"{at}.{f.Code}.options.{o.Code}", errors, p.FormatVersion);
                CheckConfigKeys(at, f, p.FormatVersion, errors, refs);
                CheckExcludeFromAi(f, $"{at}.{f.Code}", errors, p.FormatVersion);
            }
            foreach (var v in mod.Views.Where(v => v is not null)) CheckText(v.Name, $"{at}.views", errors, p.FormatVersion);
        }
        return errors;
    }

    /// <summary>
    /// 套件格式 2–9 收的語系鍵（格式定義，語系包設計 §10.5「舊格式不放寬」）。不引用內建語系：之後內建語系變多，舊格式仍是這四個。
    /// 格式 <see cref="LocaleCodeFormatVersion"/> 起改成只驗語系代碼格式（i4f，名稱多語設計 §8 第 2 點）。
    /// </summary>
    internal static readonly string[] FormatLocales = ["zh-TW", "en-US", "th", "vi"];

    /// <summary>語系鍵改只驗代碼格式、報表名稱可多語、欄位可帶 excludeFromAi 的格式版號（名稱多語設計 §8；格式 9 是流程圖，不放寬這些）。</summary>
    public const int LocaleCodeFormatVersion = 10;

    /// <summary>報表量值可帶 label 的最低格式（kr3 審查 R1）。</summary>
    public const int MeasureLabelFormatVersion = 11;

    /// <summary>一般文字（名稱、標籤）每語系的字數上限：套件格式的技術限制（設計 §10）。沒有自己存檔上限的設計物件（語系包 designData）也以它為準，免得翻譯後匯出的套件匯不回來。</summary>
    public const int MaxTextLength = 200;

    /// <summary>格式不收的第一個語系鍵；全部收回 null。</summary>
    private static string? NonFormatLocale(I18nText text) => text.Values.Keys.FirstOrDefault(k => !FormatLocales.Contains(k));

    /// <summary>這個格式不收的第一個語系鍵：格式 2–9 只收 <see cref="FormatLocales"/>；格式 10 起交給 <see cref="I18nText.IsWellFormed"/> 驗代碼格式。</summary>
    private static string? UnsupportedLocale(I18nText text, int version) => version >= LocaleCodeFormatVersion ? null : NonFormatLocale(text);

    /// <summary>
    /// zh-TW 必填、語系鍵依格式（<see cref="UnsupportedLocale"/>）、拒收 null 值、語系鍵最多 <see cref="I18nNameRules.MaxLocales"/> 個、每語系 1 到 <paramref name="maxLength"/> 字。
    /// v1 的 HasZhTw 不擋不支援的語系鍵，v2 在這一層就擋。
    /// </summary>
    private static void CheckText(I18nText? text, string at, List<string> errors, int version, int maxLength = MaxTextLength)
    {
        if (text is null) { errors.Add($"{at}: 缺少名稱"); return; }
        if (text.Values.FirstOrDefault(kv => kv.Value is null) is { Key: { } nullKey }) { errors.Add($"{at}: {I18nNameRules.NullValue(nullKey)}"); return; }
        if (text.Values.Count > I18nNameRules.MaxLocales) { errors.Add($"{at}: {I18nNameRules.TooManyLocales}"); return; }
        // 套件仍要求繁中，不跟政策 locale.requiredText（判斷 12）
        if (!text.HasText(I18nText.FallbackLocale)) errors.Add($"{at}: {I18nText.FallbackLocale} 為必填");
        else if (UnsupportedLocale(text, version) is { } unknown) errors.Add($"{at}: 不支援的語系：{unknown}");
        else if (!text.IsWellFormed(out var error)) errors.Add($"{at}: {error}");
        foreach (var (locale, value) in text.Values)
            if (value.Length is 0 || value.Length > maxLength) errors.Add($"{at}: {locale} 必須是 1 到 {maxLength} 字");
    }

    /// <summary>
    /// 欄位的「不提供給 AI」旗標（名稱多語設計 §8.1）：格式 10 才有；舊格式帶了（不論 true 或 false）整份拒絕，舊讀取器會靜默丟掉旗標。
    /// </summary>
    private static void CheckExcludeFromAi(TemplateField f, string at, List<string> errors, int version)
    {
        if (f.ExcludeFromAi is not null && version < LocaleCodeFormatVersion)
            errors.Add($"{at}.excludeFromAi: formatVersion {LocaleCodeFormatVersion} 才支援");
    }

    /// <summary>v1 的 FieldConfig 反序列化會靜默忽略未知鍵，reqired: true 這類拼錯不會被發現；v2 拒絕。</summary>
    private static void CheckConfigKeys(string module, TemplateField f, int formatVersion, List<string> errors, Dictionary<string, MessageRef> refs)
    {
        var at = $"{module}.{f.Code}";
        if (f.Config.ValueKind != JsonValueKind.Object) { errors.Add($"{at}: config 必須是物件"); return; }
        foreach (var prop in f.Config.EnumerateObject())
        {
            if (!ConfigKeys.Contains(prop.Name)) { errors.Add($"{at}: config 不認得 \"{prop.Name}\""); continue; }
            if (prop.Name == "fill")
            {
                if (formatVersion < 3) { errors.Add($"{at}: config.fill 要 formatVersion 3"); continue; }
                if (prop.Value.ValueKind == JsonValueKind.Object)
                {
                    foreach (var inner in prop.Value.EnumerateObject().Where(x => !FillKeys.Contains(x.Name)))
                        errors.Add($"{at}: config.fill 不認得 \"{inner.Name}\"");
                    if (prop.Value.TryGetProperty("map", out var map) && map.ValueKind == JsonValueKind.Array)
                        foreach (var entry in map.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object))
                            foreach (var inner in entry.EnumerateObject().Where(x => !FillMapKeys.Contains(x.Name)))
                                errors.Add($"{at}: config.fill.map 不認得 \"{inner.Name}\"");
                }
            }
            if (prop.Name == "refGuard")
            {
                if (formatVersion < 5) { errors.Add($"{at}: config.refGuard 要 formatVersion 5"); continue; }
                RefGuardShape(at, prop.Value, formatVersion, errors);
            }
            if (prop.Name == "traceTotal")
            {
                if (formatVersion < TraceFormatVersion) { errors.Add($"{at}: config.traceTotal 要 formatVersion {TraceFormatVersion}"); continue; }
                TraceTotalShape(at, prop.Value, errors, acceptsOptional: formatVersion >= CoreTwoFormatVersion);
            }
            if (prop.Name is "toleranceField" or "defaultChain")
            {
                if (formatVersion < AmendFormatVersion) { errors.Add($"{at}: formatVersion {AmendFormatVersion} 才支援 config.{prop.Name}"); continue; }
                ToleranceShape(at, prop.Name, prop.Value, errors);
            }
            if (prop.Name == "lockWhenReferenced")
            {
                if (formatVersion < UnitFormatVersion) { errors.Add($"{at}: formatVersion {UnitFormatVersion} 才支援 config.{prop.Name}"); continue; }
                LockWhenReferencedShape(at, prop.Value, formatVersion, errors);
            }
            if (prop.Name == "lookup")
            {
                if (formatVersion < UnitFormatVersion) { errors.Add($"{at}: formatVersion {UnitFormatVersion} 才支援 config.{prop.Name}"); continue; }
                LookupShape($"{at}: config.lookup", prop.Value, formatVersion >= ActiveOnlyLookupFormatVersion, errors);
            }
            if (prop.Name == "scaleFrom")
            {
                if (formatVersion < UnitFormatVersion) { errors.Add($"{at}: formatVersion {UnitFormatVersion} 才支援 config.{prop.Name}"); continue; }
                ScaleFromShape($"{at}: config.scaleFrom", f.Type, prop.Value, errors);
            }
            if (prop.Name == "perUnitOf")
            {
                if (formatVersion < UnitFormatVersion) { errors.Add($"{at}: formatVersion {UnitFormatVersion} 才支援 config.{prop.Name}"); continue; }
                if (prop.Value.ValueKind != JsonValueKind.String) errors.Add($"{at}: config.perUnitOf 要寫同模組欄位代號");
                else if (f.Type is not (FieldType.Currency or FieldType.Decimal)) errors.Add($"{at}: config.perUnitOf 只能用在金額與小數欄位");
            }
            if (prop.Name == "fromUser")
            {
                if (formatVersion < FromUserFormatVersion) { errors.Add($"{at}: formatVersion {FromUserFormatVersion} 才支援 config.{prop.Name}"); continue; }
                FromUserShape(at, f, prop.Value, errors);
            }
            if (prop.Name == "pattern")
            {
                if (formatVersion < CoreOneFormatVersion) { errors.Add($"{at}: formatVersion {CoreOneFormatVersion} 才支援 config.{prop.Name}"); continue; }
                PatternShape(at, f, prop.Value, errors);
            }
            if (prop.Name == "editableAfterBooking")
            {
                if (formatVersion < AnnotationFormatVersion) { errors.Add($"{at}: formatVersion {AnnotationFormatVersion} 才支援 config.{prop.Name}"); continue; }
                EditableAfterBookingShape(at, f, prop.Value, errors);
            }
            if (prop.Name == "derive")
            {
                if (formatVersion < UnitFormatVersion) { errors.Add($"{at}: formatVersion {UnitFormatVersion} 才支援 config.{prop.Name}"); continue; }
                // 唯讀追溯只鎖不推得（s2g1 C-19）；格式 20 起可手選的套件追溯（linePick）也可推得（s2g2 C-14）；
                // 格式 35 起可手選的表頭追溯也可推得（s3c5，格式由 HeaderTraceReferences 把關）
                var pickable = f.Config.TryGetProperty("linePick", out _);
                if (RelationOf(f.Config) == ReferenceRelation.HeaderTrace ? !pickable
                    : RelationOf(f.Config) != ReferenceRelation.LineTrace
                      || !(f.Config.TryGetProperty("readOnly", out var ro) && ro.ValueKind == JsonValueKind.True || pickable))
                    errors.Add($"{at}: config.derive 只能設在唯讀或可手選的明細追溯欄位，或可手選的表頭追溯欄位");
                if (prop.Value.ValueKind != JsonValueKind.Array || prop.Value.EnumerateArray().Any(x =>
                        x.ValueKind != JsonValueKind.Object || ConfigString(x, "from") is null || ConfigString(x, "to") is null))
                    errors.Add($"{at}: config.derive 要寫 [{{ from, to }}]");
            }
            if (prop.Name == "linePick")
            {
                if (formatVersion < ReturnFormatVersion) { errors.Add($"{at}: formatVersion {ReturnFormatVersion} 才支援 config.{prop.Name}"); continue; }
                if (RelationOf(f.Config) is not (ReferenceRelation.LineTrace or ReferenceRelation.HeaderTrace))
                    errors.Add($"{at}: config.linePick 只能設在明細追溯或表頭追溯欄位");
                ModuleLinePickShape(at, prop.Value, errors, refs);
            }
            if (prop.Name == "parentFilter")
            {
                if (formatVersion < ParentFilterFormatVersion) { errors.Add($"{at}: config.parentFilter 要 formatVersion {ParentFilterFormatVersion}"); continue; }
                CheckParentFilterShape(prop.Value, at, errors);
            }
            if (prop.Name == "refTarget" && prop.Value.ValueKind == JsonValueKind.Object)
                foreach (var inner in prop.Value.EnumerateObject().Where(x => !RefTargetKeys.Contains(x.Name)))
                    errors.Add($"{at}: config.refTarget 不認得 \"{inner.Name}\"");
            if (prop.Name == "rollup" && prop.Value.ValueKind == JsonValueKind.Object)
                foreach (var inner in prop.Value.EnumerateObject().Where(x => !RollupKeys.Contains(x.Name)))
                    errors.Add($"{at}: config.rollup 不認得 \"{inner.Name}\"");
        }
    }

    // ---- 引用層 ----

    private static List<string> References(AppPackageData p, List<string> warnings, IReadOnlyDictionary<string, AppPackageData>? masters,
        IReadOnlySet<string>? templateIds, Dictionary<string, MessageRef> refs, bool declarationOnly)
    {
        var scope = declarationOnly ? new MasterScope(p.Integrations.SelectMany(g => g.With).Select(w => w.Id)) : new MasterScope(p, masters);
        var errors = declarationOnly ? [] : new List<string>(TemplateValidator.Validate(AppPackageAdapter.ToTemplate(p)));
        var modules = p.Modules.ToDictionary(m => m.Code, m => m);
        var groupCodes = new HashSet<string>();
        for (var i = 0; i < p.Groups.Count; i++)
            if (!groupCodes.Add(p.Groups[i].Code)) errors.Add($"groups[{i}].code: 群組代號重複 {p.Groups[i].Code}");

        void CheckGroup(string group, string at)
        {
            if (!groupCodes.Contains(group)) errors.Add($"{at}: 群組 {group} 沒有在 groups 宣告");
        }
        foreach (var m in p.Modules)
            foreach (var perm in m.Permissions) CheckGroup(perm.Group, $"{m.Code}.permissions");

        var requiredApps = p.Manifest.Requires.Apps;
        var usedApps = new HashSet<string>();
        var usedEntities = new HashSet<string>();
        var requiresEntities = p.Manifest.Requires.Entities.ToHashSet();

        foreach (var m in p.Modules)
        {
            if (m.Kind == ModuleKind.Extension)
            {
                if (string.IsNullOrWhiteSpace(m.HostEntityKey)) errors.Add($"{m.Code}: 擴充模組必須指定 hostEntityKey");
                else if (!requiresEntities.Contains(m.HostEntityKey)) errors.Add($"{m.Code}: hostEntityKey {m.HostEntityKey} 沒有列在 requires.entities");
                else usedEntities.Add(m.HostEntityKey);
            }
            else if (m.HostEntityKey is not null) errors.Add($"{m.Code}: 只有擴充模組可以有 hostEntityKey");

            foreach (var f in m.Blocks.SelectMany(b => b.Fields).Where(f => f.Type == FieldType.Reference))
            {
                var at = $"{m.Code}.{f.Code}";
                var target = ConfigObject(f.Config, "refTarget");
                if (target is null) { errors.Add($"{at}: 參照欄位缺少 refTarget"); continue; }
                var kind = ConfigString(target.Value, "kind");
                var key = ConfigString(target.Value, "key");
                var app = ConfigString(target.Value, "app");
                if (kind == ReferenceTarget.EntityKind)
                {
                    if (app is not null) errors.Add($"{at}: 既有實體目標不能指定 app");
                    else if (key is null || !requiresEntities.Contains(key)) errors.Add($"{at}: 實體 {key} 沒有列在 requires.entities");
                    else usedEntities.Add(key);
                }
                else if (kind == ReferenceTarget.ModuleKind)
                {
                    if (app is null)
                    {
                        if (key is null || !modules.ContainsKey(key))
                            errors.Add($"{at}: 目標模組 {key} 不在積木包內（要引用其他積木包請加 app 並列入 requires.apps）");
                    }
                    else if (IsDetailReference(f)) errors.Add($"{at}: 明細的表頭必須在本積木包內");
                    else if (scope.Declares(app))
                    {
                        if (scope.ModuleError(app, key ?? "") is { } masterError) errors.Add($"{at}: {masterError}");
                        else usedApps.Add($"{app}/{key}");
                    }
                    else
                    {
                        var req = requiredApps.FirstOrDefault(r => r.Id == app);
                        if (req is null || key is null || !req.Modules.Contains(key))
                            errors.Add($"{at}: 另一個應用程式的模組 {app}.{key} 沒有列在 requires.apps");
                        else { usedApps.Add(app); usedApps.Add($"{app}/{key}"); }
                    }
                }
                else errors.Add($"{at}: refTarget.kind 必須是 module 或 entity");
            }
        }

        foreach (var r in requiredApps.Where(r => r is not null))
            foreach (var code in r.Modules.Where(c => !usedApps.Contains($"{r.Id}/{c}")))
                warnings.Add($"requires.apps: 宣告了 {r.Id}.{code}，但積木包裡沒有欄位引用它");
        // 主檔只能出現在 requires.masters（§4.2）：requires.apps 列了已知的主檔就整份拒絕
        if (masters is not null)
            for (var i = 0; i < requiredApps.Count; i++)
                if (requiredApps[i] is { } r && masters.ContainsKey(r.Id ?? ""))
                    errors.Add($"manifest.requires.apps[{i}]: {r.Id} 是共用主檔，要列在 requires.masters");
        if (templateIds is not null)
            for (var i = 0; i < requiredApps.Count; i++)
                if (requiredApps[i] is { } t && templateIds.Contains(t.Id ?? ""))
                    Keyed(errors, refs, MessageText.AppRequiresTemplate, i, t.Id!);
        foreach (var e in requiresEntities.Where(e => !usedEntities.Contains(e)))
            warnings.Add($"requires.entities: 宣告了 {e}，但積木包裡沒有使用它");

        var fieldNames = AllFields(AppPackageAdapter.ToTemplate(p));
        var owner = new IntegrationOwner(p, fieldNames, !declarationOnly);
        var optionNames = p.Modules.SelectMany(m => m.Blocks.SelectMany(b => b.Fields).SelectMany(f => f.Options)
            .Select(o => (Name: $"{m.Code}.{o.Code}", Field: (string?)null))).Select(x => x.Name).ToHashSet();

        var seenAccess = new HashSet<string>();
        for (var i = 0; i < p.FieldAccess.Count; i++)
        {
            var a = p.FieldAccess[i];
            var at = $"fieldAccess[{i}]";
            if (a is null) { errors.Add($"{at}: 不能是 null"); continue; }
            if (!fieldNames.ContainsKey(a.Field ?? "")) { errors.Add($"{at}.field: 欄位 {a.Field} 不在積木包內"); continue; }
            CheckGroup(a.Group, $"{at}.group");
            if (!Enum.IsDefined(a.Access)) errors.Add($"{at}.access: 必須是 hidden 或 readOnly");
            if (!seenAccess.Add($"{a.Field}|{a.Group}")) errors.Add($"{at}: {a.Field} 對群組 {a.Group} 重複設定");
            var (modCode, fieldCode) = SplitQualified(a.Field)!.Value;
            if (a.Access == FieldAccess.Hidden && modules[modCode].TitleField == fieldCode)
                errors.Add($"{at}: 標題欄位不能是隱藏");
            else if (a.Access == FieldAccess.Hidden && Domain.Modules.TitleTemplate.Tokens(modules[modCode].TitleTemplate).Contains(fieldCode))
                errors.Add($"{at}: 標題樣板用到的欄位不能是隱藏");
        }

        var seenScopes = new HashSet<string>();
        for (var i = 0; i < p.OptionScopes.Count; i++)
        {
            var s = p.OptionScopes[i];
            var at = $"optionScopes[{i}]";
            if (s is null) { errors.Add($"{at}: 不能是 null"); continue; }
            if (!optionNames.Contains(s.Option ?? "")) errors.Add($"{at}.option: 選項 {s.Option} 不在積木包內");
            if (s.Groups.Count == 0) errors.Add($"{at}.groups: 至少要有一個群組");
            foreach (var g in s.Groups) CheckGroup(g, $"{at}.groups");
            if (!seenScopes.Add(s.Option ?? "")) errors.Add($"{at}: {s.Option} 重複設定");
        }
        V3References(p, fieldNames, groupCodes, scope, errors);
        V4References(p, fieldNames, scope, errors);
        V5References(p, owner, scope, errors, templateIds, refs);
        V6References(p, groupCodes, scope, errors);
        Format13References(p, fieldNames, scope, errors);
        ParentFilterReferences(p, scope, errors);
        TraceTotalReferences(p, fieldNames, errors);
        HeaderTraceReferences(p, errors);
        PackageTraceTotals(p, fieldNames, errors, refs);
        Format16Structure(p, fieldNames, errors);
        Format17Structure(p, owner, errors);
        Format34Structure(p, errors);
        Format35Structure(p, errors);
        Format36Structure(p, errors);
        Format37Structure(p, owner, errors);
        Format38Structure(p, groupCodes, errors);
        Format39Structure(p, errors);
        Format40Structure(p, errors);
        Format41Structure(p, fieldNames, scope, errors, refs);
        PlanOutputReferences(p, owner, scope, errors, refs);
        FulfillsReferences(p, fieldNames, errors);
        TaskRuleReferences(p, fieldNames, scope, errors);
        ApprovalFlowReferences(p, fieldNames, groupCodes, errors, warnings);
        PrintTemplateReferences(p, fieldNames, errors);
        Format42Structure(p, owner, errors, refs);   // 放最後：upgradeTogether 要在沒有其他錯誤時才展得出項目
        return errors;
    }
}
