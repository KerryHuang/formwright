using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.PlanService;
using DynamicModules.Application.Dynamic.TemplateService;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Plans;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 43（s4p5，s4p 設計 §8.1、§10）：淨需求計畫 net 與整合的 planOutputs。42 以下帶了整份拒絕（AppJson）。
public static partial class AppPackageValidator
{
    /// <summary>說明文件的網址：https、有主機、沒有空白；和 app.schema.json 的 guide 同一個格式。</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"^https://[A-Za-z0-9]([A-Za-z0-9.-]*[A-Za-z0-9])?(:[0-9]{1,5})?([/?#][^\s]*)?\z")]
    private static partial System.Text.RegularExpressions.Regex GuidePattern();

    public const int NetPlanFormatVersion = 43;

    /// <summary>
    /// 整合替夥伴的計畫加的產出：計畫寫 夥伴/計畫代碼、目標是本積木包的模組。看不到夥伴的計畫，對象由帶 $subject 的欄位指向哪裡推得；
    /// 夥伴的計畫在不在、對象合不合，由目錄檢查（內建）與執行時的可用性把關。
    /// 讀回存著的宣告時看不到擁有者（<see cref="IntegrationOwner.Seen"/> 為 false）：跑同一份檢查，只是名稱寫得對就當成存在。
    /// </summary>
    private static void PlanOutputReferences(AppPackageData p, IntegrationOwner owner, MasterScope scope, List<string> errors, Dictionary<string, MessageRef> refs)
    {
        foreach (var g in p.Integrations.Where(g => g?.PlanOutputs is not null))
        {
            var at = $"integrations[{g.Code}]";
            if (g.PlanOutputs is not { Count: > 0 and <= MaxPlanOutputs } outputs) { errors.Add($"{at}.planOutputs: 要 1 到 {MaxPlanOutputs} 個"); continue; }
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var o in outputs)
            {
                var key = $"planOutputs[{o.Code}]";
                if (!CodePattern().IsMatch(o.Code ?? "") || !seen.Add($"{o.Plan}|{o.Code}")) errors.Add($"{at}.{key}.code: 代號格式不對或重複");
                if (SplitPartner(o.Plan) is not { } plan || !CodePattern().IsMatch(plan.Remainder) || g.With.All(w => w?.Id != plan.App))
                    Keyed(errors, refs, MessageText.PlanOutputsPlan, $"{at}.{key}.plan");
                if (!owner.Seen)
                {
                    new PlanChecker(p, owner.Fields, scope, Stub(o, SubjectWritten(o) ?? UnseenSubject), at, errors, refs, seen: false).PartnerOutput(o, key);
                    continue;
                }
                var carried = (o.LineSet ?? []).Concat(o.Set ?? []).FirstOrDefault(s => s.From == PlanValues.Subject)?.To;
                if (carried is null || !owner.Fields.TryGetValue(carried, out var field) || PlanChecker.TargetOf(field) is not { } subject)
                {
                    Keyed(errors, refs, MessageText.PlanOutputCarry, $"{at}.{key}", PlanValues.Subject);
                    continue;
                }
                new PlanChecker(p, owner.Fields, scope, Stub(o, subject), at, errors, refs).PartnerOutput(o, key);
            }
            AppPlan Stub(AppPlanOutput o, string subject) => new(o.Code ?? "", g.Name, PlanKinds.Net, new AppPlanSubject(subject), null, [], [o], null!);
        }
    }

    /// <summary>看不到帶值欄位指向哪裡，改由宣告自己寫的對象欄位得知對象；一個都沒寫就不知道（<see cref="UnseenSubject"/>），不比對。</summary>
    private const string UnseenSubject = "unseen-subject";

    private static string? SubjectWritten(AppPlanOutput o) =>
        new[] { o.Unit?.Field, o.Unit?.Fallback, o.OrderBy }.Concat((o.LineSet ?? []).Concat(o.Set ?? []).Select(s => s.From?.StartsWith('$') == true ? null : s.From))
            .Select(x => x is null ? null : TemplateQualified.ModuleOf(x)).FirstOrDefault(m => !string.IsNullOrWhiteSpace(m));

    private sealed partial class PlanChecker
    {
        /// <summary>本積木包的模組；看不到擁有者時，寫法像就算（不帶積木包前綴）。</summary>
        private bool Own(string? module) => seen ? own.Contains(module ?? "") : !string.IsNullOrWhiteSpace(module) && !module.Contains('/') && !module.Contains('.');

        private bool DetailOf(string? lines, string? target) => seen ? parents.GetValueOrDefault(lines ?? "") == target : Own(lines) && lines != target;

        private bool Net => plan.Kind == PlanKinds.Net;

        private IReadOnlyList<string> Notes => Net ? PlanResults.NetNotes : PlanResults.Notes;

        public void PartnerOutput(AppPlanOutput o, string key)
        {
            Condition(o.When, $"{key}.when");
            if (o.StructureField is not null) Keyed(errors, refs, MessageText.PlanKeyWrongKind, $"{at}.{key}.structureField", "outputs");
            Output(o, key);
        }

        /// <summary>每種計畫自己的鍵：寫到別種的整份拒絕，不默默忽略。</summary>
        private void Kind()
        {
            void Only(string key, string kind) => Keyed(errors, refs, MessageText.PlanKeyWrongKind, $"{at}.{key}", kind);
            if (!Net)
            {
                if (plan.Demand is not null) Only("demand", PlanKinds.Net);
                if (plan.Explode is not null) Only("explode", PlanKinds.Net);
                if (plan.Recycle is not null) Only("recycle", PlanKinds.Net);
                return;
            }
            if (plan.Threshold is not null) Only("threshold", PlanKinds.Reorder);
            if (plan.Lot is not null) Only("lot", PlanKinds.Reorder);
            // 回收要人確認會刪哪些單據，排程沒有人可以問
            if (plan.Recycle == true && plan.Schedule is not null) Keyed(errors, refs, MessageText.PlanRecycleSchedule, $"{at}.recycle");
            if (plan.Explode is not { } explode) return;
            Condition(explode.When, "explode.when");
            if (Structure is not { } structure) Keyed(errors, refs, MessageText.PlanStructureUnknown, $"{at}.explode.structure", explode.Structure ?? "");
            else if (fields.TryGetValue(structure.Output, out var output) && TargetOf(output) != Subject)
                Keyed(errors, refs, MessageText.PlanStructureSubject, $"{at}.explode.structure", explode.Structure);
        }

        /// <summary>展開用的結構；缺模組或產出欄位的由結構自己的驗證指出，這裡當成沒有。</summary>
        private AppStructure? Structure => p.Structures?.FirstOrDefault(s => s is { Module: not null, Output: not null } && s.Code == plan.Explode?.Structure);

        // ---- 來源 ----

        /// <summary>來源的列在夥伴的模組：只看得到寫法，欄位在不在由目錄檢查（內建）與執行時把關。</summary>
        private bool PartnerSource(AppPlanSource s, string key, AppIntegrationDecl? integration)
        {
            if (p.FormatVersion < NetPlanFormatVersion || SplitPartner(s.Module) is not { } partner) return false;
            if (integration?.With.FirstOrDefault(w => w?.Id == partner.App)?.Modules.Contains(partner.Remainder) != true)
                Keyed(errors, refs, MessageText.PlanPartnerModule, $"{at}.{key}.module", s.Module!);
            foreach (var (symbol, name) in new[] { (s.Subject, "subject"), (s.Qty, "qty") })
                if (symbol is null || TemplateQualified.ModuleOf(symbol) != s.Module) errors.Add($"{at}.{key}.{name}: 要是 {s.Module} 的欄位");
            if (s.HeaderStates is not { Count: > 0 } states || states.Any(string.IsNullOrWhiteSpace) || states.Distinct(StringComparer.Ordinal).Count() != states.Count)
                errors.Add($"{at}.{key}.headerStates: 至少一個狀態");
            return true;
        }

        /// <summary>欄位合不合用和內建目錄、執行前同一支（<see cref="PlanSourceCheck"/>）；<paramref name="found"/> 是找得到的欄位，找不到的已經另外報過。</summary>
        private void SourceFaults(AppPlanSource s, string key, Dictionary<string, TemplateField?> found)
        {
            PlanFieldView? Find(string? symbol) => symbol is not null && found.GetValueOrDefault(symbol) is { } f ? View(f) : null;
            foreach (var (fault, symbol) in PlanSourceCheck.Faults(s, Subject, Find))
                errors.Add($"{at}.{key}." + fault switch
                {
                    PlanSourceFault.SubjectTarget => $"subject: 要是指向 {Subject} 的參照欄位",
                    PlanSourceFault.QtyNotNumber => "qty: 要是數字欄位或結果是數字的公式",
                    PlanSourceFault.QtyNotIndexed => $"qty: {symbol} 靠索引加總，要開啟篩選或排序（isFilterable、isSortable 至少一個）",
                    PlanSourceFault.DateNotDate => $"date: {symbol} 欄位型別不對（要是 date）",
                    _ => $"origin: {symbol} 欄位型別不對（要是 reference）",
                });
            // 夥伴的表頭看不到是哪一個
            var header = s.Module is null || !own.Contains(s.Module) ? null : parents.GetValueOrDefault(s.Module);
            _origins.AddRange(PlanSourceCheck.Origins(s, header, Find).Select(o => o.Target));
        }

        private static PlanFieldView View(TemplateField f) => new(TargetOf(f), f.Type == FieldType.Date,
            f.Type is FieldType.Integer or FieldType.Decimal or FieldType.Currency || f.Type == FieldType.Formula && TemplateService.TemplateGraph.ConfigString(f.Config, "resultType") == "number",
            Flag(f, "isFilterable") || Flag(f, "isSortable"));

        /// <summary>需求日與來源記錄清單的欄位找得到、是這一列或它的表頭的；找到的放進 <paramref name="found"/>。</summary>
        private void DatesAndOrigins(AppPlanSource s, string key, bool demand, Dictionary<string, TemplateField?> found)
        {
            if (!demand)
            {
                if (s.Date is not null) Keyed(errors, refs, MessageText.PlanKeyWrongKind, $"{at}.{key}.date", "demand");
                if (s.Origin is not null) Keyed(errors, refs, MessageText.PlanKeyWrongKind, $"{at}.{key}.origin", "demand");
                return;
            }
            var partner = s.Module is not null && !own.Contains(s.Module);
            var header = s.Module is null ? null : parents.GetValueOrDefault(s.Module);
            // 夥伴的模組看不到，只檢查寫法
            TemplateField? Listed(string? symbol, string name, string? integration)
            {
                if (symbol?.StartsWith(PlanParent.Prefix, StringComparison.Ordinal) == true)
                {
                    if (partner) return null;
                    if (header is null) { errors.Add($"{at}.{key}.{name}: 找不到欄位 {symbol}"); return null; }
                    return OnAdded($"{header}.{symbol[PlanParent.Prefix.Length..]}", header, integration, $"{key}.{name}");
                }
                if (partner && symbol is not null && TemplateQualified.ModuleOf(symbol) == s.Module) return null;
                return OnAdded(symbol, s.Module ?? "", integration, $"{key}.{name}");
            }
            if (s.Date is { Count: 0 }) errors.Add($"{at}.{key}.date: 至少一個");
            foreach (var symbol in (s.Date ?? []).Where(x => x is not null && x != PlanParent.Self)) found[symbol] = Listed(symbol, "date", null);
            if (s.Origin is { Count: 0 }) errors.Add($"{at}.{key}.origin: 至少一個");
            foreach (var o in s.Origin ?? [])
            {
                if (o.Integration is not null && p.Integrations.All(g => g.Code != o.Integration)) errors.Add($"{at}.{key}.origin: 沒有整合 {o.Integration}");
                if (o.Field == PlanParent.Self)
                {
                    if (!partner && header is null) errors.Add($"{at}.{key}.origin: 找不到欄位 {o.Field}");
                    continue;
                }
                if (Listed(o.Field, "origin", o.Integration) is { } field) found[o.Field] = field;
            }
        }

        /// <summary>來源記錄清單指到的模組；null 是看不到（夥伴的欄位與表頭）。</summary>
        private readonly List<string?> _origins = [];

        /// <summary>來源記錄全部要是同一個模組的，也就是帶值目標指向的那一個；不然 Id 會寫到別的模組去。</summary>
        private void OriginTarget(TemplateField? to, string key)
        {
            if (to is not null && !PlanSourceCheck.SameOrigin(TargetOf(to), _origins)) Keyed(errors, refs, MessageText.PlanOriginTarget, $"{at}.{key}");
        }

        /// <summary>模組自己的欄位，或指定的整合加上去的欄位（夥伴沒開時不存在，所以一定要標 integration）。</summary>
        private TemplateField? OnAdded(string? symbol, string module, string? integration, string key)
        {
            if (integration is null || !seen && !string.IsNullOrWhiteSpace(integration)) return On(symbol, module, key);
            if (p.Integrations.FirstOrDefault(g => g.Code == integration) is not { } g) { errors.Add($"{at}.{key}: 沒有整合 {integration}"); return null; }
            if (g.Fields.FirstOrDefault(f => $"{f.Module}.{f.Code}" == symbol && f.Module == module) is { } added)
                return new TemplateField(added.Code, added.Type, added.Label, added.Config, []);
            return On(symbol, module, key);
        }

        // ---- 產出 ----

        /// <summary>每個對象一張：沒有明細，值都由 set 帶到表頭。回 false 表示不是這一種。</summary>
        private bool PerSubject(AppPlanOutput o, string key)
        {
            if (o.StructureField is { } structureField && plan.RunLog is not null)
            {
                if (o.Per != PlanOutputs.PerSubject || Structure is not { } structure) Keyed(errors, refs, MessageText.PlanKeyWrongKind, $"{at}.{key}.structureField", "per: subject + explode");
                else RefersTo(On(structureField, o.Target, $"{key}.structureField"), structure.Module, $"{key}.structureField");
            }
            if (!Net || o.Per != PlanOutputs.PerSubject) return false;
            if (o.Lines is not null || o.LineSet is not null || o.OrderBy is not null || o.Overflow is not null)
                Keyed(errors, refs, MessageText.PlanKeyWrongKind, $"{at}.{key}: lines, lineSet, orderBy, overflow", "per: run");
            if (!Own(o.Target) || parents.ContainsKey(o.Target!)) { errors.Add($"{at}.{key}: target 要是本積木包的非明細模組"); return true; }
            if (o.Target == plan.RunLog?.Module) errors.Add($"{at}.{key}.target: 不能是執行紀錄");
            var set = o.Set ?? [];
            Sets(set, o.Target!, $"{key}.set", o, header: false);
            foreach (var value in new[] { PlanValues.Subject, PlanValues.Qty }.Concat(o.Unit is null ? [] : [PlanValues.Unit]))
                if (set.Count(s => s.From == value) != 1) Keyed(errors, refs, MessageText.PlanOutputCarry, $"{at}.{key}.set", value);
            if (o.Unit is { } unit) Unit(unit, $"{key}.unit");
            return true;
        }

        // ---- 執行紀錄 ----

        private void NetHeader(AppPlanRunHeader h, Action<string?, string> integer)
        {
            void Only(string key, string kind) => Keyed(errors, refs, MessageText.PlanKeyWrongKind, $"{at}.runLog.header.{key}", kind);
            if (!Net)
            {
                if (h.Counts is not null) Only("counts", PlanKinds.Net);
                if (h.Recycled is not null) Only("recycled", PlanKinds.Net);
                return;
            }
            if (h.Below is not null) Only("below", PlanKinds.Reorder);
            if (h.Recycled is not null) integer(h.Recycled, "recycled");
            if (h.Recycled is null != (plan.Recycle != true)) Keyed(errors, refs, MessageText.PlanPairMissing, $"{at}.runLog.header.recycled", "recycle");
            foreach (var (code, symbol) in h.Counts ?? [])
            {
                // 夥伴的產出寫 夥伴/代碼；看不到它的宣告，只檢查寫法
                if (SplitPartner(code) is { } partner ? !CodePattern().IsMatch(partner.Remainder) : plan.Outputs.All(o => o.Code != code))
                    errors.Add($"{at}.runLog.header.counts: 沒有產出 {code}");
                integer(symbol, $"counts.{code}");
            }
        }

        private void NetColumns(AppPlanRunColumns c, Func<string?, string, TemplateField?> column)
        {
            void Only(string key, string kind) => Keyed(errors, refs, MessageText.PlanKeyWrongKind, $"{at}.runLog.columns.{key}", kind);
            foreach (var copy in c.Copy ?? [])
            {
                var to = column(copy.To, "copy");
                var system = copy.From?.StartsWith('$') == true;
                var from = system ? null : OnSubject(copy.From, "runLog.columns.copy");
                // 選單抄的是選項文字，其他要同型別；找不到的由 OnSubject 報，看不到的主檔欄位不比
                if (system || to is not null && from is not null && (from.Type == FieldType.Enum ? to.Type != FieldType.Text : from.Type != to.Type))
                    errors.Add($"{at}.runLog.columns.copy: {copy.From} 與 {copy.To} 型別不同");
            }
            if (!Net)
            {
                foreach (var (symbol, key) in new[] { (c.Level, "level"), (c.Demand, "demand"), (c.Net, "net"), (c.Date, "date") })
                    if (symbol is not null) Only(key, PlanKinds.Net);
                return;
            }
            if (c.Threshold is not null) Only("threshold", PlanKinds.Reorder);
            Type(column(c.Demand, "demand"), "runLog.columns.demand", FieldType.Decimal);
            Type(column(c.Net, "net"), "runLog.columns.net", FieldType.Decimal);
            Type(column(c.Date, "date"), "runLog.columns.date", FieldType.Date);
            if (c.Level is null != (plan.Explode is null)) Keyed(errors, refs, MessageText.PlanPairMissing, $"{at}.runLog.columns.level", "explode");
            else if (c.Level is not null) Type(column(c.Level, "level"), "runLog.columns.level", FieldType.Integer);
        }
    }
}
