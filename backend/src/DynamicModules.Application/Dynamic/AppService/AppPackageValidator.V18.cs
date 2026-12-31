using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using static DynamicModules.Application.Dynamic.TemplateService.TemplateGraph;
using DynamicModules.Application.Dynamic.WorkflowService;
using DynamicModules.Application.Dynamic.EventService.Amend;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 18（s2f）：狀態的 amending（變更狀態，§4.1）。17 以下帶了整份拒絕（fail closed）；
// 結構規則與設計器存檔共用 WorkflowSaveValidator.AmendingRuleErrors。之後同版的新鍵（事件 amend、欄位 toleranceField、defaultChain）也加在這裡。
public static partial class AppPackageValidator
{
    public const int AmendFormatVersion = 18;

    private static void Format18Structure(AppPackageData p, List<string> errors, Dictionary<string, MessageRef> refs, bool declarationOnly)
    {
        Format18Events(p, errors, refs, declarationOnly);
        foreach (var w in p.Workflows.Where(w => w is not null))
        {
            var wat = $"workflows[{w.Module}]";
            var states = w.States.Where(s => s is not null).ToList();
            var flagged = states.Where(s => s.Amending is not null).ToList();
            if (flagged.Count == 0) continue;
            if (p.FormatVersion < AmendFormatVersion)
            {
                foreach (var s in flagged)
                    errors.Add($"{wat}.states[{s.Option}].amending: formatVersion {AmendFormatVersion} 才支援 amending");
                continue;
            }
            var bad = flagged.Where(s => !s.AmendingFlagOf().Valid).ToList();
            foreach (var s in bad)
                errors.Add($"{wat}.states[{s.Option}].amending: 必須是 true 或 {{ \"reasonRequired\": true|false }}");
            if (bad.Count > 0) continue;

            // 以代號換成暫時 Id 跑共用規則
            var ids = states.Select((s, i) => (s.Option, Id: (long)i + 1)).GroupBy(x => x.Option).ToDictionary(g => g.Key, g => g.First().Id);
            var codes = ids.ToDictionary(x => x.Value, x => x.Key);
            var shapes = states.Select(s => new WorkflowState(ids[s.Option], s.ReadOnly, s.Editable ?? false, s.Cancelled ?? false,
                s.LocksDownstream ?? false, s.AmendingFlagOf().Flag)).ToList();
            var transitions = w.Transitions.Where(t => t is not null && ids.ContainsKey(t.From) && ids.ContainsKey(t.To))
                .Select(t => new WorkflowTransition(ids[t.From], ids[t.To], [], null, t.Auto is null ? null : AutoPlaceholder)).ToList();
            var initial = w.Initial is { } init && ids.TryGetValue(init, out var initId) ? initId : 0;
            foreach (var (key, id) in WorkflowSaveValidator.AmendingRuleErrors(shapes, transitions, initial))
                Keyed(errors, refs, key, codes[id]);
        }
    }

    /// <summary>
    /// 事件的 amend（s2f §6.1）：17 以下帶了整份拒絕；形狀（只有一個 create＋each 效果、各鍵必填且要寫出來）在這裡；
    /// 目標在本套件時，語意規則（updateWhen、set、cancelWhenZero）以代號換成暫時 Id 跑 <see cref="AmendRules"/>（與設計器同一份），
    /// 匯入與開啟預覽就擋；目標在別的積木包時交安裝時的 EventValidator。
    /// </summary>
    private static void Format18Events(AppPackageData p, List<string> errors, Dictionary<string, MessageRef> refs, bool declarationOnly)
    {
        var events = p.Events.Where(e => e is not null).Select(e => (Event: e, At: $"events[{e.Code}]"))
            .Concat(p.Integrations.Where(g => g is not null)
                .SelectMany(g => g.Events.Where(e => e is not null).Select(e => (Event: e, At: $"integrations[{g.Code}].events[{e.Code}]"))));
        foreach (var (e, at) in events)
        {
            if (e.Amend is not { } amend) continue;
            if (amend.Mode is not null) continue;   // 佔用效果的調和模式（格式 21）由 Format21Structure 驗
            if (p.FormatVersion < AmendFormatVersion) { errors.Add($"{at}: formatVersion {AmendFormatVersion} 才支援 amend"); continue; }
            var shapeOk = e.Effects.Count == 1 && e.Effects[0] is { Kind: "create" } && !string.IsNullOrEmpty(e.Effects[0].Each);
            if (!shapeOk) errors.Add($"{at}.amend: 只能用在只有一個逐列新增（create＋each）效果的事件");
            var before = errors.Count;
            if (amend.UpdateWhen is null) errors.Add($"{at}.amend.updateWhen: 必填");
            else if (!amend.UpdateWhen.StatesDeclared) errors.Add($"{at}.amend.updateWhen.states: 必填");
            else if (amend.UpdateWhen.States.Any(string.IsNullOrWhiteSpace)) errors.Add($"{at}.amend.updateWhen.states: 不能有空白");
            if (!amend.SetDeclared) errors.Add($"{at}.amend.set: 必填");
            else if (amend.Set.Any(string.IsNullOrWhiteSpace)) errors.Add($"{at}.amend.set: 不能有空白");
            if (amend.CancelWhenZero is { } c && (string.IsNullOrWhiteSpace(c.Field) || string.IsNullOrWhiteSpace(c.To)))
                errors.Add($"{at}.amend.cancelWhenZero: field 與 to 必填");
            if (amend.Notify is { } n && n.Groups.Any(g => string.IsNullOrWhiteSpace(g) || !declarationOnly && !p.Groups.Any(x => x?.Code == g)))
                errors.Add($"{at}.amend.notify.groups: 必須是 groups 裡的群組代號");
            if (shapeOk && errors.Count == before && AmendSemanticError(p, e.Effects[0], amend, declarationOnly) is { } semantic)
            {
                // 保留路徑包裝：匯入與預覽依請求語系解析時仍看得到錯誤在哪個事件
                var wrapped = MessageRef.Of(MessageText.AppPackageErrorAt, $"{at}.amend", semantic);
                var text = wrapped.Resolve(I18nText.FallbackLocale);
                errors.Add(text);
                refs[text] = wrapped;
            }
        }
    }

    /// <summary>
    /// 歸零欄位屬於 each 來源明細（前綴與本套件型別）不看目標，一律先驗；目標模組在本套件時，再以代號換成暫時 Id 跑共用的語意規則，
    /// 目標不在本套件時其餘（目標狀態、外部欄位型別）交安裝時驗。
    /// </summary>
    private static MessageRef? AmendSemanticError(AppPackageData p, AppEffect fx, AppAmend amend, bool declarationOnly)
    {
        // 歸零取消依據欄位：先比前綴是不是 each；each 在本套件就看型別，夥伴符號的型別交安裝時驗
        var eachModule = p.Modules.FirstOrDefault(m => m?.Code == fx.Each);
        bool CancelOfEach(long _) => AmendRules.CancelFieldOfEach(amend.CancelWhenZero!.Field, fx.Each!, code => eachModule is null ? null
            : eachModule.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Code == code) is { } f && AmendRules.IsNumeric(f.Type));
        if (amend.CancelWhenZero is not null && !CancelOfEach(0)) return MessageRef.Of(MessageText.EventAmendCancelField);
        var target = p.Modules.FirstOrDefault(m => m?.Code == fx.Target);
        // 讀回宣告時看不到擁有者的目標模組，仍可比對 set（#578）；目標是夥伴模組時匯入也不比
        if (target is null && (!declarationOnly || SplitPartner(fx.Target) is not null)) return null;
        var fieldIds = new Dictionary<string, long>(StringComparer.Ordinal);
        long Field(string name) => fieldIds.TryGetValue(name, out var id) ? id : fieldIds[name] = fieldIds.Count + 1;
        Workflow? wf = null;
        var optionIds = new Dictionary<string, long>(StringComparer.Ordinal);
        long Option(string code) => optionIds.TryGetValue(code, out var id) ? id : -1;
        if (target is not null && p.Workflows.FirstOrDefault(w => w?.Module == target.Code) is { } w)
        {
            var states = w.States.Where(s => s is not null).ToList();
            for (var i = 0; i < states.Count; i++) optionIds.TryAdd(states[i].Option, i + 1);
            wf = new Workflow
            {
                StatusFieldId = Field($"{target.Code}.{w.StatusField}"),
                States = states.Select(s => new WorkflowState(optionIds[s.Option], s.ReadOnly, s.Editable ?? false, s.Cancelled ?? false)).ToList(),
                Transitions = w.Transitions.Where(t => t is not null && optionIds.ContainsKey(t.From) && optionIds.ContainsKey(t.To))
                    .Select(t => new WorkflowTransition(optionIds[t.From], optionIds[t.To], [])).ToList(),
            };
        }
        var effectSets = fx.Set.Where(x => x is not null && !string.IsNullOrEmpty(x.To)).GroupBy(x => Field(x.To))
            .ToDictionary(g => g.Key, g => g.Any(x => x.From is { Field: "$row" }));
        var cancel = amend.CancelWhenZero is { } c ? new EventAmendCancel(Field(c.Field), Option(c.To)) : null;
        var names = fieldIds.ToDictionary(x => x.Value, x => x.Key);
        if (target is null) return AmendRules.SetError(amend.Set.Select(Field).ToList(), effectSets, null, id => id);
        return AmendRules.FirstError(wf, amend.UpdateWhen!.States.Select(Option).ToList(), amend.Set.Select(Field).ToList(), effectSets, cancel,
            CancelOfEach, id => names.GetValueOrDefault(id) ?? id.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>只用來標示「這是自動轉移」，規則不讀內容。</summary>
    internal static readonly AutoTransitionRule AutoPlaceholder = new(0, AutoTransitionRule.All, 0, AutoTransitionRule.Gte, CompareValue: 0);
}

// 格式 18（s2f §8）：欄位設定 toleranceField（逐列容許比例欄位）、defaultChain（依序帶值）。
public static partial class AppPackageValidator
{
    private static readonly HashSet<string> DefaultChainKeys = new(StringComparer.Ordinal) { "ref", "field", "lookup", "asSystem", "flagged", "onCreateOnly", "when" };

    private static void ToleranceShape(string at, string key, System.Text.Json.JsonElement v, List<string> errors)
    {
        if (key == "toleranceField")
        {
            if (v.ValueKind != System.Text.Json.JsonValueKind.String) errors.Add($"{at}: config.toleranceField 要寫同模組欄位代號");
            return;
        }
        if (v.ValueKind != System.Text.Json.JsonValueKind.Array || v.GetArrayLength() == 0)
        {
            errors.Add($"{at}: config.defaultChain 至少要有一層 {{ ref, field }}");
            return;
        }
        foreach (var link in v.EnumerateArray())
        {
            if (link.ValueKind != System.Text.Json.JsonValueKind.Object) { errors.Add($"{at}: config.defaultChain 的每一層要是 {{ ref, field }}"); continue; }
            foreach (var inner in link.EnumerateObject().Where(x => !DefaultChainKeys.Contains(x.Name)))
                errors.Add($"{at}: config.defaultChain 不認得 \"{inner.Name}\"");
            // 格式 23：onCreateOnly 只在新增時求值，布林
            if (link.TryGetProperty("onCreateOnly", out var createOnly) && createOnly.ValueKind is not (System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False))
                errors.Add($"{at}: config.defaultChain[].onCreateOnly 要是布林");
            // 格式 23：flagged 是目標模組的布林欄位（只給參照欄位用），不能和 ref、field、lookup 並存
            if (link.TryGetProperty("flagged", out var flagged))
            {
                if (flagged.ValueKind != System.Text.Json.JsonValueKind.String || string.IsNullOrEmpty(flagged.GetString()))
                    errors.Add($"{at}: config.defaultChain[].flagged 要寫目標模組的布林欄位");
                if (link.EnumerateObject().Any(x => x.Name is not ("flagged" or "onCreateOnly" or "when")))
                    errors.Add($"{at}: config.defaultChain 的 flagged 層只能寫 flagged（可加 onCreateOnly、when）");
                DefaultChainWhenShape(at, link, errors);
                continue;
            }
            DefaultChainWhenShape(at, link, errors);
            // 格式 19：一層是「ref＋field」或「lookup」二選一
            if (link.TryGetProperty("lookup", out var table))
            {
                if (link.EnumerateObject().Count(x => x.Name is not ("onCreateOnly" or "when")) > 1) errors.Add($"{at}: config.defaultChain 的查表層只能寫 lookup");
                LookupShape($"{at}: config.defaultChain.lookup", table, allowActiveOnly: false, errors);
                if (table.ValueKind == System.Text.Json.JsonValueKind.Object && ConfigString(table, "value") is null)
                    errors.Add($"{at}: config.defaultChain 的查表層要有 value");
            }
            else if (ConfigString(link, "ref") is null || ConfigString(link, "field") is null)
                errors.Add($"{at}: config.defaultChain 的每一層都要有 ref 與 field");
            // 格式 22：asSystem 以系統身分讀來源，只收布林
            if (link.TryGetProperty("asSystem", out var asSystem) && asSystem.ValueKind is not (System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False))
                errors.Add($"{at}: config.defaultChain[].asSystem 要是布林");
        }
    }

    /// <summary>
    /// toleranceField 必須是同模組的百分比欄位；defaultChain 的 ref 是本模組的參照欄位或「$parent.表頭參照欄位」（只在明細模組），
    /// field 屬於參照的目標模組（含主檔符號）、型別與本欄位相同。<paramref name="targetField"/> 是格式 3 引用層的欄位解析（主檔符號交給 MasterScope）。
    /// </summary>
    private static void Format18FieldReferences(AppPackageData p, Dictionary<string, TemplateField> fields, MasterScope scope,
        Func<string?, string, (bool Ok, TemplateField? Def, string? Error)> targetField, List<string> errors)
    {
        if (p.FormatVersion < AmendFormatVersion) return;
        var modules = p.Modules.ToDictionary(m => m.Code, m => m);
        // 參照欄位的目標：本套件模組代號，或主檔「app/模組」；不是參照或解析不了回 null
        string? TargetOf(TemplateField? f)
        {
            if (f is not { Type: FieldType.Reference } || ConfigObject(f.Config, "refTarget") is not { } rt || ConfigString(rt, "kind") != "module") return null;
            var key = ConfigString(rt, "key");
            return ConfigString(rt, "app") is { } app ? scope.Declares(app) && key is not null ? $"{app}/{key}" : null : key;
        }
        foreach (var m in p.Modules)
        {
            var parent = m.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => ConfigString(f.Config, "relation") == "detail") is { } link
                ? TargetOf(link) : null;
            foreach (var f in m.Blocks.SelectMany(b => b.Fields))
            {
                var at = $"{m.Code}.{f.Code}";
                if (ConfigString(f.Config, "toleranceField") is { } tolerance
                    && (!fields.TryGetValue(Qualify(m.Code, tolerance), out var pct) || pct.Type != FieldType.Percent))
                    errors.Add($"{at}.toleranceField: {tolerance} 必須是 {m.Code} 的百分比欄位");
                if (ConfigArray(f.Config, "defaultChain") is not { } chain) continue;
                foreach (var entry in chain.EnumerateArray().Where(e => e.ValueKind == System.Text.Json.JsonValueKind.Object))
                {
                    if (ConfigString(entry, "flagged") is { } flagged)
                    {
                        // 目標模組是本欄位參照的模組；欄位必須是它的布林欄位
                        if (f.Type != FieldType.Reference || TargetOf(f) is not { } own)
                            errors.Add($"{at}.defaultChain: flagged 只能用在指向動態模組的參照欄位");
                        else
                        {
                            var (flagOk, flagDef, flagWhy) = targetField(flagged, own);
                            if (!flagOk) errors.Add($"{at}.defaultChain: {flagWhy ?? $"flagged 欄位 {flagged} 必須是 {own} 的欄位"}");
                            else if (flagDef is not null && flagDef.Type != FieldType.Boolean) errors.Add($"{at}.defaultChain: flagged 欄位 {flagged} 必須是布林欄位");
                        }
                        continue;
                    }
                    var refName = ConfigString(entry, "ref");
                    var source = ConfigString(entry, "field");
                    if (refName is null || source is null) continue;
                    string? target;
                    if (refName.StartsWith("$parent.", StringComparison.Ordinal))
                    {
                        if (parent is null || !modules.ContainsKey(parent))
                        {
                            errors.Add($"{at}.defaultChain: 「$parent」只能用在明細模組");
                            continue;
                        }
                        target = TargetOf(fields.GetValueOrDefault(Qualify(parent, refName["$parent.".Length..])));
                    }
                    else target = TargetOf(fields.GetValueOrDefault(Qualify(m.Code, refName)));
                    if (target is null)
                    {
                        errors.Add($"{at}.defaultChain: 帶值來源 {refName} 必須是本模組（或 $parent 表頭）的參照欄位");
                        continue;
                    }
                    var (ok, def, why) = targetField(source, target);
                    if (!ok) errors.Add($"{at}.defaultChain: {why ?? $"帶值欄位 {source} 必須是 {target} 的欄位"}");
                    else if (def is not null && !DefaultChain.Compatible(def.Type, f.Type,
                        def.Config.ValueKind == System.Text.Json.JsonValueKind.Object && def.Config.TryGetProperty("resultType", out var rt) ? rt.GetString() : null)) errors.Add($"{at}.defaultChain: 帶值欄位 {source} 的型別與本欄位不相容");
                }
            }
        }
    }
}
