using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.PermissionService.Data;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.Rules;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.TemplateService;

/// <summary>
/// 匯出範本（決策 6）：模組加上以它為表頭的明細模組，id 換成代號（模組＝鍵、欄位＝Field.Key、區塊 b_&lt;id&gt;、選項 o_&lt;id&gt;），
/// 是 TemplateInstantiator 代號→id 替換的反向。表達不了的引用不匯出，記在 warnings。
/// </summary>
public sealed partial class TemplateExporter(IModuleRepository modules, IPermissionRepository permissions, IListViewRepository views, Common.RequestLocale requestLocale, Common.Localization.IMessageCatalog messages)
{
    /// <summary>module 要含子層（GetByKeyAsync includeChildren）。Errors 不為空時整份不能匯出（呼叫端回 409）。</summary>
    public async Task<(TemplatePackage Package, List<string> Errors)> ExportAsync(Module module, CancellationToken ct)
    {
        var members = new List<Module> { module };
        foreach (var (child, _) in await modules.ListDetailModulesAsync(module.Key, ct))
            if (members.All(m => m.Key != child.Key) && await modules.GetByKeyAsync(child.Key, includeChildren: true, ct) is { } full)
                members.Add(full);

        var exported = await ExportMembersAsync(members, m => m.Key, null, ct);
        return (new TemplatePackage(TemplatePackage.CurrentFormatVersion, module.Key, module.NameI18n, null, exported.Modules,
            exported.Warnings.Count > 0 ? exported.Warnings : null), exported.Errors);
    }

    /// <summary>
    /// 匯出一組模組。codeOf：模組在套件內的代號（範本用 Module.Key，應用程式用 AppModule.Code）。
    /// refTargets：參照目標的模組 Key → 套件內的 (代號, 應用程式) ；null 代表照範本的老做法保留 Module.Key，
    /// 回傳 null 代表表達不了（該欄位不匯出）。
    /// includeInactive：停用的欄位也匯出並標 active: false（共用主檔模組依歸屬匯出，§9）。
    /// external：套件外、但檔案裡能用符號表達的欄位與選項（共用主檔的基本欄位，例如帶值來源 bp/partner.phone、守衛 bp/partner.role）。
    /// </summary>
    public async Task<ExportedModules> ExportMembersAsync(
        List<Module> members, Func<Module, string> codeOf, Func<string, (string Code, string? App)?>? refTargets, CancellationToken ct,
        ExportCodes? codes = null, bool includeInactive = false, AppReportCodec.Names? external = null,
        Func<string, string?>? templateOf = null)
    {
        var ctx = new Context(members, codeOf, refTargets, codes ?? ExportCodes.Default, requestLocale.Current, messages, includeInactive, external, templateOf);
        var groups = (await permissions.ListGroupsAsync(ct)).OrderBy(g => g.Id).ToList();
        var result = new List<TemplateModule>();
        var fieldIds = new Dictionary<TemplateField, long>(ReferenceEqualityComparer.Instance);
        var fieldWarnings = new Dictionary<long, List<string>>();
        var errors = new List<string>();
        TemplateField Tracked(Field f, TemplateField exported)
        {
            fieldIds[exported] = f.Id;
            return exported;
        }
        JsonElement Config(Field f)
        {
            var before = ctx.Warnings.Count;
            var config = ctx.Config(f);
            if (ctx.Warnings.Count > before) fieldWarnings[f.Id] = ctx.Warnings[before..];
            return config;
        }
        foreach (var m in members)
        {
            var blocks = Blocks(m).Select(b => new TemplateBlock(ctx.BlockCode(b.Id), b.LabelI18n, b.Collapsed,
                ctx.FieldsOf(b).Where(f => ctx.Exported.Contains(f.Id))
                    .Select(f => Tracked(f, new TemplateField(ctx.FieldCode(f), f.Type, f.LabelI18n, Config(f), ActiveOptions(f)
                        .Select(o => new TemplateOption(ctx.OptionCode(o.Id), o.LabelI18n, o.Color)).ToList(),
                        f.Status == FieldStatus.Active ? null : false, f.ExcludeFromAi ? true : null))).ToList(), b.Columns)).ToList();
            var rules = m.Rules.OrderBy(r => r.Sequence).Select((r, i) => ctx.Rule(m, r, i)).OfType<TemplateRule>().ToList();
            var shared = (await views.ListByScopeAsync(m.Id, null, ct)).OrderBy(v => v.Id).Select(ctx.View).OfType<TemplateView>().ToList();
            var title = m.TitleFieldId is { } t && ctx.Exported.Contains(t) ? ctx.FieldCode(ctx.Fields[t]) : null;
            // 標題樣板存欄位 Id，匯出換成代號；樣板用到的欄位不能停用，所以一定都有匯出
            var titleTemplate = m.TitleTemplate is null ? null : Domain.Modules.TitleTemplate.Map(m.TitleTemplate,
                id => long.TryParse(id, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var fid) && ctx.Exported.Contains(fid) ? ctx.FieldCode(ctx.Fields[fid]) : null);
            // 資料範圍依據：寫不出來的（貢獻欄位、參照目標表達不了）不能當成沒設定——那會讓重新開啟後改用建立者判斷範圍，整份拒絕（hr1b 審查 r1 必修 1）
            string? SubjectCode(long? id)
            {
                if (id is not { } f) return null;
                if (ctx.Exported.Contains(f)) return ctx.FieldCode(ctx.Fields[f]);
                var label = m.Blocks.SelectMany(b => b.Fields).FirstOrDefault(x => x.Id == f)?.LabelI18n.Resolve(requestLocale.Current) ?? $"#{f}";
                errors.Add(messages.Get(requestLocale.Current, Common.MessageText.ExportSubjectFieldNotExported, m.NameI18n.Resolve(requestLocale.Current), label));
                return null;
            }
            var subject = m.SubjectPersonFieldId is null && m.SubjectDepartmentFieldId is null
                ? null : new TemplateSubject(SubjectCode(m.SubjectPersonFieldId), SubjectCode(m.SubjectDepartmentFieldId));
            result.Add(new TemplateModule(codeOf(m), m.Key, m.NameI18n, m.Icon, m.SectionText(), m.Kind, m.HostEntityKey, title,
                blocks, rules, shared, IsDetail(m) ? [] : await PermissionsAsync(m, groups, ct), TitleTemplate: titleTemplate,
                TasksEnabled: m.TasksEnabled ? null : false, Subject: subject)
            {
                // 複製記錄（s4p2 K-04）：重設欄位換回代號；沒匯出的欄位（貢獻等）略過——少重設一欄只會多帶值，不會放寬權限
                Copy = m.Copy is { } copy ? new TemplateCopy(copy.Enabled,
                    copy.ResetFieldIds.Where(ctx.Exported.Contains).Select(id => ctx.FieldCode(ctx.Fields[id])).ToList()) : null
            });
        }
        return new ExportedModules(result, ctx.Warnings, ctx.Names()) { FieldIds = fieldIds, FieldWarnings = fieldWarnings, Errors = errors };
    }

    /// <summary>只有群組層的動作權限與資料範圍；個人、欄位層、選項範圍不匯出。</summary>
    private async Task<List<TemplatePermission>> PermissionsAsync(Module m, List<PermissionGroup> groups, CancellationToken ct)
    {
        var rows = await permissions.LoadModuleRowsAsync(m, ct);
        var none = new PrivilegesDto(false, false, false, false, false, false, false);
        return groups
            .Select(g => (g.Key, Privileges: rows.GroupPrivileges.FirstOrDefault(p => p.GroupId == g.Id)?.ToDto() ?? none,
                rows.Scopes.FirstOrDefault(s => s.GroupId == g.Id)?.Scope))
            .Where(x => !x.Privileges.IsEmpty || x.Scope is not null)
            .Select(x => new TemplatePermission(x.Key, x.Privileges, x.Scope)).ToList();
    }

    public sealed record ExportedModules(List<TemplateModule> Modules, List<string> Warnings, AppReportCodec.Names Names)
    {
        /// <summary>欄位 Id → 限定欄位名（只含實際匯出的）。</summary>
        public Func<long, string?> Field => Names.Field;

        /// <summary>匯出的欄位定義（比物件參考，不比內容）→ 欄位 Id：代號可能重複時仍分得出是哪一個欄位。</summary>
        public Dictionary<TemplateField, long> FieldIds { get; init; } = [];

        /// <summary>欄位 Id → 欄位有匯出、但某些設定表達不了而拿掉的警告（<see cref="Warnings"/> 的一部分）：只取一部分欄位的呼叫端用來挑出相關的。</summary>
        public Dictionary<long, List<string>> FieldWarnings { get; init; } = [];

        /// <summary>不為空時整份不能匯出：資料範圍依據寫不出來（hr1b 審查 r1 必修 1）。</summary>
        public List<string> Errors { get; init; } = [];
    }

    private static bool IsDetail(Module m) =>
        m.Blocks.SelectMany(b => b.Fields).Any(f => f is { Type: FieldType.Reference, Status: FieldStatus.Active }
            && f.Config.Relation == ReferenceRelation.Detail);

    private static IEnumerable<Block> Blocks(Module m) => m.Blocks.OrderBy(b => b.Sequence).ThenBy(b => b.Id);

    private static IEnumerable<Field> ActiveFields(Block b) =>
        b.Fields.Where(f => f.Status == FieldStatus.Active).OrderBy(f => f.Sequence).ThenBy(f => f.Id);

    private static IEnumerable<FieldOption> ActiveOptions(Field f) => f.Options.Where(o => o.Active).OrderBy(o => o.Sequence).ThenBy(o => o.Id);

    [GeneratedRegex(@"^opt_(\d+)$")]
    private static partial Regex OptionReference();

    private sealed class Context
    {
        private readonly HashSet<long> _allFieldIds;
        private readonly Dictionary<long, Module> _moduleOf = new();
        private readonly HashSet<long> _options;
        private readonly HashSet<long> _blocks;

        /// <summary>套件內匯出候選的欄位：啟用中的（includeInactive 時含停用的）。</summary>
        public Dictionary<long, Field> Fields { get; } = new();

        /// <summary>實際匯出的欄位：啟用中，且沒有因為無法表達的引用被略過。</summary>
        public HashSet<long> Exported { get; }

        public List<string> Warnings { get; } = [];

        private readonly Func<Module, string> _codeOf;
        private readonly Func<string, (string Code, string? App)?>? _refTargets;
        private readonly Dictionary<long, Field> _allFields = new();
        private readonly Dictionary<long, long> _optionOwner = new();

        private readonly LocaleContext _lc;
        private readonly ExportCodes _codes;
        private readonly bool _includeInactive;
        private readonly AppReportCodec.Names? _external;
        private readonly Func<string, string?>? _templateOf;
        private readonly Common.Localization.IMessageCatalog _messages;

        public IEnumerable<Field> FieldsOf(Block b) => _includeInactive
            ? b.Fields.Where(f => f.Status is FieldStatus.Active or FieldStatus.Inactive).OrderBy(f => f.Sequence).ThenBy(f => f.Id)
            : ActiveFields(b);

        public string FieldCode(Field f) => _codes.Field(f);
        public string BlockCode(long id) => _codes.Block(id);
        public string OptionCode(long id) => _codes.Option(id);

        public Context(List<Module> members, Func<Module, string> codeOf, Func<string, (string Code, string? App)?>? refTargets, ExportCodes codes, LocaleContext lc,
            Common.Localization.IMessageCatalog messages, bool includeInactive = false, AppReportCodec.Names? external = null,
            Func<string, string?>? templateOf = null)
        {
            _lc = lc;
            _templateOf = templateOf;
            _messages = messages;
            _codes = codes;
            _includeInactive = includeInactive;
            _external = external;
            _codeOf = codeOf;
            _refTargets = refTargets;
            var all = members.SelectMany(m => m.Blocks.SelectMany(b => b.Fields).Select(f => (m, f))).ToList();
            _allFieldIds = all.Select(x => x.f.Id).ToHashSet();
            foreach (var (m, f) in all.Where(x => x.f.Status == FieldStatus.Active || includeInactive && x.f.Status == FieldStatus.Inactive))
            {
                Fields[f.Id] = f;
                _moduleOf[f.Id] = m;
            }
            _options = Fields.Values.SelectMany(ActiveOptions).Select(o => o.Id).ToHashSet();
            foreach (var f in Fields.Values)
                foreach (var o in ActiveOptions(f)) _optionOwner[o.Id] = f.Id;
            _blocks = members.SelectMany(m => m.Blocks).Select(b => b.Id).ToHashSet();
            Exported = Fields.Keys.Where(id => !codes.Excluded.Contains(id)).ToHashSet();

            // 略過一個欄位可能讓依賴它的欄位也表達不了，重複到穩定
            var ordered = members.SelectMany(m => Blocks(m).SelectMany(FieldsOf)).ToList();
            for (var changed = true; changed;)
            {
                changed = false;
                foreach (var f in ordered.Where(f => Exported.Contains(f.Id)))
                    if (WhyOmit(f) is { } reason)
                    {
                        Exported.Remove(f.Id);
                        Warnings.Add(reason);
                        changed = true;
                    }
            }
        }

        private string Label(Field f) => f.LabelI18n.Resolve(_lc);

        private string Text(string key, params object[] args) => _messages.Get(_lc, key, args);

        private string Code(long fieldId) => _codes.Field(Fields[fieldId]);

        private string Qualified(long fieldId) => $"{_codeOf(_moduleOf[fieldId])}.{_codes.Field(Fields[fieldId])}";

        /// <summary>報表、狀態機、轉換用的 Id → 代號查表；只認實際匯出的欄位，其餘交給 external（沒有就是表達不了）。</summary>
        public AppReportCodec.Names Names()
        {
            var own = new AppReportCodec.Names(
                key => _moduleOf.Values.FirstOrDefault(m => m.Key == key) is { } m ? _codeOf(m) : null,
                id => Exported.Contains(id) ? Qualified(id) : null,
                (fieldId, optionId) => _optionOwner.TryGetValue(optionId, out var owner) && owner == fieldId ? _codes.Option(optionId) : null,
                id => Fields.TryGetValue(id, out var f) && IsOptionField(f),
                id => Fields.TryGetValue(id, out var f) && f.Type is FieldType.Reference or FieldType.User ? f.Type : null);
            return _external is null ? own : AppReportCodec.Names.Or(own, _external);
        }

        /// <summary>帶值來源、守衛欄位：套件內匯出的用限定名，套件外的看 external。</summary>
        private string? Symbol(long fieldId) => Exported.Contains(fieldId) ? Qualified(fieldId) : _external?.Field(fieldId);

        /// <summary>查表（s2g1 C-01）的欄位 Id 換回代號；任一個表達不了回 null（整條不匯出）。</summary>
        private JsonObject? Lookup(Field owner, LookupConfig lookup)
        {
            var ok = true;
            // 下拉欄位的常數存 opt_<Id>，匯出換回選項代號（s4p2 C-01）；換不到就不匯出這個查表（不能變成比不到）。
            // 只有比對欄位是下拉時才換：文字等其他欄位的常數剛好長得像 opt_<數字> 也原樣匯出
            JsonNode? LookupConst(long fieldId, JsonElement c)
            {
                var isEnum = Fields.TryGetValue(fieldId, out var matchField) ? matchField.Type == FieldType.Enum : _external?.IsOptionField(fieldId) == true;
                if (!isEnum || c.ValueKind != JsonValueKind.String || c.GetString() is not { } text || !text.StartsWith("opt_", StringComparison.Ordinal)
                    || !long.TryParse(text.AsSpan(4), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var optionId))
                    return JsonNode.Parse(c.GetRawText());
                if ((OptionCodeOrNull(optionId) ?? _external?.Option(fieldId, optionId)) is { } code) return code;
                ok = false;
                return null;
            }
            string External(long id) { if (Symbol(id) is { } s) return s; ok = false; return ""; }
            string Own(long id, bool parent)
            {
                if (Exported.Contains(id) && (parent || _moduleOf[id] == _moduleOf[owner.Id])) return (parent ? "$parent." : "") + Code(id);
                ok = false;
                return "";
            }
            // 只做啟用過濾（格式 24）：沒有查表模組與條件，只寫啟用欄位
            if (lookup.OnlyActive())
                return Symbol(lookup.ActiveFieldId!.Value) is { } only ? new JsonObject { ["activeField"] = only } : null;
            var match = new JsonArray();
            foreach (var item in lookup.Match)
            {
                var converted = new JsonObject { ["field"] = External(item.FieldId) };
                if (item.EqSpecial is { } special) converted["eq"] = special;
                else if (item.EqFieldId is { } eq) converted["eq"] = Own(eq, item.EqParent);
                else converted["const"] = item.Const is { } c ? LookupConst(item.FieldId, c) : null;
                match.Add(converted);
            }
            var first = lookup.Match.Count > 0 ? Symbol(lookup.Match[0].FieldId) : null;
            if (first is null) return null;
            var result = new JsonObject { ["module"] = first[..first.LastIndexOf('.')], ["match"] = match };
            if (lookup.Date is { } date)
            {
                result["date"] = new JsonObject { ["field"] = External(date.FieldId), ["onOrBefore"] = Own(date.OnOrBeforeFieldId, date.Parent) };
                if (date.OrToday) result["date"]!["orToday"] = true;
            }
            if (lookup.ValueIsSelf) result["value"] = LookupConfig.SelfValue;
            else if (lookup.ValueFieldId is { } value) result["value"] = External(value);
            if (lookup.CandidateFieldId is { } candidates) result["candidates"] = External(candidates);
            if (lookup.Baseline is { } baseline)
            {
                var converted = new JsonObject();
                if (baseline.RefFieldId is { } refId) { converted["ref"] = Own(refId, false); converted["field"] = External(baseline.FieldId); }
                else converted["field"] = Own(baseline.FieldId, false);
                if (baseline.Value is { } v) converted["value"] = JsonNode.Parse(v.GetRawText());
                if (baseline.OnFieldId is { } on) converted["on"] = Own(on, false);
                result["baseline"] = converted;
            }
            if (lookup.ActiveFieldId is { } active) result["activeField"] = External(active);
            if (lookup.Except) result["except"] = true;
            if (lookup.AsSystem) result["asSystem"] = true;
            return ok ? result : null;
        }

        /// <summary>位數來源（s2g1 C-02）換回代號；任一個表達不了回 null。</summary>
        private JsonObject? ScaleFrom(Field owner, ScaleFromConfig scale)
        {
            var result = new JsonObject();
            if (scale.Via is { Count: > 0 } via)
            {
                if (!Exported.Contains(via[0]) || !scale.Parent && _moduleOf[via[0]] != _moduleOf[owner.Id]) return null;
                var hops = new JsonArray { (scale.Parent ? "$parent." : "") + Code(via[0]) };
                foreach (var id in via.Skip(1))
                {
                    if (Symbol(id) is not { } hop) return null;
                    hops.Add(hop);
                }
                if (Symbol(scale.FieldId) is not { } target) return null;
                result["via"] = hops;
                result["field"] = target;
            }
            else
            {
                if (!Exported.Contains(scale.FieldId) || !scale.Parent && _moduleOf[scale.FieldId] != _moduleOf[owner.Id]) return null;
                result["field"] = (scale.Parent ? "$parent." : "") + Code(scale.FieldId);
            }
            if (scale.Reject) result["reject"] = true;
            return result;
        }

        public string? OptionCodeOrNull(long optionId) => _options.Contains(optionId) ? _codes.Option(optionId) : null;

        private string? WhyOmit(Field f)
        {
            var unresolved = Text(Common.MessageText.ExportFieldRefUnresolved, Label(f));
            // 範本（沒有 refTargets）表達不了明細追溯，匯入也會拒絕（D-17）；應用程式套件照常匯出
            if (_refTargets is null && ReferenceRelations.IsTrace(f.Config.Relation))
                return Text(Common.MessageText.ExportFieldLineTraceUnsupported, Label(f));
            if (_refTargets is not null && f.Type == FieldType.Reference && f.Config.RefTarget is { Kind: ReferenceTarget.ModuleKind } target
                && _refTargets(target.Key) is null)
            {
                return _templateOf?.Invoke(target.Key) is { } templateId
                    ? Text(Common.MessageText.ExportRefToTemplate, Label(f), templateId)
                    : Text(Common.MessageText.ExportFieldRefOutsidePackages, Label(f));
            }
            if (f.Config.Formula is { } formula
                && Domain.Formulas.FormulaReferences.FieldIds(formula).Concat(Domain.Formulas.FormulaReferences.ParentFieldIds(formula))
                    .Any(id => !Exported.Contains(id)))
                return unresolved;
            if (f.Type == FieldType.Rollup && f.Config.Rollup is { } rollup)
            {
                if (!_allFieldIds.Contains(rollup.SourceFieldId)) return Text(Common.MessageText.ExportFieldRollupOutside, Label(f));
                if (!Exported.Contains(rollup.SourceFieldId)
                    || rollup.AggregateFieldId is { } agg && !Exported.Contains(agg)
                    || rollup.Condition is { ValueKind: JsonValueKind.Object } c && Condition(c) is null)
                    return unresolved;
            }
            return null;
        }

        /// <summary>FieldConfig 的 JSON，id 換成代號：formula、下拉欄位的 defaultValue、rollup、parentDefaultFieldId。</summary>
        public JsonElement Config(Field f)
        {
            var node = JsonSerializer.SerializeToNode(f.Config, TemplateJson.Options)!.AsObject();
            if (f.Config.Formula is { } formula)
                node["formula"] = Domain.Formulas.FormulaReferences.Replace(formula,
                    t => Domain.Formulas.FormulaReferences.IsId(t) ? Code(long.Parse(t, System.Globalization.CultureInfo.InvariantCulture))
                        : Domain.Formulas.FormulaReferences.ParentIdOf(t) is { } parentId ? Domain.Formulas.FormulaReferences.ParentPrefix + Code(parentId)
                        : null);
            if (node["defaultValue"] is { } dv && IsOptionField(f))
            {
                if (OptionValue(dv) is { } converted) node["defaultValue"] = converted;
                else
                {
                    node.Remove("defaultValue");
                    Warnings.Add(Text(Common.MessageText.ExportDefaultOptionInactive, Label(f)));
                }
            }
            if (f.Config.Rollup is { } rollup)
            {
                var converted = new JsonObject
                {
                    ["sourceField"] = Qualified(rollup.SourceFieldId),
                    ["function"] = node["rollup"]!["function"]!.DeepClone()
                };
                if (rollup.AggregateFieldId is { } agg) converted["aggregateField"] = Qualified(agg);
                if (rollup.Condition is { ValueKind: JsonValueKind.Object } condition) converted["condition"] = Condition(condition);
                node["rollup"] = converted;
            }
            if (_refTargets is not null && node["refTarget"] is JsonObject refTarget
                && refTarget["kind"]?.GetValue<string>() == ReferenceTarget.ModuleKind && refTarget["key"]?.GetValue<string>() is { } targetKey
                && _refTargets(targetKey) is { } resolved)
            {
                refTarget["key"] = resolved.Code;
                if (resolved.App is not null) refTarget["app"] = resolved.App;
            }
            if (f.Config.Fill is { } fill)
            {
                var map = new JsonArray();
                foreach (var entry in fill.Map)
                    if (Symbol(entry.From) is { } from && Exported.Contains(entry.To) && _moduleOf[entry.To] == _moduleOf[f.Id])
                    {
                        var exported = new JsonObject { ["from"] = from, ["to"] = Code(entry.To) };
                        if (entry.Convert is { } convert)
                        {
                            // 換算因數：本模組欄位代號或「$parent.表頭欄位代號」；匯不出去就整筆不匯出（少了因數會帶出沒換算的值）
                            string? Factor(FillFactor? x) => x is null ? null
                                : Exported.Contains(x.FieldId) && (x.Parent || _moduleOf[x.FieldId] == _moduleOf[f.Id]) ? (x.Parent ? "$parent." : "") + Code(x.FieldId) : "";
                            var (multiply, divide) = (Factor(convert.Multiply), Factor(convert.Divide));
                            if (multiply == "" || divide == "") continue;
                            var converted = new JsonObject();
                            if (multiply is not null) converted["multiply"] = multiply;
                            if (divide is not null) converted["divide"] = divide;
                            exported["convert"] = converted;
                        }
                        map.Add(exported);
                    }
                if (map.Count == fill.Map.Count) node["fill"] = new JsonObject { ["mode"] = fill.Mode, ["map"] = map };
                else
                {
                    node.Remove("fill");
                    Warnings.Add(Text(Common.MessageText.ExportFillSkipped, Label(f)));
                }
            }
            if (f.Config.RefGuard is { } guards)
            {
                node.Remove("refGuard");
                // 任一條件匯不出去就整個不匯出：只匯出一部分條件等於放寬守衛
                var exported = new List<JsonObject>();
                foreach (var guard in guards)
                {
                    if (Symbol(guard.FieldId) is not { } guarded) break;
                    if (guard.Eq is { } eq) { exported.Add(new JsonObject { ["field"] = guarded, ["eq"] = eq }); continue; }
                    var codes = guard.OptionIds.Select(id => OptionCodeOrNull(id) ?? _external?.Option(guard.FieldId, id)).ToList();
                    if (!codes.All(c => c is not null)) break;
                    exported.Add(new JsonObject { ["field"] = guarded, ["in"] = new JsonArray(codes.Select(c => (JsonNode?)JsonValue.Create(c)).ToArray()) });
                }
                if (exported.Count != guards.Count) Warnings.Add(Text(Common.MessageText.ExportRefGuardSkipped, Label(f)));
                else node["refGuard"] = exported is [{ } only] && guards[0].Eq is null ? only : new JsonArray(exported.Cast<JsonNode?>().ToArray());
            }
            if (f.Config.ParentFilter is { } filter)
            {
                node.Remove("parentFilter");
                if (Symbol(filter.SourceFieldId) is { } filterSource && Symbol(filter.TargetFieldId) is { } filterTarget)
                {
                    var converted = new JsonObject { ["sourceField"] = filterSource, ["targetField"] = filterTarget };
                    if (filter.Scope is not null) converted["scope"] = filter.Scope;
                    node["parentFilter"] = converted;
                }
                else Warnings.Add(Text(Common.MessageText.ExportParentFilterSkipped, Label(f)));
            }
            if (f.Config.LinePick is { } pick)
            {
                // 可手選追溯（s2g2 C-14）：headerGuard、where 換回限定名與選項代號，pickerFields 換回限定名；任一個解析不了整組不匯出
                node.Remove("linePick");
                var converted = new JsonObject();
                var ok = true;
                if (pick.HeaderGuard is { } hg)
                {
                    var codes = hg.OptionIds.Select(id => OptionCodeOrNull(id) ?? _external?.Option(hg.FieldId, id)).ToList();
                    if (Symbol(hg.FieldId) is { } guarded && codes.All(c => c is not null))
                        converted["headerGuard"] = new JsonObject { ["field"] = guarded, ["in"] = new JsonArray(codes.Select(c => (JsonNode?)JsonValue.Create(c)).ToArray()) };
                    else ok = false;
                }
                if (pick.Where is { } pw)
                {
                    var codes = pw.OptionIds.Select(id => OptionCodeOrNull(id) ?? _external?.Option(pw.FieldId, id)).ToList();
                    var via = pw.ViaFieldId is { } viaId ? Symbol(viaId) : null;
                    var compare = pw.CompareFieldId is { } compareId ? Symbol(compareId) : null;
                    if (Symbol(pw.FieldId) is { } whereField && codes.All(c => c is not null) && (pw.ViaFieldId is null || via is not null)
                        && (pw.CompareFieldId is null || compare is not null))
                    {
                        var w = new JsonObject();
                        if (via is not null) w["via"] = via;
                        w["field"] = whereField;
                        if (pw.Op is null) w["in"] = new JsonArray(codes.Select(c => (JsonNode?)JsonValue.Create(c)).ToArray());
                        else
                        {
                            w["op"] = pw.Op;
                            if (compare is not null) w["compareTo"] = new JsonObject { ["field"] = compare };
                            else w["value"] = pw.Value;
                        }
                        converted["where"] = w;
                    }
                    else ok = false;
                }
                if (pick.PickerFieldIds is { } pickers)
                {
                    if (pickers.All(Exported.Contains)) converted["pickerFields"] = new JsonArray(pickers.Select(x => (JsonNode?)JsonValue.Create(Code(x))).ToArray());
                    else ok = false;
                }
                // s3c K-07：任一欄位解析不了整個 linePick 不匯出（同上）
                if (pick.Multiple) converted["multiple"] = true;
                if (pick.RemainingOnly) converted["remainingOnly"] = true;
                if (pick.Match is { Count: > 0 } match)
                {
                    var pairs = match.Select(m => (Field: Symbol(m.FieldId), Eq: Symbol(m.EqFieldId))).ToList();
                    if (pairs.All(x => x.Field is not null && x.Eq is not null))
                        converted["match"] = new JsonArray(pairs.Select(x => (JsonNode?)new JsonObject { ["field"] = x.Field, ["eq"] = x.Eq }).ToArray());
                    else ok = false;
                }
                if (pick.Defaults is { Count: > 0 } defaults)
                {
                    var pairs = defaults.Select(m => (From: Symbol(m.From), To: Symbol(m.To))).ToList();
                    if (pairs.All(x => x.From is not null && x.To is not null))
                        converted["defaults"] = new JsonArray(pairs.Select(x => (JsonNode?)new JsonObject { ["from"] = x.From, ["to"] = x.To }).ToArray());
                    else ok = false;
                }
                if (ok) node["linePick"] = converted;
                else Warnings.Add(Text(Common.MessageText.ExportFillSkipped, Label(f)));
            }
            if (f.Config.Derive is { } derive)
            {
                // 追溯的 derive（s2g1 C-19；s2g2 起含可手選的套件欄位）：from、to 換回限定名；任一個解析不了整組不匯出
                node.Remove("derive");
                var maps = derive.Select(m => (From: Symbol(m.From), To: Symbol(m.To))).ToList();
                if (maps.All(m => m.From is not null && m.To is not null))
                    node["derive"] = new JsonArray(maps.Select(m => (JsonNode?)new JsonObject { ["from"] = m.From, ["to"] = m.To }).ToArray());
                else Warnings.Add(Text(Common.MessageText.ExportFillSkipped, Label(f)));
            }
            if (f.Config.TraceTotal is { } total)
            {
                // 履約欄位（s2e §4.4、§5.1）：上下限換回同模組欄位代號，accepts 原樣
                node.Remove("traceTotal");
                var converted = new JsonObject { ["manual"] = total.Manual };
                // 上下限引用的欄位沒匯出時限制會消失，要在匯出警告說清楚（#558）
                if (total.MaxFieldId is { } maxId)
                {
                    if (Exported.Contains(maxId)) converted["max"] = new JsonObject { ["field"] = Qualified(maxId).Split('.').Last() };
                    else Warnings.Add(Text(Common.MessageText.ExportTraceMaxSkipped, Label(f)));
                }
                if (total.MinFieldId is { } minId)
                {
                    if (Exported.Contains(minId)) converted["min"] = new JsonObject { ["field"] = Qualified(minId).Split('.').Last() };
                    else Warnings.Add(Text(Common.MessageText.ExportTraceMinSkipped, Label(f)));
                }
                converted["accepts"] = new JsonArray(total.Accepts.Select(a => (JsonNode?)new JsonObject { ["app"] = a.App, ["integration"] = a.Integration }).ToArray());
                node["traceTotal"] = converted;
            }
            if (f.Config.ToleranceFieldId is { } toleranceId)
            {
                // 容許比例欄位（s2f §8.2）：同模組欄位代號
                node.Remove("toleranceFieldId");
                if (Exported.Contains(toleranceId) && _moduleOf[toleranceId] == _moduleOf[f.Id]) node["toleranceField"] = Code(toleranceId);
                else Warnings.Add(Text(Common.MessageText.ExportFillSkipped, Label(f)));
            }
            if (f.Config.PerUnitOfFieldId is { } unitId)
            {
                node.Remove("perUnitOfFieldId");
                if (Exported.Contains(unitId) && _moduleOf[unitId] == _moduleOf[f.Id]) node["perUnitOf"] = Code(unitId);
                else Warnings.Add(Text(Common.MessageText.ExportFillSkipped, Label(f)));
            }
            if (f.Config.FromUser is { } fromUser)
            {
                // 帶入使用者的部門（HRM 設計 §7.2）：同模組使用者欄位代號
                node.Remove("fromUser");
                if (Exported.Contains(fromUser.FieldId) && _moduleOf[fromUser.FieldId] == _moduleOf[f.Id])
                    node["fromUser"] = new System.Text.Json.Nodes.JsonObject { ["field"] = Code(fromUser.FieldId), ["mode"] = fromUser.Mode };
                else Warnings.Add(Text(Common.MessageText.ExportFillSkipped, Label(f)));
            }
            if (f.Config.DefaultChain is { } chain)
            {
                // 帶值鏈（s2f §8.1）：ref 換回本模組參照代號或「$parent.表頭參照代號」，field 換回限定名或主檔符號；任一層解析不了整個不匯出
                node.Remove("defaultChain");
                var links = new JsonArray();
                foreach (var link in chain)
                {
                    JsonObject? exported = null;
                    if (link.Lookup is { } table)
                    {
                        if (Lookup(f, table) is { } converted) exported = new JsonObject { ["lookup"] = converted };
                    }
                    else if (link.FlaggedFieldId is { } flagged)
                    {
                        if (Symbol(flagged) is { } flaggedSymbol) exported = new JsonObject { ["flagged"] = flaggedSymbol };
                    }
                    else if (Exported.Contains(link.RefFieldId) && Symbol(link.FieldId) is { } source)
                    {
                        exported = new JsonObject { ["ref"] = (link.Parent ? "$parent." : "") + Code(link.RefFieldId), ["field"] = source };
                        if (link.AsSystem) exported["asSystem"] = true;
                    }
                    if (exported is null) continue;
                    if (link.OnCreateOnly) exported["onCreateOnly"] = true;
                    // s3c K-08：when 換回本模組欄位代號或 $parent.表頭欄位代號、選項代號；解析不了整個鏈不匯出
                    if (link.When is { } when)
                    {
                        var codes = (when.OptionIds ?? []).Select(id => OptionCodeOrNull(id)).ToList();
                        if (!Exported.Contains(when.FieldId) || codes.Any(c => c is null)) continue;
                        var w = new JsonObject { ["field"] = (when.Parent ? "$parent." : "") + Code(when.FieldId) };
                        if (when.Eq is { } eq) w["eq"] = eq;
                        if (when.OptionIds is { Count: > 0 }) w["in"] = new JsonArray(codes.Select(c => (JsonNode?)JsonValue.Create(c)).ToArray());
                        exported["when"] = w;
                    }
                    links.Add(exported);
                }
                if (links.Count == chain.Count) node["defaultChain"] = links;
                else Warnings.Add(Text(Common.MessageText.ExportFillSkipped, Label(f)));
            }
            if (f.Config.Lookup is { } lookup)
            {
                node.Remove("lookup");
                if (Lookup(f, lookup) is { } converted) node["lookup"] = converted;
                else Warnings.Add(Text(Common.MessageText.ExportFillSkipped, Label(f)));
            }
            if (f.Config.ScaleFrom is { } scale)
            {
                node.Remove("scaleFrom");
                if (ScaleFrom(f, scale) is { } converted) node["scaleFrom"] = converted;
                else Warnings.Add(Text(Common.MessageText.ExportFillSkipped, Label(f)));
            }
            // 只鎖值轉移（s4p2 K-03）：選項 Id 換回代號；換不到（選項已刪）就不匯出這個鎖，不默默變成整欄鎖
            if (f.Config.LockWhenReferenced is { Transitions: { } transitions } && node["lockWhenReferenced"] is JsonObject lockNode)
            {
                var pairs = transitions.Select(t => (From: OptionCodeOrNull(t.From), To: OptionCodeOrNull(t.To))).ToList();
                if (pairs.Any(t => t.From is null || t.To is null))
                {
                    node.Remove("lockWhenReferenced");
                    Warnings.Add(Text(Common.MessageText.ExportFillSkipped, Label(f)));
                }
                else
                    lockNode["transitions"] = new JsonArray(pairs.Select(t => (JsonNode?)new JsonObject { ["from"] = t.From, ["to"] = t.To }).ToArray());
            }
            if (f.Config.ParentDefaultFieldId is { } parent)
            {
                node.Remove("parentDefaultFieldId");
                if (Exported.Contains(parent)) node["parentDefaultField"] = Qualified(parent);
                else Warnings.Add(Text(Common.MessageText.ExportParentDefaultSkipped, Label(f)));
            }
            return JsonSerializer.SerializeToElement(node);
        }

        /// <summary>引用停用或未匯出的欄位、區塊、選項時回 null（整條不匯出）。</summary>
        public TemplateRule? Rule(Module m, Rule r, int index)
        {
            var targets = new List<string>();
            var ok = true;
            foreach (var t in r.Targets)
            {
                if (t.StartsWith("field:") && long.TryParse(t["field:".Length..], out var fid) && Exported.Contains(fid))
                    targets.Add($"field:{Code(fid)}");
                else if (t.StartsWith("block:") && long.TryParse(t["block:".Length..], out var bid) && _blocks.Contains(bid))
                    targets.Add($"block:{_codes.Block(bid)}");
                else if (t == "*") targets.Add(t);
                else ok = false;
            }
            ok &= r.OptionIds.All(_options.Contains);
            var condition = r.Condition.ValueKind == JsonValueKind.Object
                ? Condition(r.Condition)
                : new JsonObject { ["all"] = new JsonArray() };
            if (!ok || condition is null)
            {
                Warnings.Add(Text(Common.MessageText.ExportRuleSkipped, m.Key, index + 1));
                return null;
            }
            return new TemplateRule(r.Kind, targets, JsonSerializer.SerializeToElement(condition),
                r.OptionIds.Select(_codes.Option).ToList(), r.MessageI18n, r.Active);
        }

        /// <summary>
        /// 只留匯出的欄與排序；篩選引用到沒匯出的欄位就拿掉篩選。看板的分欄欄位沒匯出（或設定讀不了）就略過整份檢視、回 null；
        /// 卡片、顏色欄位沒匯出就拿掉。有拿掉或略過都加警告。
        /// </summary>
        public TemplateView? View(ListView v)
        {
            var columns = v.Columns.Where(Exported.Contains).Select(Code).ToList();
            var sort = v.Sort.Where(s => Exported.Contains(s.Field)).Select(s => new TemplateSort(Code(s.Field), s.Order)).ToList();
            var filter = v.Filter is { ValueKind: JsonValueKind.Object } raw ? Condition(raw) : null;
            var filterLost = v.Filter is { ValueKind: JsonValueKind.Object } && filter is null;
            TemplateBoard? board = null;
            var boardLost = false;
            if (v.Display == ViewDisplay.Board)
            {
                if (Domain.Views.RecordBoardConfig.Read(v.ConfigJson) is not { } config || !Exported.Contains(config.GroupBy))
                {
                    Warnings.Add(Text(Common.MessageText.ExportViewSkipped, v.NameI18n.Resolve(_lc)));
                    return null;
                }
                var cards = config.Cards.Where(Exported.Contains).Select(Code).ToList();
                var color = config.ColorBy is { } c && Exported.Contains(c) ? Code(c) : null;
                boardLost = cards.Count < config.Cards.Count || config.ColorBy is not null && color is null;
                board = new TemplateBoard(Code(config.GroupBy), cards.Count == 0 ? null : cards, color, config.HideEmptyColumns, config.ColumnOrder);
            }
            if (columns.Count < v.Columns.Count || sort.Count < v.Sort.Count || filterLost || boardLost)
                Warnings.Add(Text(Common.MessageText.ExportViewSkipped, v.NameI18n.Resolve(_lc)));
            return new TemplateView(v.NameI18n, columns, filter is null ? null : JsonSerializer.SerializeToElement(filter), sort, v.IsDefault,
                board is null ? null : ViewDisplay.Board, board, v.MineOnly ? true : null);
        }

        /// <summary>條件的 field、fieldRef 換成欄位代號，下拉欄位的 opt_&lt;id&gt; 換成 opt_o_&lt;id&gt;；有解析不了的引用回 null。</summary>
        private JsonNode? Condition(JsonElement el)
        {
            var props = el.EnumerateObject().ToList();
            if (props is [{ Name: "all" or "any", Value.ValueKind: JsonValueKind.Array } group])
            {
                var children = group.Value.EnumerateArray().Select(c => c.ValueKind == JsonValueKind.Object ? Condition(c) : null).ToList();
                return children.Any(c => c is null) ? null : new JsonObject { [group.Name] = new JsonArray([.. children]) };
            }

            var leaf = JsonNode.Parse(el.GetRawText())!.AsObject();
            if (!el.TryGetProperty("field", out var fieldEl) || fieldEl.ValueKind != JsonValueKind.Number || !fieldEl.TryGetInt64(out var id) || !Exported.Contains(id)) return null;
            leaf["field"] = Code(id);
            if (!el.TryGetProperty("value", out var value)) return leaf;
            if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("fieldRef", out var r))
            {
                if (r.ValueKind != JsonValueKind.Number || !r.TryGetInt64(out var refId) || !Exported.Contains(refId)) return null;
                leaf["value"] = new JsonObject { ["fieldRef"] = Code(refId) };
            }
            else if (value.ValueKind != JsonValueKind.Null && IsOptionField(Fields[id]))
            {
                if (OptionValue(leaf["value"]) is not { } converted) return null;
                leaf["value"] = converted;
            }
            return leaf;
        }

        /// <summary>opt_&lt;id&gt; → opt_o_&lt;id&gt;（陣列逐一）；選項停用或不在套件裡回 null。</summary>
        private JsonNode? OptionValue(JsonNode? node)
        {
            switch (node)
            {
                case JsonArray array:
                    var items = array.Select(OptionValue).ToList();
                    return items.Any(i => i is null) ? null : new JsonArray([.. items]);
                case JsonValue v when v.TryGetValue<string>(out var s) && OptionReference().Match(s) is { Success: true } match:
                    var optionId = long.Parse(match.Groups[1].Value);
                    return _options.Contains(optionId) ? JsonValue.Create($"opt_{_codes.Option(optionId)}") : null;
                default:
                    return node?.DeepClone();
            }
        }

        private static bool IsOptionField(Field f) => f.Type is FieldType.Enum or FieldType.MultiEnum;
    }
}

/// <summary>
/// 匯出時欄位、區塊、選項的代號。Fields／Blocks／Options 是 Id → 代號（沒有的退回 <c>f_&lt;id&gt;</c>／<c>b_&lt;id&gt;</c>／<c>o_&lt;id&gt;</c>，
/// 由呼叫端建立時避開與保留代號的撞名）；Excluded 是不匯出的欄位 Id（例如整合新增的欄位）。
/// </summary>
public sealed class ExportCodes(
    IReadOnlyDictionary<long, string>? fields = null, IReadOnlyDictionary<long, string>? blocks = null,
    IReadOnlyDictionary<long, string>? options = null, IReadOnlySet<long>? excluded = null)
{
    public static readonly ExportCodes Default = new();

    public IReadOnlySet<long> Excluded { get; } = excluded ?? new HashSet<long>();

    public string Field(Field f) => fields is not null && fields.TryGetValue(f.Id, out var code) ? code : f.Key;

    public string Block(long id) => blocks is not null && blocks.TryGetValue(id, out var code) ? code : $"b_{id}";

    public string Option(long id) => options is not null && options.TryGetValue(id, out var code) ? code : $"o_{id}";
}
