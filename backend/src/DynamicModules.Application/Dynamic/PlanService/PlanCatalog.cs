using System.Text.Json;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Application.Dynamic.SchemaService.Data;
using DynamicModules.Application.Dynamic.StructureService;
using DynamicModules.Application.Dynamic.TemplateService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.PlanService;

/// <summary>
/// 解析好的數量來源。單據來源有 Module、Subject、Qty、State（表頭或自己的狀態欄位）與計入的狀態；餘額來源只有 Module（餘額帳）。
/// Partner 是來源模組所屬的夥伴應用程式代號（自己的是 null）；Module 是 null 表示夥伴從沒開啟過，或帳不在了。
/// </summary>
public sealed record PlanSource(
    AppPlanSource Decl, string? Partner, Module? Module, Module? Header, Field? Parent, Field? Subject, Field? Qty, Field? State, IReadOnlySet<long> States)
{
    public string Code => Decl.Code;
    public bool IsBalance => Decl.Balance is not null;
    /// <summary>需求日：依序取第一個有值的。</summary>
    public IReadOnlyList<PlanRowField> Dates { get; init; } = [];
    /// <summary>來源記錄：依序取第一個有值的。</summary>
    public IReadOnlyList<PlanRowField> Origins { get; init; } = [];
}

/// <summary>需求列上的一個欄位；OnHeader 時在所屬表頭上，Field 是 null 就是表頭記錄本身。</summary>
public sealed record PlanRowField(Field? Field, bool OnHeader);

public sealed record PlanSetField(Field To, string From, Field? Source);

/// <summary>展開用的結構與哪些對象要展開。</summary>
public sealed record PlanExplode(ResolvedStructure Structure, JsonElement? When);

/// <summary>計畫（或夥伴的產出）標了整合：夥伴都開著時，那個整合要在運作，否則整次不執行。</summary>
public sealed record PlanIntegrationUse(App Owner, string Code);

public sealed record PlanUnit(Field Field, Field Fallback, Module Units, Field Decimals, Field Active, Module Ratios, Field RatioSubject, Field RatioUnit, Field Ratio, Field RatioActive);

/// <summary>一個產出。Lines 是 null 表示每個對象一張（per: subject），值都在 Set。Key 是產出代碼，夥伴加的帶 夥伴/ 前綴。</summary>
public sealed record PlanOutputDef(
    string Key, AppPlanOutput Decl, Module Target, Module? Lines, JsonElement? When, IReadOnlyList<PlanSetField> Set, IReadOnlyList<PlanSetField> LineSet, PlanUnit? Unit, Field? OrderBy)
{
    /// <summary>目標上存結構版本的參照；寫入後要和計算用的同一版。</summary>
    public Field? StructureField { get; init; }
    /// <summary>帶每個對象的值的那一份對應：每個對象一張時在表頭，否則在明細。</summary>
    public IReadOnlyList<PlanSetField> SubjectSet => Lines is null ? Set : LineSet;
}

public sealed record PlanRunLog(
    Module Header, Module Lines, Field LinesParent, Field Note,
    Field Status, long Succeeded, long Failed, Field Reason, Field Trigger, long Manual, long Scheduled,
    Field Date, Field StartedAt, Field FinishedAt, Field Checked, Field? Below, Field Suggested, Field OutputCount, Field Outputs,
    Field Subject, Field? Threshold, Field? Lot, IReadOnlyDictionary<string, Field> Supply, Field Total, Field Qty, Field? Unit, Field? UnitQty,
    Field Result, Field Notes, Field Output, IReadOnlyDictionary<string, long> Results)
{
    public Field? Level { get; init; }
    public Field? Demand { get; init; }
    public Field? Net { get; init; }
    public Field? DueDate { get; init; }
    public Field? Recycled { get; init; }
    /// <summary>產出的 Key → 建議項數的欄位。</summary>
    public IReadOnlyDictionary<string, Field> Counts { get; init; } = new Dictionary<string, Field>();
    /// <summary>對象上的值照抄一份。</summary>
    public IReadOnlyList<(Field To, Field From)> Copy { get; init; } = [];
}

/// <summary>解析成實際模組與欄位的計畫（s4p4 K-06）。條件已換成欄位與選項 Id，可以直接交給 ConditionParser。</summary>
public sealed record ResolvedPlan(
    string Key, App App, AppPlan Decl, Module Subject, JsonElement? Where, Field? Threshold, Field? Lot,
    IReadOnlyList<PlanSource> Supply, IReadOnlyList<PlanOutputDef> Outputs, IReadOnlyList<(JsonElement? When, string Result)> Otherwise, PlanRunLog Log)
{
    public bool IsNet => Decl.Kind == PlanKinds.Net;
    public IReadOnlyList<PlanSource> Demand { get; init; } = [];
    public PlanExplode? Explode { get; init; }
    /// <summary>需求與供給。</summary>
    public IEnumerable<PlanSource> Sources => Demand.Concat(Supply);
    /// <summary>來源以外用到的整合：帶值與來源記錄清單的項目、夥伴的產出；夥伴沒開的不在裡面。</summary>
    public IReadOnlyList<PlanIntegrationUse> Uses { get; init; } = [];
    /// <summary>開著、但整合宣告讀不出來，而且原文提到這個計畫的應用程式：不知道它加了什麼產出，不能當成沒有。</summary>
    public IReadOnlyList<App> Unreadable { get; init; } = [];
    /// <summary>開著、但沒有宣告紀錄欄位（runLog.header.counts）指名的產出的夥伴：版本比這個計畫舊（D-117）。</summary>
    public IReadOnlyList<App> Outdated { get; init; } = [];
}

/// <summary>執行紀錄裡依讀者遮住的欄位 Id：各來源的供給、供給合計、總需求、淨需求、產出單號（表頭與明細）。</summary>
public sealed record PlanLogFields(IReadOnlyDictionary<string, long> Supply, long Total, IReadOnlySet<long> Outputs, long? Demand = null, long? Net = null)
{
    public bool Contains(long fieldId) => fieldId == Total || fieldId == Demand || fieldId == Net || Outputs.Contains(fieldId) || Supply.Values.Contains(fieldId);
}

/// <summary>Plan 是 null 時 Broken 是失效的東西所屬模組（或應用程式）的名稱，給「需要先開啟」的訊息用。</summary>
public sealed record PlanResolution(ResolvedPlan? Plan, Domain.ValueObjects.I18nText? Broken);

/// <summary>
/// 已開啟的應用程式宣告的計畫：代號經應用程式自己的代號對照解析，主檔與夥伴的符號（app/模組.欄位）經對方的對照解析。
/// 必要的東西解析不到就整個計畫不能執行（fail closed，不猜）；只有夥伴的來源、產出與整合欄位可以不在（夥伴沒開），由可用性檢查決定略過或擋下。
/// </summary>
public class PlanCatalog(IAppRepository apps, IModuleRepository modules, IPlanRepository plans, StructureCatalog structures)
{
    /// <summary>全部已開啟應用程式的宣告（不解析）。</summary>
    public async Task<List<(string Key, App App, AppPlan Decl)>> DeclaredAsync(CancellationToken ct) =>
        (await apps.ListAsync(ct)).Where(a => !string.IsNullOrWhiteSpace(a.PlansJson)).OrderBy(a => a.Key, StringComparer.Ordinal)
        .SelectMany(a => PlanDeclarations.Parse(a.PlansJson).Select(d => (PlanDeclarations.KeyOf(a.Key, d.Code), a, d))).ToList();

    public async Task<PlanResolution> FindAsync(string planKey, CancellationToken ct)
    {
        var appList = await apps.ListAsync(ct);
        foreach (var app in appList.Where(a => !string.IsNullOrWhiteSpace(a.PlansJson) && planKey.StartsWith(a.Key + ".", StringComparison.Ordinal)))
            if (PlanDeclarations.Parse(app.PlansJson).FirstOrDefault(d => PlanDeclarations.KeyOf(app.Key, d.Code) == planKey) is { } decl)
                return await ResolveAsync(app, decl, appList, ct);
        return new PlanResolution(null, null);
    }

    /// <summary>執行紀錄唯一可以手改的欄位鍵；宣告或欄位不在了回 null（什麼都不能改）。不解析整個計畫：計畫失效時備註照常可改。</summary>
    public async Task<string?> NoteKeyAsync(string planKey, CancellationToken ct)
    {
        if (_notes.TryGetValue(planKey, out var hit)) return hit;
        var found = (await DeclaredAsync(ct)).FirstOrDefault(p => p.Key == planKey);
        return _notes[planKey] = found.App is { } app && (await apps.GetBindingsAsync(app.Id, ct)).Fields.TryGetValue(found.Decl.RunLog.Note, out var id) ? $"f_{id}" : null;
    }

    private readonly Dictionary<string, string?> _notes = [];

    /// <summary>執行紀錄頁要的資訊；宣告不在了照樣回（不能填任何欄位），畫面才不會退回一般的新增表單。</summary>
    public async Task<SchemaPlanRun> RunInfoAsync(string planKey, CancellationToken ct)
    {
        var found = (await DeclaredAsync(ct)).FirstOrDefault(p => p.Key == planKey);
        if (found.App is not { } app) return new SchemaPlanRun(null, null, null, []);
        var fields = (await apps.GetBindingsAsync(app.Id, ct)).Fields;
        var c = found.Decl.RunLog.Columns;
        return new SchemaPlanRun(await NoteKeyAsync(planKey, ct), found.Decl.Action, found.Decl.Hint,
            (found.Decl.Kind == PlanKinds.Net ? new[] { c.Subject, c.Net, c.UnitQty ?? c.Qty, c.Unit, c.Date, c.Result } : [c.Subject, c.Total, c.UnitQty ?? c.Qty, c.Unit, c.Result]).OfType<string>().Where(fields.ContainsKey).Select(s => $"f_{fields[s]}").ToList())
        { Schedule = await ScheduleStateAsync(app, found.Decl, ct), Guide = found.Decl.Guide };
    }

    /// <summary>排程狀態（U-35）；沒宣告排程回 null。應用程式關著時不會跑，算關閉。</summary>
    private async Task<string?> ScheduleStateAsync(App app, AppPlan decl, CancellationToken ct)
    {
        if (decl.Schedule is null) return null;
        var setting = (await plans.ListSettingsAsync(ct)).FirstOrDefault(s => s.PlanKey == PlanDeclarations.KeyOf(app.Key, decl.Code));
        return app.Status != AppStatus.Open || setting is null ? SchemaPlanRun.Off
            : setting.Active ? SchemaPlanRun.On : setting.ClosedByChange ? SchemaPlanRun.Changed : SchemaPlanRun.Off;
    }

    /// <summary>宣告裡依讀者遮住的欄位代號：產出單號（表頭與明細）、供給合計、各來源的供給、總需求、淨需求。</summary>
    public static IEnumerable<string> MaskedSymbols(AppPlanRunLog log) =>
        [log.Header.Outputs, log.Columns.Output, log.Columns.Total, .. log.Columns.Supply.Values, .. new[] { log.Columns.Demand, log.Columns.Net }.OfType<string>()];

    /// <summary>執行紀錄裡要依讀者遮住的欄位；宣告或任何一欄對不到回 null（呼叫端全部遮住）。不解析整個計畫：計畫失效時舊紀錄照樣要遮。</summary>
    public async Task<PlanLogFields?> LogFieldsAsync(string planKey, CancellationToken ct)
    {
        var found = (await DeclaredAsync(ct)).FirstOrDefault(p => p.Key == planKey);
        if (found.App is not { } app) return null;
        var fields = (await apps.GetBindingsAsync(app.Id, ct)).Fields;
        var log = found.Decl.RunLog;
        var supply = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (code, symbol) in log.Columns.Supply)
            if (fields.TryGetValue(symbol, out var id)) supply[code] = id;
            else return null;
        var needs = new List<long?>();
        foreach (var symbol in new[] { log.Columns.Demand, log.Columns.Net })
        {
            if (symbol is not null && !fields.ContainsKey(symbol)) return null;
            needs.Add(symbol is null ? null : fields[symbol]);
        }
        return fields.TryGetValue(log.Columns.Total, out var total) && fields.TryGetValue(log.Columns.Output, out var output) && fields.TryGetValue(log.Header.Outputs, out var outputs)
            ? new PlanLogFields(supply, total, new HashSet<long> { output, outputs }, needs[0], needs[1]) : null;
    }

    /// <summary>全部計畫的執行紀錄裡依讀者遮住的欄位（同 <see cref="PlanLogFields"/>），給設計端擋引用。對不到的代號略過：升版途中新欄位可能還沒建立，套件自己的引用由套件驗證擋。</summary>
    public async Task<IReadOnlySet<long>> MaskedFieldIdsAsync(CancellationToken ct)
    {
        var ids = new HashSet<long>();
        foreach (var declared in (await DeclaredAsync(ct)).GroupBy(p => p.App.Id))
        {
            var fields = (await apps.GetBindingsAsync(declared.Key, ct)).Fields;
            foreach (var symbol in declared.SelectMany(p => MaskedSymbols(p.Decl.RunLog)))
                if (fields.TryGetValue(symbol, out var id)) ids.Add(id);
        }
        return ids;
    }

    public async Task<PlanResolution> ResolveAsync(App app, AppPlan decl, IReadOnlyList<App> appList, CancellationToken ct)
    {
        var symbols = new Symbols(app, appList, apps, modules);
        try
        {
            return new PlanResolution(await BuildAsync(symbols, app, decl, appList, ct), null);
        }
        catch (BrokenSymbol e)
        {
            return new PlanResolution(null, e.Name);
        }
    }

    private async Task<ResolvedPlan> BuildAsync(Symbols s, App app, AppPlan d, IReadOnlyList<App> appList, CancellationToken ct)
    {
        var subject = await s.ModuleAsync(d.Subject.Module, ct);
        var threshold = d.Threshold is null ? null : await s.FieldAsync(d.Threshold, ct);
        var lot = d.Lot is null ? null : await s.FieldAsync(d.Lot, ct);
        var supply = new List<PlanSource>();
        foreach (var x in d.Supply) supply.Add(await SourceAsync(s, x, subject, ct));
        var demand = new List<PlanSource>();
        foreach (var x in d.Demand ?? []) demand.Add(await SourceAsync(s, x, subject, ct));
        var outputs = new List<PlanOutputDef>();
        foreach (var o in d.Outputs) outputs.Add(await OutputAsync(s, o, o.Code, d.Subject.Module, subject, demand, ct));
        var uses = s.Uses.Select(code => new PlanIntegrationUse(app, code)).ToList();
        var (unreadable, outdated) = (new List<App>(), new List<App>());
        if (d.Kind == PlanKinds.Net)
            foreach (var partner in appList.Where(a => a.Id != app.Id && a.Status == AppStatus.Open).OrderBy(a => a.Key, StringComparer.Ordinal))
            {
                var plan = PlanDeclarations.SymbolOf(app.Key, d.Code);
                if (IntegrationRegistry.Damaged(partner) is not null && IntegrationRegistry.Mentions(partner, plan)) unreadable.Add(partner);
                var theirs = new Symbols(partner, appList, apps, modules);
                foreach (var g in IntegrationRegistry.Readable(partner).Where(g => PartnersOpen(g, appList)))
                    foreach (var o in (g.PlanOutputs ?? []).Where(o => o.Plan == plan))
                    {
                        // 對象是計畫自己的模組時，在夥伴那邊要帶前綴
                        outputs.Add(await OutputAsync(theirs, o, $"{partner.Key}/{o.Code}", d.Subject.Module.Contains('/') ? d.Subject.Module : $"{app.Key}/{d.Subject.Module}", subject, demand, ct));
                        uses.Add(new PlanIntegrationUse(partner, g.Code));
                    }
                uses.AddRange(theirs.Uses.Select(code => new PlanIntegrationUse(partner, code)));
                // 紀錄欄位指名要這個夥伴的哪些產出；它的整合一時不能用由可用性檢查另外指名，這裡只看有沒有宣告
                var offered = IntegrationRegistry.Readable(partner).SelectMany(g => g.PlanOutputs ?? []).Where(o => o.Plan == plan).Select(o => $"{partner.Key}/{o.Code}").ToHashSet(StringComparer.Ordinal);
                if (!unreadable.Contains(partner) && (d.RunLog.Header.Counts ?? []).Keys.Any(k => k.StartsWith(partner.Key + "/", StringComparison.Ordinal) && !offered.Contains(k))) outdated.Add(partner);
            }
        var otherwise = new List<(JsonElement?, string)>();
        foreach (var o in d.Otherwise ?? []) otherwise.Add((await s.ConditionAsync(o.When, d.Subject.Module, ct), o.Result));
        return new ResolvedPlan(PlanDeclarations.KeyOf(app.Key, d.Code), app, d, subject, await s.ConditionAsync(d.Subject.Where, d.Subject.Module, ct),
            threshold, lot, supply, outputs, otherwise, await RunLogAsync(s, d.RunLog, ct))
        {
            Demand = demand, Uses = uses.Distinct().ToList(), Unreadable = unreadable, Outdated = outdated,
            Explode = d.Explode is null ? null : new PlanExplode(await StructureAsync(s, app, d.Explode.Structure, ct), await s.ConditionAsync(d.Explode.When, d.Subject.Module, ct)),
        };
    }

    /// <summary>整合宣告的夥伴都開著。</summary>
    private static bool PartnersOpen(AppIntegrationDecl g, IReadOnlyList<App> appList) =>
        g.With.All(w => appList.FirstOrDefault(a => a.Key == w.Id) is { Status: AppStatus.Open });

    /// <summary>
    /// 型別與目標在執行時再核對一次（D-116）：匯入時看得到的只有自己那一包，夥伴加的產出與夥伴的來源只有這裡兩邊都在。
    /// 自己的和夥伴的受同一組檢查，不符就是失效的宣告，指名用到它的模組。
    /// </summary>
    private static class Shape
    {
        private static IEnumerable<Field> FieldsOf(Module m) => m.Blocks.SelectMany(b => b.Fields);

        public static void Is(bool ok, Module at)
        {
            if (!ok) throw new BrokenSymbol(at.NameI18n);
        }

        public static bool On(Field f, Module m) => FieldsOf(m).Any(x => x.Id == f.Id);
        public static string? TargetOf(Field f) => f is { Type: FieldType.Reference, Config.RefTarget: { Kind: ReferenceTarget.ModuleKind } t } ? t.Key : null;
        public static bool RefersTo(Field f, Module m) => TargetOf(f) == m.Key;
        public static bool Numeric(Field f) => f.Type is FieldType.Integer or FieldType.Decimal or FieldType.Currency || f.Type == FieldType.Formula && f.Config.ResultType == "number";
        /// <summary>帶值兩邊同型別；參照還要指向同一個模組或實體。</summary>
        public static bool Same(Field a, Field b) => a.Type == b.Type && (a.Type != FieldType.Reference || a.Config.RefTarget == b.Config.RefTarget);

        /// <summary>來源記錄：全部需求都指向 <paramref name="to"/> 指的那個模組。</summary>
        public static bool Origin(Field to, IReadOnlyList<PlanSource> demand) =>
            PlanSourceCheck.SameOrigin(TargetOf(to), demand.SelectMany(d => d.Origins.Select(o => o.Field is null ? d.Header!.Key : TargetOf(o.Field))));
        public static PlanFieldView View(Field f) => new(TargetOf(f), f.Type == FieldType.Date, Numeric(f), RecordService.RecordIndexer.ShouldIndex(f));
    }

    private static async Task<PlanOutputDef> OutputAsync(
        Symbols s, AppPlanOutput o, string key, string subject, Module subjectModule, IReadOnlyList<PlanSource> demand, CancellationToken ct)
    {
        var target = await s.ModuleAsync(o.Target, ct);
        var lines = o.Lines is null ? null : await s.ModuleAsync(o.Lines, ct);
        Shape.Is(!o.Target.Contains('/') && ModuleRelations.ParentKeyOf(target) is null && (lines is null || ModuleRelations.ParentKeyOf(lines) == target.Key), target);
        // 對象、數量、單位不能跟著整合有時帶、有時不帶；舊版存下的宣告可能有，不等整合關掉才發現
        Shape.Is(!(o.Set ?? []).Concat(o.LineSet ?? []).Any(v => v.Integration is not null && (v.From is PlanValues.Subject or PlanValues.Qty || v.From == PlanValues.Unit && o.Unit is not null)), target);
        var unit = o.Unit is null ? null : await UnitAsync(s, o.Unit, subjectModule, ct);
        async Task<List<PlanSetField>> SetAsync(IEnumerable<AppPlanSet> items, Module on)
        {
            var set = new List<PlanSetField>();
            foreach (var v in items)
                if (await s.FieldOnAsync(v.To, v.Integration, ct) is { } to)
                {
                    var from = v.From.StartsWith('$') ? null : await s.FieldAsync(v.From, ct);
                    Shape.Is(Shape.On(to, on) && v.From switch
                    {
                        PlanValues.Subject => Shape.RefersTo(to, subjectModule),
                        PlanValues.Qty => to.Type is FieldType.Integer or FieldType.Decimal,
                        PlanValues.Unit => unit is not null && Shape.RefersTo(to, unit.Units),
                        PlanValues.Date => to.Type == FieldType.Date,
                        PlanValues.Origin => Shape.Origin(to, demand),
                        _ => from is not null && Shape.On(from, subjectModule) && Shape.Same(from, to),
                    }, on);
                    set.Add(new PlanSetField(to, v.From, from));
                }
            return set;
        }
        var (set, lineSet) = (await SetAsync(o.Set ?? [], target), lines is null ? [] : await SetAsync(o.LineSet ?? [], lines));
        // 對象、數量、單位少一個就產不出單據；標了整合而被略過的也算少
        foreach (var value in new[] { PlanValues.Subject, PlanValues.Qty }.Concat(unit is null ? [] : [PlanValues.Unit]))
            Shape.Is((lines is null ? set : lineSet).Count(v => v.From == value) == 1, target);
        var orderBy = o.OrderBy is null ? null : await s.FieldAsync(o.OrderBy, ct);
        Shape.Is(orderBy is null || Shape.On(orderBy, subjectModule), target);
        return new PlanOutputDef(key, o, target, lines, await s.ConditionAsync(o.When, subject, ct), set, lineSet, unit, orderBy)
        { StructureField = o.StructureField is null ? null : await s.FieldAsync(o.StructureField, ct) };
    }

    /// <summary>結構用到的欄位少一個都不能展開（損耗率停用了會少算）。</summary>
    private async Task<ResolvedStructure> StructureAsync(Symbols s, App app, string code, CancellationToken ct)
    {
        if (StructureDeclarations.Parse(app.StructuresJson).FirstOrDefault(x => x.Code == code) is not { } decl) throw new BrokenSymbol(app.NameI18n);
        var header = await s.ModuleAsync(decl.Module, ct);
        return await structures.FindAsync(code, header.Id, ct) is { } found && (decl.Scrap is null || found.Scrap is not null) ? found : throw new BrokenSymbol(header.NameI18n);
    }

    private static async Task<PlanSource> SourceAsync(Symbols s, AppPlanSource x, Module subject, CancellationToken ct)
    {
        if (x.Balance is { } balance)
        {
            var slash = balance.IndexOf('/');
            var partner = slash < 0 ? null : balance[..slash];
            return new PlanSource(x, partner, partner is null ? await s.ModuleAsync(balance, ct) : await s.TryModuleAsync(balance, ct), null, null, null, null, null, new HashSet<long>());
        }
        if (s.PartnerOf(x.Module!) is { } owner && !s.IsOpen(owner))
        {
            // 夥伴沒開：這一項不計；遮舊紀錄仍要知道是哪個模組，對不到才留空
            try { return await DocumentsAsync(s, x, owner, subject, ct); }
            catch (BrokenSymbol) { return new PlanSource(x, owner, null, null, null, null, null, null, new HashSet<long>()); }
        }
        return await DocumentsAsync(s, x, s.PartnerOf(x.Module!), subject, ct);
    }

    private static async Task<PlanSource> DocumentsAsync(Symbols s, AppPlanSource x, string? partner, Module subject, CancellationToken ct)
    {
        var module = await s.ModuleAsync(x.Module!, ct);
        var parent = ModuleRelations.DetailFieldOf(module);
        var header = parent is null ? module : await s.HeaderOfAsync(module, ct);
        var headerCode = s.CodeOf(header, partner) ?? throw new BrokenSymbol(header.NameI18n);
        var states = new HashSet<long>();
        foreach (var code in x.HeaderStates ?? []) states.Add(await s.OptionAsync(headerCode, code, header, ct));
        var holder = header.Blocks.SelectMany(b => b.Fields).Where(f => f is { Type: FieldType.Enum, Status: FieldStatus.Active }
            && states.All(id => f.Options.Any(o => o.Id == id))).ToList();
        if (states.Count == 0 || holder.Count != 1) throw new BrokenSymbol(header.NameI18n);
        async Task<PlanRowField?> RowFieldAsync(string symbol, string? integration)
        {
            if (symbol == PlanParent.Self) return parent is null ? throw new BrokenSymbol(module.NameI18n) : new PlanRowField(null, true);
            var onHeader = symbol.StartsWith(PlanParent.Prefix, StringComparison.Ordinal);
            var field = await s.FieldOnAsync(onHeader ? $"{headerCode}.{symbol[PlanParent.Prefix.Length..]}" : symbol, integration, ct);
            if (field is null) return null;
            Shape.Is(Shape.On(field, onHeader ? header : module), module);
            return new PlanRowField(field, onHeader && parent is not null);
        }
        var (dates, origins, views) = (new List<PlanRowField>(), new List<PlanRowField>(), new Dictionary<string, PlanFieldView>(StringComparer.Ordinal));
        void Add(List<PlanRowField> to, string symbol, PlanRowField? f)
        {
            if (f is null) return;
            to.Add(f);
            if (f.Field is not null) views[symbol] = Shape.View(f.Field);
        }
        foreach (var d in x.Date ?? []) Add(dates, d, await RowFieldAsync(d, null));
        foreach (var o in x.Origin ?? []) Add(origins, o.Field, await RowFieldAsync(o.Field, o.Integration));
        var (of, qty) = (await s.FieldAsync(x.Subject!, ct), await s.FieldAsync(x.Qty!, ct));
        (views[x.Subject!], views[x.Qty!]) = (Shape.View(of), Shape.View(qty));
        // 沒有索引不是宣告失效，由 PlanSupplyReader.CheckAsync 指名重建索引
        Shape.Is(Shape.On(of, module) && Shape.On(qty, module)
            && PlanSourceCheck.Faults(x, subject.Key, symbol => views.GetValueOrDefault(symbol)).All(f => f.Fault == PlanSourceFault.QtyNotIndexed), module);
        return new PlanSource(x, partner, module, header, parent, of, qty, holder[0], states) { Dates = dates, Origins = origins };
    }

    private static async Task<PlanUnit> UnitAsync(Symbols s, AppPlanUnit u, Module subject, CancellationToken ct)
    {
        var decimals = await s.FieldAsync(u.Decimals, ct);
        var unit = new PlanUnit(await s.FieldAsync(u.Field, ct), await s.FieldAsync(u.Fallback, ct),
            await s.ModuleAsync(TemplateQualified.ModuleOf(u.Decimals)!, ct), decimals, await s.FieldAsync(u.Active, ct),
            await s.ModuleAsync(u.Ratio.Module, ct),
            await s.FieldAsync(u.Ratio.Match.Single(m => m.Eq == PlanValues.Subject).Field, ct), await s.FieldAsync(u.Ratio.Match.Single(m => m.Eq == PlanValues.Unit).Field, ct),
            await s.FieldAsync(u.Ratio.Value, ct), await s.FieldAsync(u.Ratio.Active, ct));
        Shape.Is(new[] { unit.Field, unit.Fallback }.All(f => Shape.On(f, subject) && Shape.RefersTo(f, unit.Units)), subject);
        Shape.Is(unit.Decimals.Type == FieldType.Integer && Shape.On(unit.Active, unit.Units) && unit.Active.Type == FieldType.Boolean, unit.Units);
        Shape.Is(new[] { unit.RatioSubject, unit.RatioUnit, unit.Ratio, unit.RatioActive }.All(f => Shape.On(f, unit.Ratios)) && Shape.RefersTo(unit.RatioSubject, subject)
            && Shape.RefersTo(unit.RatioUnit, unit.Units) && Shape.Numeric(unit.Ratio) && unit.RatioActive.Type == FieldType.Boolean, unit.Ratios);
        return unit;
    }

    private static async Task<PlanRunLog> RunLogAsync(Symbols s, AppPlanRunLog log, CancellationToken ct)
    {
        var header = await s.ModuleAsync(log.Module, ct);
        var lines = await s.ModuleAsync(log.Lines, ct);
        var (h, c) = (log.Header, log.Columns);
        Task<Field> F(string symbol) => s.FieldAsync(symbol, ct);
        var supply = new Dictionary<string, Field>(StringComparer.Ordinal);
        foreach (var (code, symbol) in c.Supply) supply[code] = await F(symbol);
        var results = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (code, option) in log.Results) results[code] = await s.OptionAsync(log.Lines, option, lines, ct);
        async Task<Field?> Optional(string? symbol) => symbol is null ? null : await F(symbol);
        var counts = new Dictionary<string, Field>(StringComparer.Ordinal);
        foreach (var (code, symbol) in h.Counts ?? []) counts[code] = await F(symbol);
        var copy = new List<(Field, Field)>();
        foreach (var v in c.Copy ?? []) copy.Add((await F(v.To), await F(v.From)));
        return new PlanRunLog(header, lines, ModuleRelations.DetailFieldOf(lines) ?? throw new BrokenSymbol(lines.NameI18n), await F(log.Note),
            await F(h.Status.Field), await s.OptionAsync(log.Module, h.Status.Succeeded, header, ct), await s.OptionAsync(log.Module, h.Status.Failed, header, ct),
            await F(h.Reason),
            await F(h.Trigger.Field), await s.OptionAsync(log.Module, h.Trigger.Manual, header, ct), await s.OptionAsync(log.Module, h.Trigger.Scheduled, header, ct),
            await F(h.Date), await F(h.StartedAt), await F(h.FinishedAt), await F(h.Checked), await Optional(h.Below), await F(h.Suggested), await F(h.OutputCount), await F(h.Outputs),
            await F(c.Subject), await Optional(c.Threshold), await Optional(c.Lot), supply, await F(c.Total), await F(c.Qty),
            await Optional(c.Unit), await Optional(c.UnitQty), await F(c.Result), await F(c.Notes), await F(c.Output), results)
        {
            Level = await Optional(c.Level), Demand = await Optional(c.Demand), Net = await Optional(c.Net), DueDate = await Optional(c.Date),
            Recycled = await Optional(h.Recycled), Counts = counts, Copy = copy,
        };
    }

    private sealed class BrokenSymbol(Domain.ValueObjects.I18nText name) : Exception
    {
        public Domain.ValueObjects.I18nText Name { get; } = name;
    }

    /// <summary>
    /// 一個應用程式看得到的符號：自己的（含自己貢獻到主檔的欄位，名稱本來就帶 app/ 前綴）先查，查不到再查 app/ 前綴那個應用程式的。
    /// </summary>
    private sealed class Symbols(App app, IReadOnlyList<App> appList, IAppRepository apps, IModuleRepository modules)
    {
        private readonly Dictionary<long, AppBindings> _bindings = [];
        private readonly Dictionary<long, Module?> _modules = [];

        private async Task<AppBindings> BindingsAsync(App a, CancellationToken ct) =>
            _bindings.TryGetValue(a.Id, out var hit) ? hit : _bindings[a.Id] = await apps.GetBindingsAsync(a.Id, ct);

        private async Task<Module?> LoadAsync(long id, CancellationToken ct) =>
            _modules.TryGetValue(id, out var hit) ? hit : _modules[id] = await modules.GetByIdAsync(id, includeChildren: true, ct);

        private (App App, string Local)? Split(string symbol)
        {
            var slash = symbol.IndexOf('/');
            if (slash < 0) return (app, symbol);
            return appList.FirstOrDefault(a => a.Key == symbol[..slash]) is { } other ? (other, symbol[(slash + 1)..]) : null;
        }

        /// <summary>模組的符號；夥伴的帶前綴。</summary>
        public string? CodeOf(Module m, string? partner) =>
            partner is null ? app.Modules.FirstOrDefault(x => x.ModuleId == m.Id)?.Code
            : appList.FirstOrDefault(a => a.Key == partner)?.Modules.FirstOrDefault(x => x.ModuleId == m.Id)?.Code is { } code ? $"{partner}/{code}" : null;

        /// <summary>符號前綴的應用程式代號；自己的是 null。</summary>
        public string? PartnerOf(string symbol) => symbol.IndexOf('/') is var slash and > 0 && symbol[..slash] != app.Key ? symbol[..slash] : null;

        public bool IsOpen(string key) => appList.FirstOrDefault(a => a.Key == key) is { Status: AppStatus.Open };

        /// <summary>解析時碰到、夥伴都開著的整合；執行前要確認它們在運作。</summary>
        public HashSet<string> Uses { get; } = new(StringComparer.Ordinal);

        private List<AppIntegration>? _rows;

        /// <summary>
        /// 標了整合的欄位：夥伴沒開就不帶（null）；開著而整合還沒裝好也先不帶，由可用性檢查指名那個整合；裝好了卻找不到就是失效。
        /// 整合加的欄位不在應用程式的對照裡，要查整合的登記。
        /// </summary>
        public async Task<Field?> FieldOnAsync(string symbol, string? integration, CancellationToken ct)
        {
            if (integration is null) return await FieldAsync(symbol, ct);
            if (IntegrationRegistry.Declaration(app, integration) is { } decl && !PartnersOpen(decl, appList)) return null;
            Uses.Add(integration);
            _rows ??= await apps.ListIntegrationsAsync(ct);
            if (_rows.FirstOrDefault(r => r.AppId == app.Id && r.Code == integration) is not { Installed: true } row || IntegrationRegistry.Read(app, row).Items is not { } items) return null;
            if (items.Fields.FirstOrDefault(f => $"{f.Module}.{f.Code}" == symbol) is not { } item) return await FieldAsync(symbol, ct);
            var module = await ModuleAsync(item.Module, ct);
            return module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == item.FieldId && f.Status == FieldStatus.Active) ?? throw new BrokenSymbol(module.NameI18n);
        }

        public async Task<Module?> TryModuleAsync(string symbol, CancellationToken ct) =>
            Split(symbol) is { } s && s.App.Modules.FirstOrDefault(m => m.Code == s.Local) is { } member ? await LoadAsync(member.ModuleId, ct) : null;

        public async Task<Module> ModuleAsync(string symbol, CancellationToken ct) =>
            await TryModuleAsync(symbol, ct) ?? throw new BrokenSymbol(Split(symbol)?.App.NameI18n ?? app.NameI18n);

        public async Task<Module> HeaderOfAsync(Module lines, CancellationToken ct)
        {
            var key = ModuleRelations.ParentKeyOf(lines);
            return key is not null && await modules.GetByKeyAsync(key, includeChildren: true, ct) is { } header ? header : throw new BrokenSymbol(lines.NameI18n);
        }

        /// <summary>啟用中的欄位；不在或已停用時指名它所屬的模組。</summary>
        public async Task<Field> FieldAsync(string symbol, CancellationToken ct)
        {
            var module = await ModuleAsync(TemplateQualified.ModuleOf(symbol) ?? throw new BrokenSymbol(app.NameI18n), ct);
            return await TryFieldIdAsync(symbol, ct) is { } id
                && module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == id && f.Status == FieldStatus.Active) is { } field
                ? field : throw new BrokenSymbol(module.NameI18n);
        }

        private async Task<long?> TryFieldIdAsync(string symbol, CancellationToken ct)
        {
            if ((await BindingsAsync(app, ct)).Fields.TryGetValue(symbol, out var own)) return own;
            return Split(symbol) is { } s && s.App.Id != app.Id && (await BindingsAsync(s.App, ct)).Fields.TryGetValue(s.Local, out var id) ? id : null;
        }

        private async Task<long?> TryOptionIdAsync(string symbol, CancellationToken ct)
        {
            if ((await BindingsAsync(app, ct)).Options.TryGetValue(symbol, out var own)) return own;
            return Split(symbol) is { } s && s.App.Id != app.Id && (await BindingsAsync(s.App, ct)).Options.TryGetValue(s.Local, out var id) ? id : null;
        }

        public async Task<long> OptionAsync(string moduleSymbol, string code, Module module, CancellationToken ct) =>
            await TryOptionIdAsync($"{moduleSymbol}.{code}", ct) is { } id
            && module.Blocks.SelectMany(b => b.Fields).Any(f => f.Options.Any(o => o.Id == id)) ? id : throw new BrokenSymbol(module.NameI18n);

        /// <summary>套件寫法的條件（欄位符號、opt_&lt;選項代號&gt;）換成 Id；換不了就是失效。</summary>
        public async Task<JsonElement?> ConditionAsync(JsonElement? condition, string moduleSymbol, CancellationToken ct)
        {
            if (condition is not { } raw) return null;
            var module = await ModuleAsync(moduleSymbol, ct);
            var qualified = TemplateGraph.QualifyCondition(raw, moduleSymbol);
            // Lookups 是同步介面：先把用得到的兩份對照載入
            var slash = moduleSymbol.IndexOf('/');
            var own = await BindingsAsync(app, ct);
            var other = Split(moduleSymbol) is { } s && s.App.Id != app.Id ? await BindingsAsync(s.App, ct) : null;
            var prefix = slash < 0 ? "" : moduleSymbol[..(slash + 1)];
            long? Find(Func<AppBindings, IReadOnlyDictionary<string, long>> of, string name) =>
                of(own).TryGetValue(name, out var id) ? id
                : other is not null && name.StartsWith(prefix, StringComparison.Ordinal) && of(other).TryGetValue(name[prefix.Length..], out var o) ? o : null;
            var byId = module.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active).ToDictionary(f => f.Id);
            long? FieldId(string name) => Find(b => b.Fields, name) is { } id && byId.ContainsKey(id) ? id : null;
            var errors = new List<string>();
            var result = AppEffectsCodec.ImportCondition(qualified, new AppReportCodec.Lookups(
                _ => module.Key, FieldId, name => Find(b => b.Options, name), name => FieldId(name) is { } id ? byId[id].Type : null), errors);
            return errors.Count == 0 ? result : throw new BrokenSymbol(module.NameI18n);
        }
    }
}
