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
// 轉換的 lines.where（明細條件，D-09）。整合的 conversions[]（D-03、D-15）與整合欄位的 relation（只收 lineTrace，D-16）。
public static partial class AppPackageValidator
{
    private const int CancelledFormatVersion = 13;

    /// <summary>明細追溯欄位不收的設定（審查 S3）：和設計器共用 <see cref="FieldService.Data.FieldRules.LineTraceValueSettings"/> 這一份。</summary>
    private static readonly string[] LineTraceForbiddenKeys = [.. FieldService.Data.FieldRules.LineTraceValueSettings.Select(s => s.Key)];

    private static void Format13Structure(AppPackageData p, List<string> errors, Dictionary<string, MessageRef> refs)
    {
        foreach (var m in p.Modules.Where(m => m is not null))
            foreach (var f in FieldsOf(m).Where(f => RelationOf(f.Config) == ReferenceRelation.LineTrace))
            {
                var at = $"{m.Code}.{f.Code}.config";
                if (p.FormatVersion < CancelledFormatVersion)
                    errors.Add($"{at}.relation: formatVersion {CancelledFormatVersion} 才支援 lineTrace");
                else if (f.Type != FieldType.Reference) errors.Add($"{at}.relation: 只有參照欄位可以設為 lineTrace");
                else if (f.Config.TryGetProperty("linePick", out _))
                {
                    // 可手選（格式 20，s2g2 C-14）：不可唯讀；形狀見 ModuleLinePick
                    if (p.FormatVersion < ReturnFormatVersion) errors.Add($"{at}.linePick: formatVersion {ReturnFormatVersion} 才支援套件欄位的 linePick");
                    else if (f.Config.TryGetProperty("readOnly", out var pro) && pro.ValueKind == System.Text.Json.JsonValueKind.True)
                        errors.Add($"{at}.readOnly: 可手選的 lineTrace（linePick）不能唯讀");
                }
                else if (!(f.Config.TryGetProperty("readOnly", out var ro) && ro.ValueKind == System.Text.Json.JsonValueKind.True))
                    errors.Add($"{at}.readOnly: lineTrace 欄位必須唯讀");
                // 值只能由轉換寫入（D-17）：會寫值或限制取值的設定一律不收
                foreach (var key in LineTraceForbiddenKeys.Where(k => f.Config.ValueKind == System.Text.Json.JsonValueKind.Object && f.Config.TryGetProperty(k, out _)))
                    errors.Add($"{at}.{key}: lineTrace 欄位不能設定 {key}");
            }
        for (var i = 0; i < p.Conversions.Count; i++)
            if (p.FormatVersion < CancelledFormatVersion && p.Conversions[i]?.Lines?.Where is not null)
                errors.Add($"conversions[{i}].lines.where: formatVersion {CancelledFormatVersion} 才支援 lines.where");
        for (var i = 0; i < p.Integrations.Count; i++)
            if (p.FormatVersion < CancelledFormatVersion && p.Integrations[i]?.Conversions is { Count: > 0 })
                errors.Add($"integrations[{i}].conversions: formatVersion {CancelledFormatVersion} 才支援 conversions");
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

    /// <summary>
    /// 整合欄位的 relation（D-16）：只收 lineTrace、格式 13 起、參照欄位、唯讀、目標是夥伴的模組（不能是主檔）。
    /// 夥伴模組是不是明細，上傳時不一定知道，安裝時由建欄（FieldRules.IsValidLineTraceTargetAsync）再驗。
    /// </summary>
    private static void IntegrationLineTrace(string at, AppIntegrationField f, Dictionary<string, HashSet<string>> partners, List<string> errors, int formatVersion)
    {
        if (formatVersion < CancelledFormatVersion) errors.Add($"{at}.config.relation: formatVersion {CancelledFormatVersion} 才支援 lineTrace");
        else if (RelationOf(f.Config) != ReferenceRelation.LineTrace) errors.Add($"{at}.config.relation: 整合欄位的 relation 只收 lineTrace");
        else if (f.Type != FieldType.Reference) errors.Add($"{at}.config.relation: 只有參照欄位可以設為 lineTrace");
        else if (f.Config.TryGetProperty("linePick", out _))
        {
            // 可手選（格式 15，s2e §4.3）：不可唯讀；形狀與符號前綴見 IntegrationLinePick
            if (f.Config.TryGetProperty("readOnly", out var pro) && pro.ValueKind == System.Text.Json.JsonValueKind.True)
                errors.Add($"{at}.config.readOnly: 可手選的 lineTrace（linePick）不能唯讀");
        }
        else if (!(f.Config.TryGetProperty("readOnly", out var ro) && ro.ValueKind == System.Text.Json.JsonValueKind.True))
            errors.Add($"{at}.config.readOnly: lineTrace 欄位必須唯讀");
        else if (ConfigObject(f.Config, "refTarget") is not { } t || ConfigString(t, "app") is not { } app || !partners.ContainsKey(app))
            errors.Add($"{at}.config.refTarget: lineTrace 的目標必須是夥伴的明細模組");
    }

    /// <summary>
    /// 整合轉換（D-03、D-15）：來源是夥伴模組、目標是擁有者的模組；表頭與明細追溯欄位是本整合新增、在目標上的欄位；
    /// copy 的 from 是夥伴欄位、to 是擁有者的欄位（含本整合新增的）；sourceStates 是夥伴狀態欄位的選項代號。
    /// 夥伴的欄位與選項此時不一定已知，只檢查符號前綴與形狀；欄位層級在安裝時解析，再由 ConversionValidator 驗。
    /// </summary>
    private static void IntegrationConversions(
        AppIntegrationDecl g, string at, IntegrationOwner owner,
        Dictionary<string, FieldType> ownFields, Dictionary<string, HashSet<string>> partners, HashSet<string> conversionCodes,
        int formatVersion, List<string> errors)
    {
        var list = g.Conversions ?? [];
        bool PartnerModule(string? symbol) =>
            SplitPartner(symbol) is { } sp && !sp.Remainder.Contains('.') && partners.TryGetValue(sp.App, out var allowed) && allowed.Contains(sp.Remainder);
        bool Of(string? name, string module) => SplitQualified(name) is { } q && q.Module == module;
        bool OwnField(string? name, string module) => Of(name, module) && (owner.HasField(name) || ownFields.ContainsKey(name!));
        bool IntegrationField(string? name, string module) => Of(name, module) && ownFields.ContainsKey(name!);
        for (var j = 0; j < list.Count; j++)
        {
            var c = list[j];
            var cat = $"{at}.conversions[{j}]";
            if (c is null) { errors.Add($"{cat}: 不能是 null"); continue; }
            if (!AppId().IsMatch(c.Code ?? "")) errors.Add($"{cat}.code: 格式錯誤（小寫英文、數字、連字號，2 到 40 字，英文開頭）");
            else if (!conversionCodes.Add(c.Code!)) errors.Add($"{cat}.code: 轉換代碼與積木包內或其他整合的轉換重複 {c.Code}");
            CheckText(c.Name, $"{cat}.name", errors, formatVersion);
            if (!PartnerModule(c.Source)) { errors.Add($"{cat}.source: 整合轉換的來源必須是夥伴模組（<夥伴 id>/<模組代號>），且列在 with"); continue; }
            if (!owner.HasModule(c.Target)) { errors.Add($"{cat}.target: 整合轉換的目標必須是擁有者自己的模組"); continue; }
            foreach (var s in c.SourceStates.Where(s => string.IsNullOrEmpty(s) || s.Contains('/') || s.Contains('.')))
                errors.Add($"{cat}.sourceStates: {s} 必須是夥伴來源模組 {c.Source} 狀態欄位的選項代號");
            if (c.Header is null) { errors.Add($"{cat}.header: 缺少表頭設定"); continue; }
            if (!IntegrationField(c.Header.SourceField, c.Target!))
                errors.Add($"{cat}.header.sourceField: {c.Header.SourceField} 必須是本整合新增、在目標模組 {c.Target} 上的欄位");
            CheckCopies(c.Header.Copy, c.Source, c.Target, $"{cat}.header.copy",
                (name, module) => module == c.Source ? Of(name, module) : OwnField(name, module!), errors);
            foreach (var set in c.Header.Set ?? [])
            {
                if (set is null) { errors.Add($"{cat}.header.set: 不能有 null"); continue; }
                var def = set.To is null ? null : owner.Fields.GetValueOrDefault(set.To);
                if (!owner.Seen && OwnField(set.To, c.Target!))
                {
                    if (string.IsNullOrWhiteSpace(set.Option)) errors.Add($"{cat}.header.set: {set.To} 缺少選項代號");
                }
                else if (def is null || !Of(set.To, c.Target!)) errors.Add($"{cat}.header.set: 欄位 {set.To} 必須是目標模組 {c.Target} 的欄位");
                else if (def.Type != FieldType.Enum) errors.Add($"{cat}.header.set: 固定值只能寫入下拉欄位，{set.To} 不是");
                else if (def.Options.All(o => o.Code != set.Option)) errors.Add($"{cat}.header.set: {set.Option} 不是 {set.To} 的選項代號");
            }
            if (c.Lines is not { } lines) continue;
            if (!PartnerModule(lines.SourceModule)) { errors.Add($"{cat}.lines.sourceModule: 必須是夥伴模組，且列在 with"); continue; }
            if (!owner.HasModule(lines.TargetModule)) { errors.Add($"{cat}.lines.targetModule: 必須是擁有者自己的模組"); continue; }
            if (!IntegrationField(lines.SourceLineField, lines.TargetModule!))
                errors.Add($"{cat}.lines.sourceLineField: {lines.SourceLineField} 必須是本整合新增、在目標明細模組 {lines.TargetModule} 上的欄位");
            if (lines.Quantity is null || !Of(lines.Quantity.From, lines.SourceModule!) || !OwnField(lines.Quantity.To, lines.TargetModule!))
                errors.Add($"{cat}.lines.quantity: 數量欄位必須分別是夥伴來源明細與目標明細模組的欄位");
            CheckCopies(lines.Copy, lines.SourceModule, lines.TargetModule, $"{cat}.lines.copy",
                (name, module) => module == lines.SourceModule ? Of(name, module) : OwnField(name, module!), errors);
            // 子表（格式 22，fix2 N12）：來源子表是夥伴模組、目標子表是擁有者自己的模組
            if (lines.SubLines is { SourceModule: { } ssm, TargetModule: { } stm, Copy: { } subCopy } sub)
            {
                if (!PartnerModule(ssm) || !owner.HasModule(stm))
                    errors.Add($"{cat}.lines.subLines: 來源子表必須是列在 with 的夥伴模組，目標子表必須是擁有者自己的模組");
                else
                {
                    CheckCopies(subCopy, ssm, stm, $"{cat}.lines.subLines.copy",
                        (name, module) => module == ssm ? Of(name, module) : OwnField(name, module!), errors);
                    if (sub.SourceField is { } subTrace && !OwnField(subTrace, stm))
                        errors.Add($"{cat}.lines.subLines.sourceField: {subTrace} 必須是目標子表模組 {stm} 的欄位");
                    if (sub.Quantity is { } subQty && (!Of(subQty.From, ssm) || !OwnField(subQty.To, stm)))
                        errors.Add($"{cat}.lines.subLines.quantity: 數量欄位必須分別是夥伴來源子表與目標子表模組的欄位");
                }
            }
            // s3c K-11：anyOf 的每一條和 where 同樣驗；寫了 anyOf 就至少一條（空陣列不能當成未設定而放行所有列）
            if (lines.AnyOf is { Count: 0 }) errors.Add($"{cat}.lines.anyOf: 至少要有一條條件；不需要條件時整個拿掉");
            foreach (var (where, wat) in (lines.AnyOf ?? []).Select((x, k) => (x, $"{cat}.lines.anyOf[{k}]")).Prepend((lines.Where!, $"{cat}.lines.where")).Where(x => x.Item1 is not null))
            {
                if (where.Via is not null && !Of(where.Via, lines.SourceModule!))
                    errors.Add($"{wat}.via: {where.Via} 必須是夥伴來源明細 {lines.SourceModule} 的欄位");
                if (where.Via is null && !Of(where.Field, lines.SourceModule!) || where.Via is not null && SplitPartner(where.Field) is null)
                    errors.Add($"{wat}.field: {where.Field} 必須是夥伴來源明細或 via 目標模組的下拉欄位（夥伴或主檔符號）");
                if (where.In.Count == 0 || where.In.Any(string.IsNullOrWhiteSpace) || where.In.Distinct().Count() != where.In.Count)
                    errors.Add($"{wat}.in: 至少要有一個選項代號，且不能重複");
                if (where.OnEmpty is not (null or ConversionLineWhere.OnEmptyMatch or ConversionLineWhere.OnEmptySkip))
                    errors.Add($"{wat}.onEmpty: 只能是 match 或 skip");
            }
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
    /// 明細條件 <c>lines.where</c>（D-09）：via 是來源明細的一般參照欄位、指向本套件或 requires.masters 主檔的非明細模組；
    /// field 是來源明細（沒有 via）或 via 目標模組（主檔用主檔符號）的下拉欄位；in 至少一個、不重複，都是 field 的選項代號。
    /// 與設計器存檔（<see cref="ConversionService.ConversionValidator"/>）同一套規則；主檔不在目錄時只檢查前綴，開啟時由設計器指令再驗。
    /// </summary>
    private static void Format13WhereReferences(AppPackageData p, Dictionary<string, TemplateField> fields, MasterScope scope, List<string> errors)
    {
        TemplateField? Local(string? name, string module) =>
            name is not null && fields.TryGetValue(name, out var f) && SplitQualified(name)?.Module == module ? f : null;
        for (var i = 0; i < p.Conversions.Count; i++)
        {
            if (p.Conversions[i]?.Lines is not { SourceModule: { } sourceModule } cl) continue;
            // s3c K-11：anyOf 的每一條和 where 同樣驗
            if (cl.Where is { } w0) CheckWhere(w0, $"conversions[{i}].lines.where", sourceModule);
            if (cl.AnyOf is { Count: 0 }) errors.Add($"conversions[{i}].lines.anyOf: 至少要有一條條件；不需要條件時整個拿掉");
            foreach (var (wk, k) in (cl.AnyOf ?? []).Select((x, k) => (x, k)))
                if (wk is not null) CheckWhere(wk, $"conversions[{i}].lines.anyOf[{k}]", sourceModule);
        }

        void CheckWhere(AppConversionWhere where, string at, string sourceModule)
        {
            if (where.OnEmpty is not (null or ConversionLineWhere.OnEmptyMatch or ConversionLineWhere.OnEmptySkip))
                errors.Add($"{at}.onEmpty: 只能是 match 或 skip");
            var owner = sourceModule;
            if (where.Via is not null)
            {
                var via = Local(where.Via, sourceModule);
                var target = via is { Type: FieldType.Reference } && !IsDetailReference(via)
                             && RelationOf(via.Config) is null or ReferenceRelation.Lookup
                             && ConfigObject(via.Config, "refTarget") is { } rt && ConfigString(rt, "kind") == ReferenceTarget.ModuleKind
                    ? (App: ConfigString(rt, "app"), Key: ConfigString(rt, "key"))
                    : default;
                // 目標不能是明細模組（同設計器存檔）；主檔不在目錄時看不到定義，開啟時再驗
                var targetModule = target.Key is null ? null
                    : target.App is null ? p.Modules.FirstOrDefault(m => m?.Code == target.Key)
                    : scope.Definition(target.App, target.Key);
                if (target.Key is null || (target.App is not null && !scope.Declares(target.App))
                    || (targetModule is not null && FieldsOf(targetModule).Any(IsDetailReference)))
                {
                    errors.Add($"{at}.via: {where.Via} 必須是來源明細模組 {sourceModule} 的一般參照欄位，指向本套件或 requires.masters 主檔的非明細模組");
                    return;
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
                    return;
                }
            }
            else
            {
                if (MasterScope.Parse(where.Field) is not { Tail: not null } s || $"{s.App}/{s.Module}" != owner)
                {
                    errors.Add($"{at}.field: {where.Field} 必須是主檔模組 {owner} 的欄位（主檔符號）");
                    return;
                }
                (def, var why) = scope.Field(where.Field!);
                if (why is not null)
                {
                    errors.Add($"{at}.field: {why}");
                    return;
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
