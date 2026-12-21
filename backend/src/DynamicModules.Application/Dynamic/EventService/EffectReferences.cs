using System.Text.Json;
using System.Text.RegularExpressions;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.EventService;

/// <summary>事件、檢查、分錄定義引用了哪些模組與欄位；安全刪除與模組移除共用，確保盤點和清除是同一份判斷。</summary>
public static partial class EffectReferences
{
    public sealed record Refs(HashSet<string> ModuleKeys, HashSet<long> FieldIds);

    [GeneratedRegex(@"""field(?:Ref)?""\s*:\s*(\d+)")]
    private static partial Regex ConditionField();

    private static void AddConditionFields(JsonElement? json, HashSet<long> ids)
    {
        if (json is null or { ValueKind: JsonValueKind.Null }) return;
        foreach (Match m in ConditionField().Matches(json.Value.GetRawText())) ids.Add(long.Parse(m.Groups[1].Value));
    }

    public static Refs Of(ModuleEvent e, string sourceModuleKey) => Of(e, sourceModuleKey, targets: true);

    /// <summary>
    /// 事件讀進來的欄位（入帳後仍可補的資格守衛，fl1 §4.3 第 3 條）：<see cref="Of(ModuleEvent, string)"/> 扣掉只被寫入的目的欄位（set 的 to、
    /// 變更調和的 releaseSet.to）。別的事件寫進註記欄位不算引用。
    /// </summary>
    public static HashSet<long> InputsOf(ModuleEvent e) => Of(e, "", targets: false).FieldIds;

    private static Refs Of(ModuleEvent e, string sourceModuleKey, bool targets)
    {
        var keys = new HashSet<string> { sourceModuleKey };
        var fields = new HashSet<long>();
        var d = e.Definition;
        foreach (var w in d.Trigger.Watch ?? []) fields.Add(w);
        if (targets) fields.UnionWith(SettingFieldsOf(e));
        else fields.UnionWith(e.Definition.Trigger.OrderBy ?? []);
        AddConditionFields(d.When, fields);
        foreach (var fx in d.Effects)
        {
            if (fx.TargetModuleKey is not null) keys.Add(fx.TargetModuleKey);
            if (!string.IsNullOrEmpty(fx.Each)) keys.Add(fx.Each);
            if (fx.Via is { } via) fields.Add(via);
            // 逐參照記錄的明細同步（s4p2 K-05）
            if (!string.IsNullOrEmpty(fx.EachViaLines)) keys.Add(fx.EachViaLines);
            if (fx.EachViaFieldId is { } eachVia) fields.Add(eachVia);
            if (fx.TraceFieldId is { } traceField) fields.Add(traceField);
            if (fx.OfRecordFieldId is { } of) fields.Add(of);
            // 佔用與釋放（審查 R3）：鍵、keyFrom、換算率、數量公式
            if (fx.KeyFieldId is { } k) fields.Add(k);
            if (fx.KeyFrom is { } kf)
            {
                fields.Add(kf.FieldId);
                if (kf.ViaFieldId is { } kv) fields.Add(kv);
            }
            if (fx.AltRatio is { } ratio) fields.Add(ratio.FieldId);
            if (fx.Amount is { } amount)
                foreach (var id in Domain.Formulas.FormulaReferences.FieldIds(amount.Expr)) fields.Add(id);
            foreach (var w in fx.EachWhere ?? [])
            {
                if (w.ViaFieldId is { } wv) fields.Add(wv);
                fields.Add(w.FieldId);
            }
            // 明細樣板（s3c K-01）：目標明細模組、逐列來源、條件與跳過 0 的欄位
            foreach (var line in fx.Lines ?? [])
            {
                keys.Add(line.ModuleKey);
                if (!string.IsNullOrEmpty(line.Each)) keys.Add(line.Each);
                foreach (var w in line.EachWhere ?? [])
                {
                    if (w.ViaFieldId is { } wv) fields.Add(wv);
                    fields.Add(w.FieldId);
                }
                fields.UnionWith(line.SkipIfZero ?? []);
            }
            foreach (var s in SetsOf(fx))
            {
                if (targets) fields.Add(s.To);
                foreach (var src in SourcesOf(s))
                {
                    AddFrom(src.From, fields);
                    if (src.Formula is { } fo)
                        foreach (var id in Domain.Formulas.FormulaReferences.FieldIds(fo.Expr)) fields.Add(id);
                    // 事件查表（s3c K-02）：查表模組與它的條件、取值、啟用欄位
                    if (src.Lookup is { } lk)
                    {
                        keys.Add(lk.ModuleKey);
                        fields.Add(lk.ValueFieldId);
                        if (lk.ActiveFieldId is { } act) fields.Add(act);
                        foreach (var m in lk.Match)
                        {
                            fields.Add(m.FieldId);
                            AddFrom(m.From, fields);
                        }
                    }
                }
            }
        }
        return new Refs(keys, fields);
    }

    private static void AddFrom(EventFrom? from, HashSet<long> fields)
    {
        if (from is null or { Row: true } or { As: not null }) return;
        fields.Add(from.FieldId);
        if (from.ViaFieldId is { } fv) fields.Add(fv);
    }

    /// <summary>效果的全部 set：效果本身的，加上明細樣板（s3c K-01）的。</summary>
    public static IEnumerable<EventSet> SetsOf(EventEffect fx) => (fx.Set ?? []).Concat((fx.Lines ?? []).SelectMany(l => l.Set ?? []));

    /// <summary>一個 set 的值來源：本身的 from、formula、lookup，或取值鏈（s3c K-02）的每一個來源。</summary>
    public static IEnumerable<EventSource> SourcesOf(EventSet s) =>
        s.Chain ?? [new EventSource(s.From, s.Formula, s.Const, s.Lookup)];

    /// <summary>事件裡所有公式的運算式：效果的 set、佔用與釋放的 amount、變更調和的 releaseSet（刪班別前盤點引用）。</summary>
    public static IEnumerable<string> FormulasOf(ModuleEvent e)
    {
        foreach (var fx in e.Definition.Effects)
        {
            if (fx.Amount is { } amount) yield return amount.Expr;
            foreach (var src in SetsOf(fx).SelectMany(SourcesOf)) if (src.Formula is { } f) yield return f.Expr;
        }
        foreach (var s in e.Definition.Amend?.ReleaseSet ?? []) if (s?.Formula is { } f) yield return f.Expr;
    }

    /// <summary>排程的 orderBy 與變更調和的 releaseSet[].to（s2g4b 審查 B5）：不能停用、刪除的欄位，停用守衛與刪除盤點共用。</summary>
    public static HashSet<long> SettingFieldsOf(ModuleEvent e)
    {
        var fields = new HashSet<long>(e.Definition.Trigger.OrderBy ?? []);
        foreach (var s in e.Definition.Amend?.ReleaseSet ?? []) if (s is not null) fields.Add(s.To);
        return fields;
    }

    public static HashSet<long> Of(ModuleCheck c)
    {
        var d = c.Definition;
        var fields = new HashSet<long>(d.GroupBy ?? []);
        if (d.FieldId is { } f) fields.Add(f);
        if (d.Assert?.Limit is { } l)
        {
            if (l.Field is { } lf) fields.Add(lf);
            if (l.Via is { } lv) fields.Add(lv);
        }
        AddConditionFields(d.Where, fields);
        fields.UnionWith(OnEnterFieldIds(c));
        return fields;
    }

    /// <summary>進入狀態時檢查（D-105）引用的表頭欄位：狀態、比較日期（asOf）、表頭條件（when）。</summary>
    public static HashSet<long> OnEnterFieldIds(ModuleCheck c)
    {
        var fields = new HashSet<long>();
        if (c.Definition.OnEnter is not { } on) return fields;
        fields.Add(on.StatusFieldId);
        if (on.AsOfFieldId is { } asOf) fields.Add(asOf);
        AddConditionFields(on.When, fields);
        return fields;
    }

    public static HashSet<long> Of(ModuleLedger l)
    {
        var d = l.Definition;
        var fields = new HashSet<long> { d.ReversalFieldId };
        foreach (var n in d.Negate) fields.Add(n);
        foreach (var p in d.Swap) foreach (var s in p) fields.Add(s);
        // 餘額與佔用（審查 R3）：數量、維度、單位、排除條件、次數量
        foreach (var (id, _) in Dynamic.AllocationService.AllocationFieldGuard.FieldsOf(d)) fields.Add(id);
        return fields;
    }
}
