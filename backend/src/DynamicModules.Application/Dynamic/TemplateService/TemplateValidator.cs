using System.Text.Json;
using System.Text.RegularExpressions;
using DynamicModules.Application.Dynamic.FieldService.Data;
using DynamicModules.Application.Dynamic.ModuleService.Data;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Formulas;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Text;
using DynamicModules.Domain.ValueObjects;
using static DynamicModules.Application.Dynamic.TemplateService.TemplateGraph;

namespace DynamicModules.Application.Dynamic.TemplateService;

/// <summary>
/// 第 8 階段決策 7：範本的結構驗證（純函式，啟動與匯入共用）。只檢查格式、代號與引用；
/// 型別設定是否合法留給套用時的既有指令。錯誤格式「{模組代號}.{欄位代號}: {原因}」，無欄位時省略。
/// </summary>
public static partial class TemplateValidator
{
    [GeneratedRegex(ModuleRules.ModuleKeyPattern)]
    private static partial Regex ModuleKey();

    // 決策 1 寫 ^[a-z][a-z0-9_]{0,39}$，但決策 9 的內建範本用 camelCase（orderDate、taxRate）；放寬為英文小寫開頭、其後可大寫
    [GeneratedRegex(CodeFormats.MemberCode)]
    private static partial Regex Code();

    [GeneratedRegex(CodeFormats.OptionCode)]
    private static partial Regex OptionCode();

    public static IReadOnlyList<string> Validate(TemplatePackage p)
    {
        var errors = new List<string>();
        if (HasNullEntries(p))
        {
            errors.Add(NullEntriesError);
            return errors;
        }

        if (p.FormatVersion is < TemplatePackage.MinFormatVersion or > TemplatePackage.CurrentFormatVersion)
            errors.Add($"formatVersion 必須是 {TemplatePackage.MinFormatVersion} 或 {TemplatePackage.CurrentFormatVersion}（目前是 {p.FormatVersion}）");
        if (!ModuleKey().IsMatch(p.Key ?? "")) errors.Add($"範本代號 {p.Key} 格式錯誤（小寫英文、數字、連字號，2 到 40 字，英文開頭）");
        if (!HasZhTw(p.Name)) errors.Add("範本名稱必須有繁體中文");
        var codeFormat = p.FormatVersion >= TemplatePackage.CurrentFormatVersion;
        CheckLocales(p.Name, "範本名稱", codeFormat, errors);
        CheckLocales(p.Description, "範本說明", codeFormat, errors);
        if (p.Modules.Count == 0) errors.Add("範本至少要有一個模組");

        var modules = new Dictionary<string, TemplateModule>();
        var keys = new HashSet<string>();
        foreach (var m in p.Modules)
        {
            if (!ModuleKey().IsMatch(m.Code ?? "")) errors.Add($"{m.Code}: 模組代號格式錯誤");
            else if (!modules.TryAdd(m.Code!, m)) errors.Add($"{m.Code}: 模組代號重複");
            if (!ModuleKey().IsMatch(m.Key ?? "")) errors.Add($"{m.Code}: 模組代碼 {m.Key} 格式錯誤");
            else if (!keys.Add(m.Key!)) errors.Add($"{m.Code}: 模組代碼重複 {m.Key}");
        }

        foreach (var m in p.Modules) ValidateModule(m, modules, errors, codeFormat);

        var graph = Build(p);
        if (graph.HasCycle)
        {
            var sorted = graph.ComputedOrder().ToHashSet();
            var cycle = AllFields(p).Where(kv => kv.Value.Type is FieldType.Formula or FieldType.Rollup && !sorted.Contains(kv.Key))
                .Select(kv => kv.Key);
            errors.Add($"計算欄位有循環依賴：{string.Join("、", cycle)}");
        }
        return errors;
    }

    /// <summary>標題樣板的 {} 內是本模組的欄位代號，型別見 <see cref="TitleTemplate.AllowedTypes"/>。</summary>
    private static void ValidateTitleTemplate(TemplateModule m, string template, Dictionary<string, TemplateField> fields, List<string> errors)
    {
        var mc = m.Code;
        if (m.Kind == ModuleKind.Extension) { errors.Add($"{mc}: 擴充模組的標題取自既有資料，不能設標題樣板"); return; }
        var (parts, error) = TitleTemplate.Parse(template);
        if (error is not null) { errors.Add($"{mc}: {error}"); return; }
        foreach (var code in parts.Where(p => p.Token is not null).Select(p => p.Token!).Distinct())
        {
            if (!fields.TryGetValue(code, out var f)) errors.Add($"{mc}: 標題樣板引用了不存在的欄位 {code}");
            else if (!TitleTemplate.AllowedTypes.Contains(f.Type)) errors.Add($"{mc}: 標題樣板不能引用 {code}（{TitleTemplate.AllowedTypesText}）");
        }
    }

    private static void ValidateModule(TemplateModule m, Dictionary<string, TemplateModule> modules, List<string> errors, bool codeFormat)
    {
        var mc = m.Code;
        if (!HasZhTw(m.Name)) errors.Add($"{mc}: 名稱必須有繁體中文");
        CheckLocales(m.Name, $"{mc}.name", codeFormat, errors);
        if (m.Section is { } section) CheckSection(section, $"{mc}.section", codeFormat, errors);
        if (!Enum.IsDefined(m.Kind)) errors.Add($"{mc}: 模組種類不正確");
        if (m.Blocks.Count == 0) errors.Add($"{mc}: 至少要有一個區塊");

        var blockCodes = new HashSet<string>();
        var fields = new Dictionary<string, TemplateField>();
        var optionCodes = new HashSet<string>();
        foreach (var b in m.Blocks)
        {
            if (!Code().IsMatch(b.Code ?? "")) errors.Add($"{mc}: 區塊代號 {b.Code} 格式錯誤");
            else if (!blockCodes.Add(b.Code!)) errors.Add($"{mc}: 區塊代號重複 {b.Code}");
            if (!HasZhTw(b.Label)) errors.Add($"{mc}: 區塊 {b.Code} 的名稱必須有繁體中文");
            CheckLocales(b.Label, $"{mc}.blocks.{b.Code}.label", codeFormat, errors);
            // 技術範圍（null 合法：開啟時用新區塊的欄數）；生效的上限在開啟時夾
            if (b.Columns is { } cols && (cols < 1 || cols > PolicyCatalog.FormMaxColumns.Max))
                errors.Add($"{mc}: 區塊 {b.Code} 的每列欄數必須是 1 到 {PolicyCatalog.FormMaxColumns.Max}");

            foreach (var f in b.Fields)
            {
                var at = $"{mc}.{f.Code}";
                if (!Code().IsMatch(f.Code ?? "")) errors.Add($"{at}: 欄位代號格式錯誤");
                else if (!fields.TryAdd(f.Code!, f)) errors.Add($"{at}: 欄位代號重複");
                if (!Enum.IsDefined(f.Type)) errors.Add($"{at}: 欄位型別不正確");
                if (!HasZhTw(f.Label)) errors.Add($"{at}: 標籤必須有繁體中文");
                CheckLocales(f.Label, $"{at}.label", codeFormat, errors);
                // 舊版程式讀範本不拒絕未知屬性，格式 1 帶了旗標會被靜默丟掉（欄位變成 AI 看得到），所以整份拒絕（名稱多語設計 §8.1）
                if (f.ExcludeFromAi is not null && !codeFormat)
                    errors.Add($"{at}.excludeFromAi: 範本格式 {TemplatePackage.CurrentFormatVersion} 才支援");
                if (f.Config.ValueKind != JsonValueKind.Object) errors.Add($"{at}: 設定必須是物件");
                foreach (var o in f.Options)
                {
                    if (!OptionCode().IsMatch(o.Code ?? "")) errors.Add($"{at}: 選項代號 {o.Code} 格式錯誤");
                    else if (!optionCodes.Add(o.Code!)) errors.Add($"{at}: 選項代號重複 {o.Code}");
                    if (!HasZhTw(o.Label)) errors.Add($"{at}: 選項 {o.Code} 的名稱必須有繁體中文");
                    CheckLocales(o.Label, $"{at}.options.{o.Code}", codeFormat, errors);
                }
            }
        }

        if (m.TitleField is null)
        {
            // 擴充模組的標題取自既有資料，沒有自己的標題欄位
            if (m.Kind != ModuleKind.Extension) errors.Add($"{mc}: 標題欄位 {m.TitleField} 不存在");
        }
        else if (!fields.TryGetValue(m.TitleField, out var title))
            errors.Add($"{mc}: 標題欄位 {m.TitleField} 不存在");
        else if (title.Type is not (FieldType.Text or FieldType.AutoNumber))
            errors.Add($"{mc}: 標題欄位 {m.TitleField} 必須是 text 或 autonumber");
        if (m.TitleTemplate is { } template) ValidateTitleTemplate(m, template, fields, errors);

        foreach (var f in m.Blocks.SelectMany(b => b.Fields))
            ValidateFieldConfig(m, f, fields, modules, errors);

        for (var i = 0; i < m.Rules.Count; i++)
        {
            ValidateRule(m, m.Rules[i], $"{mc}: 規則 {i + 1}", fields, blockCodes, errors);
            CheckLocales(m.Rules[i].Message, $"{mc}.rules[{i}].message", codeFormat, errors);
        }

        foreach (var v in m.Views)
        {
            // 刻意用繁中（#66）：範本驗證是靜態檢查，套件文字以繁中為準（判斷 12），同一批錯誤句全是繁中固定句。
            var at = $"{mc}: 檢視「{v.Name?.Resolve(I18nText.FallbackLocale)}」";
            if (!HasZhTw(v.Name)) errors.Add($"{at}的名稱必須有繁體中文");
            CheckLocales(v.Name, $"{mc}.views", codeFormat, errors);
            foreach (var c in v.Columns.Where(c => !fields.ContainsKey(c)))
                errors.Add($"{at}的欄 {c} 不存在");
            foreach (var s in v.Sort)
            {
                if (s.Field is null || !fields.ContainsKey(s.Field)) errors.Add($"{at}的排序欄位 {s.Field} 不存在");
                if (s.Order is not ("asc" or "desc")) errors.Add($"{at}的排序方向必須是 asc 或 desc");
            }
            if (v.Filter is { } filter)
            {
                ValidateCondition(filter, fields, $"{at}的篩選", errors);
                ValidateViewFilterFields(filter, fields, $"{at}的篩選", errors);
            }
            ValidateViewDisplay(v, at, fields, errors);
        }

        var isDetail = m.Blocks.SelectMany(b => b.Fields).Any(IsDetailReference);
        ValidateSubject(m, fields, isDetail, errors);
        if (isDetail && m.Permissions.Count > 0) errors.Add($"{mc}: 明細模組不能設定權限（沿用表頭）");
        foreach (var perm in m.Permissions)
        {
            if (string.IsNullOrWhiteSpace(perm.Group)) errors.Add($"{mc}: 權限的群組代碼不能空白");
            if (perm.Privileges is null) errors.Add($"{mc}: 權限 {perm.Group} 缺少 privileges");
            if (perm.Scope is { } scope && !Enum.IsDefined(scope)) errors.Add($"{mc}: 權限 {perm.Group} 的資料範圍不正確");
        }
    }

    /// <summary>
    /// 公式算出的型別和 resultType 不符時回傳設計器的訊息（#99，比對邏輯是 <see cref="FieldRules.ResultTypeMatches"/>，和設計器同一份）。
    /// 把範本欄位代號換成暫時的欄位 Id 後交給 <see cref="FormulaParser"/>；公式本身不能解析、或引用不在 <paramref name="scope"/> 的欄位時回 null，那些由其他檢查報。
    /// </summary>
    internal static string? FormulaResultTypeMismatch(TemplateField f, IReadOnlyDictionary<string, TemplateField> scope)
    {
        if (f.Type != FieldType.Formula || FormulaOf(f) is not { } formula) return null;
        var ids = new Dictionary<string, long>();
        var module = new Module { Blocks = [new Block()] };
        foreach (var (code, g) in scope)
        {
            var id = ids.Count + 1L;
            ids[code] = id;
            module.Blocks[0].Fields.Add(new Field
            {
                Id = id, Type = g.Type, Status = g.Active == false ? FieldStatus.Inactive : FieldStatus.Active,
                Config = new FieldConfig { ResultType = g.Config.ValueKind == JsonValueKind.Object ? ConfigString(g.Config, "resultType") : null }
            });
        }
        var unknown = false;
        var withIds = Domain.Formulas.FormulaReferences.Replace(formula, code =>
        {
            // 彙總欄位的結果型別開啟時由彙總對象重推導（FieldRules），套件寫的不準，引用它的公式不比對
            if (ids.TryGetValue(code, out var id) && scope[code].Type != FieldType.Rollup) return id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            unknown = true;
            return null;
        });
        if (unknown) return null;
        var parsed = FormulaParser.Parse(withIds, module);
        if (parsed.Error is not null) return null;
        return FieldRules.ResultTypeMatches(parsed.Type, ConfigString(f.Config, "resultType")) ? null : FieldRules.ResultTypeMismatchError;
    }

    private static void ValidateFieldConfig(
        TemplateModule m, TemplateField f, Dictionary<string, TemplateField> fields,
        Dictionary<string, TemplateModule> modules, List<string> errors)
    {
        var at = $"{m.Code}.{f.Code}";
        var config = f.Config;
        if (config.ValueKind != JsonValueKind.Object) return;

        if (f.Type != FieldType.Formula && HasValue(config, "formula")) errors.Add($"{at}: 只有公式欄位可以設定公式");
        if (f.Type != FieldType.Rollup && HasValue(config, "rollup")) errors.Add($"{at}: 只有彙總欄位可以設定彙總");

        if (FormulaOf(f) is { } formula)
            foreach (var code in FormulaCodes(formula).Where(c => !fields.ContainsKey(c)).Distinct())
                errors.Add($"{at}: 公式引用了不存在的欄位 {code}");
        if (FormulaOf(f) is { } parentFormula && ParentFormulaCodes(parentFormula).Distinct().ToList() is { Count: > 0 } parentCodes)
        {
            // 明細公式引用表頭（s3c K-03）：只能在明細模組、表頭欄位要存在且不是彙總（彙總在明細之後才算，形成公式循環）
            var headerCode = m.Blocks.SelectMany(b => b.Fields).FirstOrDefault(x => ConfigString(x.Config, "relation") == "detail") is { } link
                && ConfigObject(link.Config, "refTarget") is { } rt ? ConfigString(rt, "key") : null;
            if (headerCode is null || !modules.TryGetValue(headerCode, out var header))
                errors.Add($"{at}: 只有明細模組的公式能引用表頭欄位（$parent）");
            else
                foreach (var code in parentCodes)
                {
                    var target = header.Blocks.SelectMany(b => b.Fields).FirstOrDefault(x => x.Code == code);
                    if (target is null) errors.Add($"{at}: 公式引用了不存在的表頭欄位 {code}");
                    else if (target.Type == FieldType.Rollup) errors.Add($"{at}: 公式循環：明細公式不能引用表頭的彙總欄位 {code}");
                }
        }

        if (f.Type == FieldType.Formula && !FieldRules.IsFormulaResultType(ConfigString(config, "resultType")))
            errors.Add($"{at}: {FieldRules.ResultTypeError}");
        else if (FormulaResultTypeMismatch(f, fields) is { } mismatch)
            errors.Add($"{at}: {mismatch}");

        if (config.TryGetProperty("defaultValue", out var dv))
            foreach (var code in OptionRefs(f, dv).Where(c => f.Options.All(o => o.Code != c)))
                errors.Add($"{at}: 預設值引用了不存在的選項 opt_{code}");

        if (RollupOf(f) is { } rollup)
        {
            var sourceName = ConfigString(rollup, "sourceField");
            var source = Resolve(sourceName, modules);
            if (source is null) errors.Add($"{at}: 彙總來源欄位 {sourceName} 不存在");
            else if (source.Value.Field.Type != FieldType.Reference) errors.Add($"{at}: 彙總來源欄位 {sourceName} 不是參照欄位");

            var aggregateName = ConfigString(rollup, "aggregateField");
            if (aggregateName is not null)
            {
                var aggregate = Resolve(aggregateName, modules);
                if (aggregate is null) errors.Add($"{at}: 彙總對象欄位 {aggregateName} 不存在");
                else if (source is not null && aggregate.Value.Module != source.Value.Module)
                    errors.Add($"{at}: 彙總對象欄位 {aggregateName} 必須在來源模組");
            }

            if (source is not null && ConfigObject(rollup, "condition") is { } condition)
                ValidateCondition(condition, FieldsOf(source.Value.Module), $"{at}: 彙總條件", errors);
        }

        if (ConfigString(config, "parentDefaultField") is { } parent && Resolve(parent, modules) is null)
            errors.Add($"{at}: 表頭欄位 {parent} 不存在");
    }

    private static void ValidateRule(
        TemplateModule m, TemplateRule rule, string at, Dictionary<string, TemplateField> fields,
        HashSet<string> blockCodes, List<string> errors)
    {
        if (!Enum.IsDefined(rule.Kind)) errors.Add($"{at}的種類不正確");
        if (rule.Targets.Count == 0) errors.Add($"{at}沒有目標");
        var targetFields = new List<TemplateField>();
        foreach (var t in rule.Targets)
        {
            if (t == "*") continue;
            if (t.StartsWith("field:") && fields.TryGetValue(t[6..], out var tf)) targetFields.Add(tf);
            else if (!(t.StartsWith("block:") && blockCodes.Contains(t[6..]))) errors.Add($"{at}的目標 {t} 不存在");
        }

        // 選項限制：選項要屬於目標欄位；沒有欄位目標時退回整個模組
        var allowed = (targetFields.Count > 0 ? targetFields : m.Blocks.SelectMany(b => b.Fields))
            .SelectMany(f => f.Options).Select(o => o.Code).ToHashSet();
        foreach (var o in rule.Options.Where(o => !allowed.Contains(o)))
            errors.Add($"{at}的選項 {o} 不存在");

        // 其他種類存檔時訊息會被丟掉，收下會讓同版比對永遠有差異
        if (rule.Kind is not (RuleKind.Validation or RuleKind.Required) && rule.Message?.HasAnyText() == true)
            errors.Add($"{at}：只有驗證與必填規則能帶訊息");
        // 開啟時 SaveRules 會要求必填語系（開啟套件期間是繁中），匯入就擋，不收進目錄後才開不起來
        if ((rule.Kind == RuleKind.Validation || (rule.Kind == RuleKind.Required && rule.Message?.HasAnyText() == true)) && !HasZhTw(rule.Message))
            errors.Add($"{at}的訊息必須有繁體中文");

        if (rule.Condition.ValueKind != JsonValueKind.Undefined)
            ValidateCondition(rule.Condition, fields, $"{at}的條件", errors);
    }

    /// <summary>
    /// 條件裡的 field、fieldRef 是 fields 的代號；opt_ 值要屬於該條件欄位的選項。
    /// strict（整合彙總欄位的條件，套件格式 40）：形狀不對、下拉欄位的值不是 opt_&lt;代號&gt; 也報錯，不留到開啟時才失敗。
    /// </summary>
    internal static void ValidateCondition(JsonElement condition, Dictionary<string, TemplateField> fields, string at, List<string> errors, bool strict = false)
    {
        if (condition.ValueKind == JsonValueKind.Null) return;
        if (condition.ValueKind != JsonValueKind.Object)
        {
            errors.Add($"{at}格式錯誤");
            return;
        }
        if (strict && !IsWellFormed(condition))
        {
            errors.Add($"{at}格式錯誤：all、any 要是條件物件的陣列，每個條件要有 op，右邊是物件時只能是 {{\"fieldRef\": \"<欄位>\"}}");
            return;
        }
        foreach (var leaf in ConditionLeaves(condition))
        {
            var code = LeafField(leaf);
            if (code is null || !fields.TryGetValue(code, out var field))
            {
                errors.Add($"{at}引用了不存在的欄位 {code}");
                continue;
            }
            if (LeafFieldRef(leaf) is { } r)
            {
                if (!fields.TryGetValue(r, out var other)) errors.Add($"{at}引用了不存在的欄位 {r}");
                // 參照欄位比的是同一筆記錄：兩邊要指向同一個模組，且只收 eq、ne
                else if ((field.Type == FieldType.Reference || other.Type == FieldType.Reference)
                    && !(field.Type == FieldType.Reference && other.Type == FieldType.Reference && ConfigString(leaf, "op") is "eq" or "ne"
                        && ModuleTargetOf(field) is { } target && target == ModuleTargetOf(other)))
                    errors.Add($"{at}的參照欄位比較不成立：{code} 與 {r} 要指向同一個模組，且只能用 eq、ne");
            }
            if (leaf.TryGetProperty("value", out var value))
            {
                foreach (var o in OptionRefs(field, value).Where(o => field.Options.All(x => x.Code != o)))
                    errors.Add($"{at}引用了欄位 {code} 不存在的選項 opt_{o}");
                if (strict && IsOptionField(field) && LeafFieldRef(leaf) is null)
                    foreach (var v in (value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToList() : [value])
                                 .Where(v => v.ValueKind != JsonValueKind.Null && !(v.ValueKind == JsonValueKind.String && OptionReference().IsMatch(v.GetString()!))))
                        errors.Add($"{at}的欄位 {code} 是下拉選項，值要寫成 opt_<選項代號>，不能是 {v.GetRawText()}");
            }
        }
    }

    /// <summary>群組是條件物件的陣列；單一條件有 op，右邊是物件時只有一個字串 fieldRef。</summary>
    private static bool IsWellFormed(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object) return false;
        var props = e.EnumerateObject().ToList();
        if (props.Count == 1 && props[0].Name is "all" or "any")
            return props[0].Value.ValueKind == JsonValueKind.Array && props[0].Value.EnumerateArray().All(IsWellFormed);
        return ConfigString(e, "op") is not null
            && (ConfigArray(e, "value") is not { } list || list.EnumerateArray().All(x => x.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)))
            && (ConfigObject(e, "value") is not { } value || (LeafFieldRef(e) is not null && value.EnumerateObject().Count() == 1));
    }

    private static (string? App, string Key)? ModuleTargetOf(TemplateField f) =>
        ConfigObject(f.Config, "refTarget") is { } t && ConfigString(t, "kind") == ReferenceTarget.ModuleKind && ConfigString(t, "key") is { } key
            ? (ConfigString(t, "app"), key) : null;

    /// <summary>值（或陣列元素）裡 opt_&lt;代號&gt; 的選項代號；只有 enum、multienum 的值才是選項引用，其他型別的 "opt_…" 是一般文字。</summary>
    private static IEnumerable<string> OptionRefs(TemplateField field, JsonElement value)
    {
        if (!IsOptionField(field)) return [];
        var items = value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToList() : [value];
        return items.Where(e => e.ValueKind == JsonValueKind.String)
            .Select(e => OptionReference().Match(e.GetString()!)).Where(m => m.Success).Select(m => m.Groups[1].Value);
    }

    private static bool HasValue(JsonElement config, string name) =>
        config.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null;

    private static (TemplateModule Module, TemplateField Field)? Resolve(string? qualified, Dictionary<string, TemplateModule> modules)
    {
        if (SplitQualified(qualified) is not { } q || !modules.TryGetValue(q.Module, out var module)) return null;
        var field = module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Code == q.Field);
        return field is null ? null : (module, field);
    }

    private static Dictionary<string, TemplateField> FieldsOf(TemplateModule module)
    {
        var fields = new Dictionary<string, TemplateField>();
        foreach (var f in module.Blocks.SelectMany(b => b.Fields).Where(f => f.Code is not null)) fields.TryAdd(f.Code, f);
        return fields;
    }

    /// <summary>
    /// 語系鍵（名稱多語設計 §9 第 5 點，與套件同一規則）：範本格式 1 只收四語（同套件格式 2–9 的 <see cref="AppService.AppPackageValidator.FormatLocales"/>），
    /// 格式 2 只驗語系代碼格式（同套件格式 10，沒安裝的語系也收）。null 值也在這裡擋。
    /// </summary>
    private static void CheckLocales(I18nText? text, string at, bool codeFormat, List<string> errors)
    {
        if (text is null) return;
        if (text.Values.FirstOrDefault(kv => kv.Value is null) is { Key: { } nullKey }) errors.Add($"{at}: {Common.I18nNameRules.NullValue(nullKey)}");
        else if (UnsupportedLocale(text, codeFormat) is { } unknown) errors.Add($"{at}: 不支援的語系：{unknown}");
    }

    private static string? UnsupportedLocale(I18nText text, bool codeFormat) => codeFormat
        ? I18nText.InvalidLocale(text.Values.Keys)
        : text.Values.Keys.FirstOrDefault(k => !AppService.AppPackageValidator.FormatLocales.Contains(k));

    /// <summary>
    /// 模組的選單分區（名稱多語設計 §9 第 1 點；套件與範本共用）：選填，但有任何非空值時繁中必填（分組鍵是繁中）；語系鍵依格式、拒收 null 值、
    /// 語系鍵最多 <see cref="Common.I18nNameRules.MaxLocales"/> 個、每語系不超過 <see cref="ModuleRules.SectionMaxLength"/> 字。空字串的語系開啟時丟掉，不算錯。
    /// </summary>
    internal static void CheckSection(I18nText section, string at, bool codeFormat, List<string> errors)
    {
        if (section.Values.FirstOrDefault(kv => kv.Value is null) is { Key: { } nullKey }) { errors.Add($"{at}: {Common.I18nNameRules.NullValue(nullKey)}"); return; }
        if (section.Values.Count > Common.I18nNameRules.MaxLocales) { errors.Add($"{at}: {Common.I18nNameRules.TooManyLocales}"); return; }
        if (UnsupportedLocale(section, codeFormat) is { } unknown) { errors.Add($"{at}: 不支援的語系：{unknown}"); return; }
        if (section.Values.Values.Any(v => v.Trim().Length > 0) && !HasZhTw(section)) errors.Add($"{at}: {I18nText.FallbackLocale} 為必填");
        foreach (var (locale, _) in section.Values.Where(kv => kv.Value.Trim().Length > ModuleRules.SectionMaxLength))
            errors.Add($"{at}: {locale} 不能超過 {ModuleRules.SectionMaxLength} 字");
    }

    private static bool HasZhTw(I18nText? text) =>
        !string.IsNullOrWhiteSpace(text?.Values.GetValueOrDefault(I18nText.FallbackLocale));

    internal const string NullEntriesError = "範本格式錯誤：清單裡不能有 null";

    internal static bool HasNullEntries(TemplatePackage p) =>
        p.Modules.Any(m => m is null
            || m.Blocks.Any(b => b is null || b.Fields.Any(f => f is null || f.Options.Any(o => o is null)))
            || m.Rules.Any(r => r is null || r.Targets.Any(t => t is null) || r.Options.Any(o => o is null))
            || m.Views.Any(v => v is null || v.Columns.Any(c => c is null) || v.Sort.Any(s => s is null))
            || m.Permissions.Any(x => x is null));
}
