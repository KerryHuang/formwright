using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.CheckService;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Application.Dynamic.LedgerService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Formulas;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.AppService;

/// <summary>
/// 連動事件、跨記錄檢查、分錄設定在套件（代號）與資料庫（Id）之間互轉。
/// 解析不了的引用累積成錯誤（匯出方向回 <see cref="MessageRef"/>，呼叫端依語系解析並去重），不丟例外也不猜；呼叫端決定是整包拒絕（驗證）、略過並警告（開啟時欄位被排除）或不匯出（匯出）。
/// </summary>
public static partial class AppEffectsCodec
{
    /// <summary>以比較方式排除（before）時沒有比對值；領域端存成 JSON null（未定義的 JsonElement 無法序列化）；匯出用 default，由 WhenWritingDefault 省略 eq。</summary>
    private static readonly JsonElement NoValue = JsonDocument.Parse("null").RootElement.Clone();

    [GeneratedRegex(@"^opt_(.+)$")]
    private static partial Regex OptionValue();

    public const string ConcreteRecordMessage = "條件指定了具體記錄或使用者帳號，換一個資料庫會指到別的對象，積木包不收這種條件";
    /// <summary>「是其中之一（含下級）」只有報表認得，指定的又是這個資料庫的部門：事件、任務規則、簽核等條件匯入一律拒絕，不看欄位型別。</summary>
    public const string InTreeMessage = "條件用了報表專用的「是其中之一（含下級）」，積木包不收這種條件";
    public const string ConstantRecordMessage = "事件對參照或使用者欄位設定了固定的記錄或帳號，換一個資料庫會指到別的對象，積木包不收";
    public const string CustomMessage = "自訂效果的參數是外掛專屬的，無法轉成代號，積木包不收";

    // ---- 匯出方向：Id → 代號 ----

    /// <summary>模組鍵 → 模組代號，加上 <see cref="AppReportCodec.Names"/> 的欄位與選項查表。</summary>
    /// <param name="moduleOf">模組鍵 → 模組（amend 的目標狀態代號要看目標的狀態欄位）；null 時有 amend 的事件不匯出。</param>
    /// <param name="groupCode">群組 Id → 套件群組代號（amend.notify）；null 或回 null 的群組不匯出該群組。</param>
    public static (AppEvent? Event, List<MessageRef> Errors) ToPackage(
        ModuleEvent e, Module source, Func<string, string?> moduleCode, AppReportCodec.Names n,
        Func<string, Module?>? moduleOf = null, Func<long, string?>? groupCode = null)
    {
        var errors = new List<MessageRef>();
        string Module(string? key)
        {
            var code = key is null ? null : moduleCode(key);
            if (code is null) errors.Add(MessageRef.Of(MessageText.ExportReasonModuleOutside, key ?? ""));
            return code ?? "";
        }
        string Field(long id)
        {
            var name = n.Field(id);
            if (name is null) errors.Add(MessageRef.Of(MessageText.ExportReasonFieldUnavailable));
            return name ?? "";
        }
        string? State(long? id) =>
            id is null ? null : source.Workflow is { } w && n.Option(w.StatusFieldId, id.Value) is { } code
                ? code : Fail<string>(MessageRef.Of(MessageText.ExportReasonStateNotExported));
        T? Fail<T>(MessageRef message) { errors.Add(message); return default; }

        var d = e.Definition;
        var trigger = new AppEventTrigger(d.Trigger.On, d.Trigger.FromStates?.Select(s => State(s)!).ToList(), State(d.Trigger.ToState),
            d.Trigger.Watch?.Select(Field).ToList()) { At = d.Trigger.At, OrderBy = d.Trigger.OrderBy?.Select(Field).ToList() };
        var effects = new List<AppEffect>();
        foreach (var fx in d.Effects)
        {
            if (fx.Kind == "custom") { errors.Add(MessageRef.Of(MessageText.ExportReasonCustomEffect, fx.Code)); continue; }
            var set = ExportSets(fx.Set, fx.Code);
            var eachWhere = ExportEachWhere(fx.EachWhere);
            effects.Add(new AppEffect(fx.Code, fx.Kind, fx.TargetModuleKey is null ? null : Module(fx.TargetModuleKey),
                string.IsNullOrEmpty(fx.Each) ? null : Module(fx.Each), fx.Via is { } via ? Field(via) : null, set, fx.OfEvent, fx.OfEffect,
                eachWhere, fx.OfRecordFieldId is { } ofRecord ? Field(ofRecord) : null)
            {
                Key = fx.KeyFieldId is { } key ? Field(key) : null,
                KeyFrom = fx.KeyFrom is { } kf ? new AppEventFrom(kf.Side, Field(kf.FieldId)) : null,
                Amount = fx.Amount is { } amt ? new AppEventFormula(amt.Side, ExportFormula(amt.Expr)) : null,
                AltRatio = fx.AltRatio is { } ar ? new AppEventFrom(ar.Side, Field(ar.FieldId)) : null,
                OnShort = fx.OnShort,
                LocksSource = fx.LocksSource,
                InUseHint = fx.InUseHint,
                Match = fx.Match is { } match ? new AppEffectMatch(match.FieldIds.Select(Field).ToList(), match.Mode)
                    { Message = match.Message is { } mm ? CheckMessageFields.Map(mm, t => long.TryParse(t, out var id) ? Field(id) : null) : null } : null,
                As = fx.As,
                Lines = fx.Lines?.Select(l => new AppEventLine(Module(l.ModuleKey), ExportSets(l.Set, fx.Code),
                    l.Each is { } le ? Module(le) : null, ExportEachWhere(l.EachWhere), l.SkipIfZero?.Select(Field).ToList())).ToList(),
                EachVia = fx.EachViaFieldId is { } ev ? new AppEachVia(Field(ev), Module(fx.EachViaLines)) : null,
                Trace = fx.TraceFieldId is { } tr ? Field(tr) : null,
                Sync = fx.Sync ? true : null
            });
        }
        var package = new AppEvent(e.Key, e.NameI18n, e.Active, Module(source.Key), trigger,
            d.When is { } when ? ExportCondition(when, n, errors) : null, effects)
        {
            CatchUp = d.CatchUp is { } cu ? new AppCatchUp(cu.States?.Select(s => State(s)!).ToList()) : null,
            Amend = d.Amend is { } am ? AmendToPackage(am) : null
        };
        return (errors.Count == 0 ? package : null, errors);

        // 明細側公式的 {$parent.<Id>}（s4p2 K-05）：來源表頭的欄位，匯出成 $parent.<欄位代號>
        string ExportFormula(string? expr) => FormulaReferences.Replace(expr,
            t => FormulaReferences.IsId(t) ? Field(long.Parse(t, CultureInfo.InvariantCulture))
                : FormulaReferences.ParentIdOf(t) is { } pid ? FormulaReferences.ParentPrefix + TemplateQualified.FieldOf(Field(pid)) : null);
        List<AppEventSet> ExportSets(List<EventSet>? sets, string code)
        {
            static bool Concrete(JsonElement? c) => c is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) };
            foreach (var s in sets ?? [])
                if ((Concrete(s.Const) || s.Chain?.Any(src => Concrete(src.Const)) == true) && n.IdentityTypeOf(s.To) is not null)
                    errors.Add(MessageRef.Of(MessageText.ExportReasonConstantRecord, code));
            return (sets ?? []).Select(s => new AppEventSet(
                Field(s.To), ExportFrom(s.From),
                s.Formula is { } fo ? new AppEventFormula(fo.Side, ExportFormula(fo.Expr)) : null,
                s.Const is { } c ? AppReportCodec.ExportValue(c, s.To, n) : null,
                s.AllowHiddenSource)
            {
                Lookup = s.Lookup is { } lk ? ExportLookup(lk) : null,
                Chain = s.Chain?.Select(src => new AppEventSource(ExportFrom(src.From),
                    src.Formula is { } sf ? new AppEventFormula(sf.Side, ExportFormula(sf.Expr)) : null,
                    src.Const is { } sc ? AppReportCodec.ExportValue(sc, s.To, n) : null,
                    src.Lookup is { } sl ? ExportLookup(sl) : null)).ToList()
            }).ToList();
        }
        AppEventFrom? ExportFrom(EventFrom? from) =>
            from is { As: { } asName } ? new AppEventFrom(null!, null!) { As = asName }
            : from is { } f ? new AppEventFrom(f.Side, f.Row ? f.Side == "header" ? EventFrom.SelfSymbol : EventFrom.RowSymbol : Field(f.FieldId), f.ViaFieldId is { } fv ? Field(fv) : null) : null;
        AppEventLookup ExportLookup(EventLookup lk) => new(Module(lk.ModuleKey),
            lk.Match.Select(m => new AppEventLookupMatch(Field(m.FieldId), ExportFrom(m.From), m.Const is { } mc ? AppReportCodec.ExportValue(mc, m.FieldId, n) : null)).ToList(),
            Field(lk.ValueFieldId), lk.AsSystem, lk.ActiveFieldId is { } act ? Field(act) : null);
        List<AppEachWhere>? ExportEachWhere(List<EventEachWhere>? eachWhere) =>
            eachWhere?.Select(w => new AppEachWhere(w.ViaFieldId is { } v ? Field(v) : null, Field(w.FieldId),
                w.Is is not null ? null : w.OptionIds.Select(o => n.Option(w.FieldId, o) ?? Fail<string>(MessageRef.Of(MessageText.ExportReasonFieldUnavailable)) ?? "").ToList(),
                w.OnEmpty) { Is = w.Is }).ToList();

        AppAmend? AmendToPackage(EventAmend am)
        {
            // 佔用效果的調和模式（s2g4 C-12）不引用目標狀態
            if (am.Mode is { } mode)
                return new AppAmend(null!, null!) { Mode = mode, ReleaseSet = am.ReleaseSet is { } rs ? ExportSets(rs, "amend") : null };
            var targetKey = d.Effects.FirstOrDefault()?.TargetModuleKey;
            if (targetKey is null || moduleOf?.Invoke(targetKey) is not { Workflow: { } tw })
                return Fail<AppAmend>(MessageRef.Of(MessageText.ExportReasonStateNotExported));
            string TargetState(long id) => n.Option(tw.StatusFieldId, id) ?? Fail<string>(MessageRef.Of(MessageText.ExportReasonStateNotExported)) ?? "";
            return new AppAmend(new AppAmendWhen(am.UpdateWhenStates.Select(TargetState).ToList()), am.SetFieldIds.Select(Field).ToList(),
                am.CancelWhenZero is { } c ? new AppAmendCancel(Field(c.FieldId), TargetState(c.ToState)) : null,
                am.NotifyGroupIds is { } g ? new AppAmendNotify(g.Select(id => groupCode?.Invoke(id)).OfType<string>().ToList()) : null);
        }
    }

    public static (AppCheck? Check, List<MessageRef> Errors) ToPackage(
        ModuleCheck c, string moduleCode, AppReportCodec.Names n)
    {
        var errors = new List<MessageRef>();
        string Field(long id)
        {
            var name = n.Field(id);
            if (name is null) errors.Add(MessageRef.Of(MessageText.ExportReasonFieldUnavailable));
            return name ?? "";
        }
        var d = c.Definition;
        var limit = d.Assert.Limit;
        var package = new AppCheck(c.Key, c.NameI18n, c.Active, moduleCode, d.GroupBy.Select(Field).ToList(), d.Function,
            d.FieldId is { } f ? Field(f) : null, d.Where is { } w ? ExportCondition(w, n, errors) : null,
            new AppCheckAssert(d.Assert.Op, new AppCheckLimit(limit.Const, limit.Field is { } lf ? Field(lf) : null, limit.Via is { } lv ? Field(lv) : null)),
            ExportMessage(d.Message)) { Severity = d.Warns ? CheckDefinition.SeverityWarn : null, OnEnter = d.OnEnter is { } oe ? OnEnterOut(oe) : null };
        return (errors.Count == 0 ? package : null, errors);

        AppCheckOnEnter OnEnterOut(CheckOnEnter oe) => new(Field(oe.StatusFieldId),
            oe.States.Select(s => n.Option(oe.StatusFieldId, s) ?? Fail(MessageText.ExportReasonStateNotExported)).ToList())
        { AsOf = oe.AsOfFieldId is { } asOf ? Field(asOf) : null, When = oe.When is { } when ? ExportCondition(when, n, errors) : null };
        string Fail(string key) { errors.Add(MessageRef.Of(key)); return ""; }
        // 訊息的欄位佔位（D-107）：欄位 Id → 檢查模組的欄位代號
        I18nText ExportMessage(I18nText message) => CheckService.CheckMessageFields.Map(message, token =>
            long.TryParse(token, out var id) && n.Field(id) is { } name && name.StartsWith(moduleCode + ".", StringComparison.Ordinal)
                ? name[(moduleCode.Length + 1)..] : null) ?? Failed(message);
        I18nText Failed(I18nText message) { errors.Add(MessageRef.Of(MessageText.ExportReasonFieldUnavailable)); return message; }
    }

    /// <param name="balanceCode">模組 Id → 套件模組代號（佔用的 of）；null 或回 null 時有佔用的分錄不匯出。</param>
    public static (AppLedger? Ledger, List<MessageRef> Errors) ToPackage(ModuleLedger l, string moduleCode, AppReportCodec.Names n,
        Func<long, string?>? balanceCode = null)
    {
        var errors = new List<MessageRef>();
        string Field(long id)
        {
            var name = n.Field(id);
            if (name is null) errors.Add(MessageRef.Of(MessageText.ExportReasonFieldUnavailable));
            return name ?? "";
        }
        AppLedgerOnlyIf? OnlyIfOut(LedgerOnlyIf? o) =>
            o is null ? null : new AppLedgerOnlyIf(Field(o.RefFieldId), Field(o.FieldId), AppReportCodec.ExportValue(o.EqualsValue, o.FieldId, n));
        var d = l.Definition;
        var package = new AppLedger(moduleCode, Field(d.ReversalFieldId), d.Negate.Select(Field).ToList(),
            d.Swap.Select(pair => pair.Select(Field).ToList()).ToList())
        {
            Balance = d.Balance is { } b
                ? new AppLedgerBalance(Field(b.QtyFieldId), b.Dims.Select(Field).ToList(),
                    b.Exclude.Count == 0 ? null : b.Exclude.Select(x => new AppLedgerExclude(x.Code, x.Name, x.Active, Field(x.ViaFieldId), Field(x.FieldId),
                        x.Before is null ? AppReportCodec.ExportValue(x.EqualsValue, x.FieldId, n) : default) { Before = x.Before, OnlyIf = OnlyIfOut(x.OnlyIf),
                            SoonDays = x.SoonDays is { } sd ? new AppLedgerSoonDays(Field(sd.RefFieldId), Field(sd.FieldId)) : null }).ToList(),
                    b.UnitFieldId is { } u ? Field(u) : null)
                {
                    Suggest = b.Suggest is { } sg ? new AppLedgerSuggest(sg.Order.Select(k => new AppLedgerSuggestKey(Field(k.ViaFieldId), Field(k.FieldId), k.Desc) { OnlyIf = OnlyIfOut(k.OnlyIf) }).ToList())
                    {
                        Fill = sg.Fill?.Select(f => new AppLedgerFill(Field(f.DimFieldId), Field(f.QtyFieldId), Field(f.NeedFieldId), f.Dims.Select(Field).ToList(),
                            f.When.Count == 0 ? null : f.When.Select(w => new AppLedgerFillWhen(Field(w.FieldId), AppReportCodec.ExportValue(w.EqualsValue, w.FieldId, n))).ToList(),
                            f.Negate)).ToList()
                    } : null
                }
                : null,
            Allocation = d.Allocation is { } a
                ? new AppLedgerAllocation(balanceCode?.Invoke(a.BalanceModuleId) ?? Missing(), Field(a.QtyFieldId), a.Dims.Select(Field).ToList(),
                    new AppLedgerGuard(a.Guard.Severity), a.AltFieldId is { } alt ? Field(alt) : null)
                : null
        };
        return (errors.Count == 0 ? package : null, errors);

        string Missing()
        {
            errors.Add(MessageRef.Of(MessageText.ExportReasonModuleOutside, ""));
            return "";
        }
    }

    internal static JsonElement ExportCondition(JsonElement json, AppReportCodec.Names n, List<MessageRef> errors)
    {
        JsonNode? Walk(JsonNode? node)
        {
            switch (node)
            {
                case JsonArray array:
                    return new JsonArray(array.Select(Walk).ToArray());
                case JsonObject obj:
                    var copy = new JsonObject();
                    long fieldId = 0;
                    foreach (var (key, value) in obj)
                    {
                        if (key is "field" or "fieldRef" && value is JsonValue v && v.TryGetValue<long>(out var id))
                        {
                            if (key == "field") fieldId = id;
                            var name = n.Field(id);
                            if (name is null) errors.Add(MessageRef.Of(MessageText.ExportReasonConditionField));
                            copy[key] = name;
                        }
                        else copy[key] = Walk(value);
                    }
                    if (fieldId != 0 && copy["value"] is { } raw)
                    {
                        var op = obj["op"] is JsonValue o && o.TryGetValue<string>(out var s) ? s : "";
                        if (n.IdentityTypeOf(fieldId) is not null && AppReportCodec.PicksConcreteRecord(op, JsonSerializer.SerializeToElement(raw), allowFieldRef: true))
                            errors.Add(MessageRef.Of(MessageText.ExportReasonConcreteRecord));
                        copy["value"] = JsonNode.Parse(AppReportCodec.ExportValue(JsonSerializer.SerializeToElement(raw), fieldId, n).GetRawText());
                    }
                    return copy;
                default:
                    return node?.DeepClone();
            }
        }
        return JsonSerializer.SerializeToElement(Walk(JsonNode.Parse(json.GetRawText())));
    }

    // ---- 匯入方向：代號 → Id ----

    /// <summary>
    /// 把套件的事件轉成設計器的輸入。任何引用解析不到（欄位被取消勾選等）就回 null 並列出原因。
    /// Lookups 的 FieldId、OptionId 回 null 代表找不到；TypeOf 用來判斷哪些欄位的值是選項。
    /// </summary>
    public static (EventInput? Input, List<string> Errors) ToInput(AppEvent e, AppReportCodec.Lookups l)
    {
        var errors = new List<string>();
        string? Module(string? code)
        {
            var key = code is null ? null : l.ModuleKey(code);
            if (key is null) errors.Add($"引用了積木包沒有的模組 {code}");
            return key;
        }
        long Field(string? name)
        {
            var id = name is null ? null : l.FieldId(name);
            if (id is null) errors.Add($"引用了積木包沒有的欄位 {name}");
            return id ?? 0;
        }
        long? State(string? code)
        {
            if (code is null) return null;
            var id = l.OptionId($"{e.Source}.{code}");
            if (id is null) errors.Add($"引用了積木包沒有的狀態 {code}");
            return id;
        }

        var trigger = new EventTrigger(e.Trigger.On, e.Trigger.From?.Select(s => State(s) ?? 0).ToList(), State(e.Trigger.To),
            e.Trigger.Watch?.Select(Field).ToList()) { At = e.Trigger.At, OrderBy = e.Trigger.OrderBy?.Select(Field).ToList() };
        List<EventSet> ImportSets(List<AppEventSet> sets, string code) => sets.Select(s =>
        {
            var to = Field(s.To);
            if (s.Const is { } constant)
            {
                if (AppReportCodec.IsIdentityType(l.TypeOf(s.To)) && constant.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                    errors.Add($"{ConstantRecordMessage}（效果 {code}）");
                if (OptionModule(s.To, l) is { } module) CheckOptions(constant, module, l, errors);
            }
            foreach (var src in s.Chain ?? [])
                if (src.Const is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } && AppReportCodec.IsIdentityType(l.TypeOf(s.To)))
                    errors.Add($"{ConstantRecordMessage}（效果 {code}）");
            return new EventSet(to, ImportFrom(s.From),
                s.Formula is { } fo ? new EventFormula(fo.Side, ImportFormula(fo.Expr)) : null,
                s.Const is { } c ? AppReportCodec.ConvertValue(c, OptionModule(s.To, l), l.OptionId) : null,
                s.AllowHiddenSource)
            {
                Lookup = s.Lookup is { } lk ? ImportLookup(lk) : null,
                Chain = s.Chain?.Select(src => new EventSource(ImportFrom(src.From),
                    src.Formula is { } sf ? new EventFormula(sf.Side, ImportFormula(sf.Expr)) : null,
                    src.Const is { } sc ? AppReportCodec.ConvertValue(sc, OptionModule(s.To, l), l.OptionId) : null,
                    src.Lookup is { } sl ? ImportLookup(sl) : null)).ToList()
            };
        }).ToList();
        EventFrom? ImportFrom(AppEventFrom? from) =>
            from is { As: { } asName } ? new EventFrom("header", 0) { As = asName }
            : from is { } f ? f.Field == EventFrom.RowSymbol ? new EventFrom(f.Side, 0, Row: true)
                : f.Field == EventFrom.SelfSymbol ? new EventFrom("header", 0, Row: true)
                : new EventFrom(f.Side, Field(f.Field), ViaFieldId: f.Via is null ? null : Field(f.Via)) : null;
        EventLookup ImportLookup(AppEventLookup lk) => new(Module(lk.Module) ?? "",
            (lk.Match ?? []).Select(m => new EventLookupMatch(Field(m.Field), ImportFrom(m.From),
                m.Const is { } mc ? AppReportCodec.ConvertValue(mc, OptionModule(m.Field, l), l.OptionId) : null)).ToList(),
            Field(lk.Value), lk.AsSystem, lk.Active is null ? null : Field(lk.Active));
        List<EventEachWhere>? ImportEachWhere(List<AppEachWhere>? eachWhere) =>
            eachWhere?.Select(w => new EventEachWhere(w.Via is null ? null : Field(w.Via), Field(w.Field),
                (w.In ?? []).Select(code => EachWhereOption(w, code)).ToList(), w.OnEmpty) { Is = w.Is }).ToList();
        var effects = e.Effects.Select(fx => new EventEffect(
            fx.Code, fx.Kind, fx.Target is null ? null : Module(fx.Target), fx.Each is null ? null : Module(fx.Each),
            fx.Via is null ? null : Field(fx.Via),
            ImportSets(fx.Set, fx.Code),
            fx.OfEvent, fx.OfEffect, null, null,
            ImportEachWhere(fx.EachWhere),
            fx.OfRecord is null ? null : Field(fx.OfRecord))
        {
            KeyFieldId = fx.Key is null ? null : Field(fx.Key),
            KeyFrom = fx.KeyFrom is { } kf ? new EventFrom(kf.Side, Field(kf.Field)) : null,
            Amount = fx.Amount is { } am ? new EventFormula(am.Side, ImportFormula(am.Expr)) : null,
            AltRatio = fx.AltRatio is { } ar ? new EventFrom(ar.Side, Field(ar.Field)) : null,
            OnShort = fx.OnShort,
            LocksSource = fx.LocksSource,
            InUseHint = fx.InUseHint,
            Match = fx.Match is { } match ? new EventMatch((match.Fields ?? []).Select(Field).ToList(), match.Mode)
                { Message = match.Message is { } mm && NoNullText(mm, errors) ? CheckMessageFields.Map(mm, t => Field(t).ToString(CultureInfo.InvariantCulture)) : null } : null,
            As = fx.As,
            Lines = fx.Lines?.Select(line => new EventLineTemplate(Module(line.Module) ?? "", line.Each is null ? null : Module(line.Each),
                ImportSets(line.Set ?? [], fx.Code), ImportEachWhere(line.EachWhere), line.SkipIfZero?.Select(Field).ToList())).ToList(),
            EachViaFieldId = fx.EachVia is { } ev ? Field(ev.Via) : null,
            EachViaLines = fx.EachVia is { } el ? Module(el.Lines) : null,
            TraceFieldId = fx.Trace is null ? null : Field(fx.Trace),
            Sync = fx.Sync == true
        }).ToList();
        // 明細側公式的 {$parent.<欄位代號>}（s4p2 K-05）：來源表頭的欄位，換成 $parent.<Id>
        string ImportFormula(string? expr) => FormulaReferences.Replace(expr,
            t => FormulaReferences.IsQualified(t) ? Field(t).ToString(CultureInfo.InvariantCulture)
                : FormulaReferences.IsParent(t) && !FormulaReferences.IsId(t[FormulaReferences.ParentPrefix.Length..])
                    ? FormulaReferences.ParentPrefix + Field($"{e.Source}.{t[FormulaReferences.ParentPrefix.Length..]}").ToString(CultureInfo.InvariantCulture)
                    : null);
        var definition = new EventDefinition(trigger, e.When is { } w ? ImportCondition(w, l, errors) : null, effects)
        {
            CatchUp = e.CatchUp is { } cu ? new EventCatchUp(cu.States?.Select(s => State(s) ?? 0).ToList()) : null,
            Amend = e.Amend is { } am ? AmendToInput(am) : null
        };
        EventAmend AmendToInput(AppAmend am)
        {
            if (am.Mode is { } mode)
                return new EventAmend([], []) { Mode = mode, ReleaseSet = am.ReleaseSet is { } rs ? ImportSets(rs, "amend") : null };
            var target = e.Effects.FirstOrDefault()?.Target;
            long TargetState(string code)
            {
                var id = l.OptionId($"{target}.{code}");
                if (id is null) errors.Add($"引用了積木包沒有的狀態 {target}.{code}");
                return id ?? 0;
            }
            return new EventAmend(am.UpdateWhen.States.Select(TargetState).ToList(), am.Set.Select(Field).ToList(),
                am.CancelWhenZero is { } c ? new EventAmendCancel(Field(c.Field), TargetState(c.To)) : null,
                am.Notify is { } nt ? nt.Groups.Select(g => l.GroupId?.Invoke(g)).OfType<long>().Distinct().ToList() : null);
        }
        // 逐列條件的選項：<條件欄位所屬模組>.<選項代號>（夥伴、主檔符號含前綴，同轉換明細條件）
        long EachWhereOption(AppEachWhere w, string code)
        {
            if (w.Field is null) return 0;   // 欄位漏寫已由 Field 報錯
            var name = $"{w.Field[..Math.Max(0, w.Field.LastIndexOf('.'))]}.{code}";
            var id = l.OptionId(name);
            if (id is null) errors.Add($"引用了積木包沒有的選項 {name}");
            return id ?? 0;
        }
        var sourceKey = Module(e.Source);
        return errors.Count == 0 && sourceKey is not null
            ? (new EventInput(e.Code, e.Name, sourceKey, e.Active, definition), [])
            : (null, errors.Distinct().ToList());
    }

    /// <summary>訊息的語系值寫成 null 時記一筆錯誤並回 false；欄位佔位的對應不能碰 null 文字（#551）。</summary>
    private static bool NoNullText(I18nText message, List<string> errors)
    {
        if (message.Values.FirstOrDefault(kv => kv.Value is null) is not { Key: { } locale }) return true;
        errors.Add($"訊息：{I18nNameRules.NullValue(locale)}");
        return false;
    }

    public static (CheckInput? Input, List<string> Errors) ToInput(AppCheck c, AppReportCodec.Lookups l)
    {
        var errors = new List<string>();
        long Field(string? name)
        {
            var id = name is null ? null : l.FieldId(name);
            if (id is null) errors.Add($"引用了積木包沒有的欄位 {name}");
            return id ?? 0;
        }
        var moduleKey = l.ModuleKey(c.Module);
        if (moduleKey is null) errors.Add($"引用了積木包沒有的模組 {c.Module}");
        var limit = c.Assert.Limit;
        var definition = new CheckDefinition(c.GroupBy.Select(Field).ToList(), c.Function, c.Field is null ? null : Field(c.Field),
            c.Where is { } w ? ImportCondition(w, l, errors) : null,
            new CheckAssert(c.Assert.Op, new CheckLimit(limit.Const, limit.Field is null ? null : Field(limit.Field), limit.Via is null ? null : Field(limit.Via))),
            ImportMessage(c.Message)) { Severity = c.Severity == CheckDefinition.SeverityBlock ? null : c.Severity, OnEnter = c.OnEnter is { } oe ? OnEnterIn(oe) : null };
        return errors.Count == 0 && moduleKey is not null
            ? (new CheckInput(c.Code, c.Name, moduleKey, c.Active, definition), [])
            : (null, errors.Distinct().ToList());

        I18nText ImportMessage(I18nText message)
        {
            if (message is null || !NoNullText(message, errors)) return message!;
            var mapped = CheckService.CheckMessageFields.Map(message, code => l.FieldId($"{c.Module}.{code}")?.ToString(CultureInfo.InvariantCulture));
            if (mapped is null) errors.Add("檢查訊息的欄位佔位引用了檢查模組沒有的欄位");
            return mapped ?? message;
        }

        CheckOnEnter OnEnterIn(AppCheckOnEnter oe)
        {
            var header = oe.Status?.Split('.')[0] ?? "";
            var states = (oe.States ?? []).Select(code =>
            {
                var id = l.OptionId($"{header}.{code}");
                if (id is null) errors.Add($"onEnter 引用了積木包沒有的狀態 {header}.{code}");
                return id ?? 0;
            }).ToList();
            return new CheckOnEnter(Field(oe.Status), states)
                { AsOfFieldId = oe.AsOf is null ? null : Field(oe.AsOf), When = oe.When is { } when ? ImportCondition(when, l, errors) : null };
        }
    }

    public static (LedgerInput? Input, List<string> Errors) ToInput(AppLedger g, AppReportCodec.Lookups l)
    {
        var errors = new List<string>();
        long Field(string? name)
        {
            var id = name is null ? null : l.FieldId(name);
            if (id is null) errors.Add($"引用了積木包沒有的欄位 {name}");
            return id ?? 0;
        }
        JsonElement Eq(JsonElement value, string? field)
        {
            if (value.ValueKind != JsonValueKind.Undefined) return AppReportCodec.ConvertValue(value, field is null ? null : OptionModule(field, l), l.OptionId);
            errors.Add($"流水帳條件 {field} 缺少 eq");
            return NoValue;
        }
        LedgerOnlyIf? OnlyIfIn(AppLedgerOnlyIf? o) =>
            o is null ? null : new LedgerOnlyIf(Field(o.Ref), Field(o.Field), Eq(o.Eq, o.Field));
        var input = new LedgerInput(Field(g.ReversalField), g.Negate.Select(Field).ToList(), g.Swap.Select(p => p.Select(Field).ToList()).ToList(), false)
        {
            Balance = g.Balance is { } b
                ? new LedgerBalance(Field(b.Qty), b.Dims.Select(Field).ToList(),
                    b.Exclude.Where(x => x is not null).Select(x => new LedgerExclude(x.Code, x.Name, x.Active, Field(x.Via), Field(x.Field),
                        x.Before is null ? Eq(x.Eq, x.Field) : NoValue) { Before = x.Before, OnlyIf = OnlyIfIn(x.OnlyIf),
                            SoonDays = x.SoonDays is { } sd ? new LedgerSoonDays(Field(sd.Ref), Field(sd.Field)) : null }).ToList(),
                    b.Unit is null ? null : Field(b.Unit))
                {
                    Suggest = b.Suggest is { } sg ? new LedgerSuggest((sg.Order ?? []).Select(k => new LedgerSuggestKey(Field(k.Via), Field(k.Field), k.Desc) { OnlyIf = OnlyIfIn(k.OnlyIf) }).ToList())
                    {
                        Fill = sg.Fill?.Select(f => new LedgerFill(Field(f.Dim), Field(f.Qty), Field(f.Need), (f.Dims ?? []).Select(Field).ToList(),
                            (f.When ?? []).Select(w => new LedgerFillWhen(Field(w.Field), Eq(w.Eq, w.Field))).ToList(),
                            f.Negate)).ToList()
                    } : null
                }
                : null,
            Allocation = g.Allocation is { } a
                ? new LedgerAllocationInput(BalanceKey(a.Of), Field(a.Qty), a.Dims.Select(Field).ToList(), a.Alt is null ? null : Field(a.Alt),
                    new LedgerGuard(a.Guard?.Severity ?? LedgerGuard.Warn))
                : null
        };
        string BalanceKey(string? code)
        {
            var key = code is null ? null : l.ModuleKey(code);
            if (key is null) errors.Add($"引用了積木包沒有的模組 {code}");
            return key ?? "";
        }
        return errors.Count == 0 ? (input, []) : (null, errors.Distinct().ToList());
    }

    /// <summary>只有選項型欄位的值才做 opt_ 對應；文字欄位剛好填了 opt_xxx 是字面值。</summary>
    private static string? OptionModule(string qualifiedField, AppReportCodec.Lookups l) =>
        AppReportCodec.IsOptionType(l.TypeOf(qualifiedField)) ? TemplateQualified.ModuleOf(qualifiedField) : null;

    /// <summary>選項型欄位的 opt_ 值在套件裡找不到對應選項：ConvertValue 會原樣留下，到首次觸發才 400，所以匯入時就拒絕。</summary>
    private static void CheckOptions(JsonElement value, string module, AppReportCodec.Lookups l, List<string> errors)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray()) CheckOptions(item, module, l, errors);
                break;
            case JsonValueKind.String when OptionValue().Match(value.GetString()!) is { Success: true } m && l.OptionId($"{module}.{m.Groups[1].Value}") is null:
                errors.Add($"引用了積木包沒有的選項 {m.Groups[1].Value}（模組 {module}）");
                break;
        }
    }

    internal static JsonElement ImportCondition(JsonElement json, AppReportCodec.Lookups l, List<string> errors)
    {
        JsonNode? Walk(JsonNode? node)
        {
            switch (node)
            {
                case JsonArray array:
                    return new JsonArray(array.Select(Walk).ToArray());
                case JsonObject obj:
                    var copy = new JsonObject();
                    string? fieldName = null;
                    foreach (var (key, value) in obj)
                    {
                        if (key is "field" or "fieldRef" && value is JsonValue v && v.TryGetValue<string>(out var name))
                        {
                            if (key == "field") fieldName = name;
                            if (l.FieldId(name) is { } id) copy[key] = id;
                            else errors.Add($"條件引用了積木包沒有的欄位 {name}");
                        }
                        else copy[key] = Walk(value);
                    }
                    var op = obj["op"] is JsonValue opValue && opValue.TryGetValue<string>(out var text) ? text : null;
                    if (fieldName is not null && op is null) errors.Add($"條件 {fieldName} 的 op 必須是運算子代號（文字）");
                    if (op == ReportService.Data.ReportRules.InTreeOp) errors.Add(InTreeMessage);
                    if (fieldName is not null && copy["value"] is { } raw)
                    {
                        var value = JsonSerializer.SerializeToElement(raw);
                        // 指定哪筆記錄或哪個帳號的條件：換資料庫會指到別人，匯出時就不收；匯入時也要擋，不然開了之後再匯出整條檢查消失
                        if (AppReportCodec.IsIdentityType(l.TypeOf(fieldName)) && AppReportCodec.PicksConcreteRecord(op ?? "", value, allowFieldRef: true))
                            errors.Add(ConcreteRecordMessage);
                        var optionModule = OptionModule(fieldName, l);
                        if (optionModule is not null) CheckOptions(value, optionModule, l, errors);
                        copy["value"] = JsonNode.Parse(AppReportCodec.ConvertValue(value, optionModule, l.OptionId).GetRawText());
                    }
                    return copy;
                default:
                    return node?.DeepClone();
            }
        }
        return JsonSerializer.SerializeToElement(Walk(JsonNode.Parse(json.GetRawText())));
    }
}
