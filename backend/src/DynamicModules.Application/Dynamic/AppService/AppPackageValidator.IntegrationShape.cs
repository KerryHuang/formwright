using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using static DynamicModules.Application.Dynamic.TemplateService.TemplateGraph;

namespace DynamicModules.Application.Dynamic.AppService;

// 存進資料庫的整合宣告還完不完整（#578）：和匯入同一套形狀規則，差別是手上只有宣告、沒有整份積木包，
// 所以擁有者的模組、欄位、選項存不存在不判斷（IntegrationReconciler 解析符號時才看得到），只驗宣告自己說得圓。
public static partial class AppPackageValidator
{
    /// <summary>宣告缺了必要內容時回第一個原因（log 與測試用，不給使用者看），完整回 null。</summary>
    internal static string? IntegrationShapeError(AppIntegrationDecl g)
    {
        var errors = new List<string>();
        static bool Blank(string? s) => string.IsNullOrWhiteSpace(s);
        static bool BadList(List<string>? list) => list is { Count: 0 } || list?.Any(string.IsNullOrWhiteSpace) == true;
        void Require(bool ok, string at) { if (!ok) errors.Add(at); }
        if (NullsInLists(g, "") is [var nulls, ..]) return nulls;
        void Text(I18nText? text, string at) => CheckText(text, at, errors, AppPackageData.CurrentFormatVersion);

        Require(Code().IsMatch(g.Code ?? ""), "code");
        Text(g.Name, "name");
        Require(g.OnPartnerClosed is null or "skip" or "block", "onPartnerClosed");

        var partners = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var w in g.With)
            if (w is not { Id: { } id } || !AppId().IsMatch(id) || BadList(w.Modules) || !partners.TryAdd(id, [.. w.Modules])) errors.Add("with");
        Require(partners.Count > 0, "with");
        bool PartnerModule(string? symbol) => SplitPartner(symbol) is { } sp && partners.TryGetValue(sp.App, out var allowed) && allowed.Contains(sp.Remainder.Split('.')[0]);
        // 帶積木包前綴的符號：夥伴要列在 with 的模組裡；不是夥伴的當主檔（requires.masters 不在宣告裡，這裡看不到）
        bool Reachable(string? symbol) => !Blank(symbol) && (SplitPartner(symbol) is not { } sp || !partners.ContainsKey(sp.App) || PartnerModule(symbol));

        static bool TracesTo(AppIntegrationField f, string target) => RelationOf(f.Config) == ReferenceRelation.LineTrace
            && ConfigObject(f.Config, "refTarget") is { } to && $"{ConfigString(to, "app")}/{ConfigString(to, "key")}" == target.Split('.')[0];

        var fields = new Dictionary<string, AppIntegrationField>(StringComparer.Ordinal);
        var scope = new MasterScope(partners.Keys, g.Fields.Select(f => f is null ? null : ConfigObject(f.Config, "refTarget")));
        foreach (var f in g.Fields)
        {
            if (f is null || Blank(f.Module) || Blank(f.Block) || !Code().IsMatch(f.Code ?? "") || !fields.TryAdd(Qualify(f.Module, f.Code), f)) { errors.Add("fields"); continue; }
            Text(f.Label, $"fields[{f.Code}].label");
            IntegrationFieldConfig($"fields[{f.Code}]", f, partners, scope, errors, AppPackageData.CurrentFormatVersion, []);
            // 追溯指向夥伴模組時 field 帶夥伴 id，那個夥伴要在 with 裡（DerivedFromRefs；追溯欄位可能在別的整合，這裡看不到）
            Require(ConfigObject(f.Config, "derivedFrom") is not { } from || SplitPartner(ConfigString(from, "field")) is not { } origin || partners.ContainsKey(origin.App), $"fields[{f.Code}].derivedFrom");
        }
        if (g.BlockWhenSet is { } guarded) Require(guarded.Count > 0 && guarded.All(x => x is not null && fields.ContainsKey(x)), "blockWhenSet");

        foreach (var c in g.Conversions ?? []) Conversion(c);
        foreach (var t in g.TraceTotals ?? [])
            Require(t is not null && PartnerModule(t.Target) && !Blank(t.Module) && !Blank(t.Trace) && !Blank(t.Sum) && !BadList(t.States)
                    && fields.TryGetValue(t.Trace, out var trace) && trace.Module == t.Module && TracesTo(trace, t.Target) && t.Sum.StartsWith(t.Module + ".", StringComparison.Ordinal)
                    && (t.Where is null || !Blank(t.Where.Field) && t.Where.In is { Count: > 0 } && !BadList(t.Where.In)), "traceTotals");
        if (errors.Count > 0) return errors[0];   // 夥伴與欄位不對時，下面的符號解析沒有意義

        var lookups = new AppReportCodec.Lookups(m => Reachable(m) ? m : null, f => Reachable(f) && f.Contains('.') ? 1 : null, o => Reachable(o) ? 1 : null,
            f => f is not null && fields.TryGetValue(f, out var own) ? own.Type : null);
        foreach (var e in g.Events)
        {
            if (e is null || !AppId().IsMatch(e.Code ?? "") || !Reachable(e.Source) || e.Trigger is null || e.Effects.Count == 0) { errors.Add("events"); continue; }
            Text(e.Name, $"events[{e.Code}].name");
            Require(e.Trigger.On is "create" or "update" or "transition" or EventTrigger.ActionOn or EventTrigger.ScheduleOn, $"events[{e.Code}].trigger.on");
            Require(e.Trigger.From?.Any(Blank) != true && (e.Trigger.To is null || !Blank(e.Trigger.To)), $"events[{e.Code}].trigger");
            if (e.Effects.Any(x => x is null || Blank(x.Code) || Blank(x.Kind)) || NullItemErrors(e, "") is { Count: > 0 }) { errors.Add($"events[{e.Code}].effects"); continue; }
            if (e.Amend is { Mode: null, UpdateWhen: null }) { errors.Add($"events[{e.Code}].amend"); continue; }
            Require(e.Effects.All(x => x.Kind switch { "reverse" => !Blank(x.OfEvent), "create" => !Blank(x.Target), _ => true }), $"events[{e.Code}].effects");
            Require(e.Amend is not { Mode: null } amend || amend.Set.All(to => e.Effects[0].Set.Any(s => s.To == to)), $"events[{e.Code}].amend.set");
            errors.AddRange(AppEffectsCodec.ToInput(e, lookups).Errors);
        }
        foreach (var c in g.Checks)
        {
            if (c is null || !AppId().IsMatch(c.Code ?? "") || Blank(c.Module) || c.Assert?.Limit is null) { errors.Add("checks"); continue; }
            Text(c.Name, $"checks[{c.Code}].name");
            Text(c.Message, $"checks[{c.Code}].message");
            errors.AddRange(AppEffectsCodec.ToInput(c, lookups).Errors);
        }
        if (errors.Count > 0) return errors[0];

        // 各格式只看整合本身的形狀規則，直接用匯入那一份；通知的群組有沒有宣告看不到，只驗代號不是空白
        var groups = g.Events.SelectMany(e => e.Amend?.Notify?.Groups ?? []).Where(x => !Blank(x)).Distinct().Select(x => new AppGroup(x, g.Name)).ToList();
        var only = new AppPackageData(AppPackageData.FormatName, AppPackageData.CurrentFormatVersion,
            new AppManifest("declaration", "1.0.0", g.Name, null, null, null, null), groups, [], null, null, null, null, null, null, null, null, Integrations: [g]);
        Format14Structure(only, errors);
        Format17Structure(only, [], errors, declarationOnly: true);
        Format18Events(only, errors, []);
        Format21Structure(only, errors);
        Format22Structure(only, errors);
        Format34Structure(only, errors);
        Format36Structure(only, errors);
        Format40Structure(only, errors);
        FulfillsReferences(only, [], errors);
        foreach (var c in g.Conversions ?? []) HeaderSame(only, c, $"conversions[{c.Code}]", errors);
        return errors.FirstOrDefault();

        void Conversion(AppConversion? c)
        {
            if (c is null || !AppId().IsMatch(c.Code ?? "") || !PartnerModule(c.Source) || Blank(c.Target) || c.SourceStates.Any(Blank) || c.Header is null) { errors.Add("conversions"); return; }
            var at = $"conversions[{c.Code}]";
            Text(c.Name, $"{at}.name");
            bool Own(string? field, string module) => field is not null && fields.TryGetValue(field, out var f) && f.Module == module;
            bool Of(string? name, string module) => SplitQualified(name) is { } q && q.Module == module;
            bool Copies(List<AppCopy>? list) => (list ?? []).All(x => x is not null && !Blank(x.From) && !Blank(x.To));
            Require(Own(c.Header.SourceField, c.Target) && Copies(c.Header.Copy), $"{at}.header");
            Require((c.Header.Set ?? []).All(x => x is not null && !Blank(x.To) && !Blank(x.Option)), $"{at}.header.set");
            if (c.Lines is not { } l) return;
            if (!PartnerModule(l.SourceModule) || Blank(l.TargetModule)) { errors.Add($"{at}.lines"); return; }
            Require(Own(l.SourceLineField, l.TargetModule) && Copies(l.Copy) && l.Quantity is { } q && !Blank(q.From) && !Blank(q.To), $"{at}.lines");
            Require(l.AnyOf is not { Count: 0 }, $"{at}.lines.anyOf");
            foreach (var w in (l.AnyOf ?? []).Concat(l.Where is null ? [] : [l.Where]))
                Require(w is not null && !Blank(w.Field) && w.In.Count > 0 && !BadList(w.In) && w.In.Distinct().Count() == w.In.Count
                    && (w.Via is null ? Of(w.Field, l.SourceModule) : Of(w.Via, l.SourceModule) && SplitPartner(w.Field) is not null)
                    && w.OnEmpty is null or ConversionLineWhere.OnEmptyMatch or ConversionLineWhere.OnEmptySkip, $"{at}.lines.where");
        }
    }
}
