using System.Text.Json;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using static DynamicModules.Application.Dynamic.TemplateService.TemplateGraph;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 17（s2e-b2）：夥伴觸發事件（整合事件的 source 寫夥伴符號，§4.10）、效果的 eachWhere、set[].from 的 $row（§4.10）、
// set[].from.via（§4.11）、reverse 的 ofRecord（§4.6）、整合事件的 catchUp（§4.14）。
// 16 以下帶了整份拒絕（fail closed）。夥伴的欄位與選項在安裝時才解析（EventValidator 再驗一次）。
public static partial class AppPackageValidator
{
    private const int PartnerEventFormatVersion = 17;

    /// <summary>
    /// 清單裡的 null 項目（效果的 set、eachWhere 與其 in、catchUp.states、amend.releaseSet）：先做結構驗證，後面解析參照時才不會撞例外變 500（修正輪 1 必修 7）。
    /// 有錯時呼叫端跳過這個事件的其餘驗證。效果本身是 null 由呼叫端先擋。
    /// </summary>
    private static List<string> NullItemErrors(AppEvent e, string at)
    {
        var errors = new List<string>();
        foreach (var fx in e.Effects.Where(x => x is not null))
        {
            var fat = $"{at}.effects[{fx.Code}]";
            if (fx.Set.Any(s => s is null)) errors.Add($"{fat}.set: 不能有 null");
            foreach (var (w, i) in (fx.EachWhere ?? []).Select((w, i) => (w, i)))
                if (w is null) errors.Add($"{fat}.eachWhere[{i}]: 不能是 null");
                else if (w.In?.Any(x => x is null) == true) errors.Add($"{fat}.eachWhere[{i}].in: 不能有 null");
        }
        if (e.CatchUp?.States?.Any(s => s is null) == true) errors.Add($"{at}.catchUp.states: 不能有 null");
        // amend.releaseSet（s2g4b 審查 B4）：null 項目解參照會變 500
        foreach (var (s, i) in (e.Amend?.ReleaseSet ?? []).Select((s, i) => (s, i)).Where(x => x.s is null))
            errors.Add($"{at}.amend.releaseSet[{i}]: 不能是 null");
        return errors;
    }

    private static void Format17Structure(AppPackageData p, IntegrationOwner owner, List<string> errors)
    {
        var events = p.Events.Where(e => e is not null).Select(e => (Event: e, At: $"events[{e.Code}]", Integration: (AppIntegrationDecl?)null))
            .Concat(p.Integrations.Where(g => g is not null)
                .SelectMany(g => g.Events.Where(e => e is not null).Select(e => (Event: e, At: $"integrations[{g.Code}].events[{e.Code}]", Integration: (AppIntegrationDecl?)g))));
        foreach (var (e, at, g) in events)
        {
            foreach (var fx in e.Effects.Where(x => x is not null))
            {
                var fat = $"{at}.effects[{fx.Code}]";
                if (fx.EachWhere is { } eachWhere)
                {
                    if (p.FormatVersion < PartnerEventFormatVersion) errors.Add($"{fat}: formatVersion {PartnerEventFormatVersion} 才支援 eachWhere");
                    else if (!CreatesRows(fx.Kind) || string.IsNullOrEmpty(fx.Each)) errors.Add($"{fat}.eachWhere: 只能用在有 each 的 create 效果");
                    else if (eachWhere.Count == 0) errors.Add($"{fat}.eachWhere: 至少要有一個條件");
                    foreach (var (w, i) in eachWhere.Select((w, i) => (w, i)))
                    {
                        var wat = $"{fat}.eachWhere[{i}]";
                        if (w is null || string.IsNullOrWhiteSpace(w.Field)) { errors.Add($"{wat}.field: 必填"); continue; }
                        if (w.Is is not null)
                        {
                            if (w.In is not null) errors.Add($"{wat}: is 與 in 只能擇一");   // 布林條件（s2g5，格式 22 由 Format22 檢查）
                        }
                        else if (w.In is not { Count: > 0 } || w.In.Any(string.IsNullOrWhiteSpace) || w.In.Distinct().Count() != w.In.Count)
                            errors.Add($"{wat}.in: 至少一個選項代號、不能重複");
                        if (w.OnEmpty is not (null or EventEachWhere.Skip or EventEachWhere.Fail)) errors.Add($"{wat}.onEmpty: 只能是 skip 或 fail");
                    }
                }
                if (fx.OfRecord is not null)
                {
                    if (p.FormatVersion < PartnerEventFormatVersion) errors.Add($"{fat}: formatVersion {PartnerEventFormatVersion} 才支援 ofRecord");
                    else if (fx.Kind != "reverse") errors.Add($"{fat}.ofRecord: 只能用在 reverse 效果");
                    else if (TemplateQualified.ModuleOf(fx.OfRecord) != e.Source) errors.Add($"{fat}.ofRecord: 必須是來源模組 {e.Source} 上的參照欄位");
                }
                foreach (var s in fx.Set.Where(s => s?.From?.Via is not null))
                {
                    var sat = $"{fat}.set[{s.To}]";
                    if (p.FormatVersion < PartnerEventFormatVersion) errors.Add($"{sat}: formatVersion {PartnerEventFormatVersion} 才支援 from.via");
                    else if (s.From!.Side == "line" && p.FormatVersion >= SubLineFormatVersion)
                    {
                        // 格式 22（s2g5）：side line 經 each 模組上的參照讀一層（例：子表列讀所屬明細列）
                        if (string.IsNullOrEmpty(fx.Each) || TemplateQualified.ModuleOf(s.From.Via!) != fx.Each)
                            errors.Add($"{sat}.from.via: side 為 line 時必須是 each 模組上的參照欄位");
                    }
                    else if (s.From!.Side != "header" || TemplateQualified.ModuleOf(s.From.Via!) != e.Source)
                        errors.Add($"{sat}.from.via: 必須是來源模組 {e.Source} 上的參照欄位、side 為 header");
                }
                foreach (var s in fx.Set.Where(s => s?.From?.Field == EventFrom.RowSymbol))
                {
                    var sat = $"{fat}.set[{s.To}]";
                    if (p.FormatVersion < PartnerEventFormatVersion) { errors.Add($"{sat}: formatVersion {PartnerEventFormatVersion} 才支援 $row"); continue; }
                    if (fx.Kind != "create" || string.IsNullOrEmpty(fx.Each) || s.From!.Side != "line")
                    {
                        errors.Add($"{sat}: $row 只能用在有 each 的 create 效果、side 為 line");
                        continue;
                    }
                    // 看不到擁有者時，目的欄位不是這個整合新增的就無從判斷
                    var judged = owner.Seen || g?.Fields.Any(f => f is not null && Qualify(f.Module, f.Code) == s.To) == true;
                    if (judged && !RowTargetOk(s.To, fx.Each!, p, owner.Fields, g)) errors.Add($"{sat}: $row 只能寫到指向 {fx.Each} 的明細追溯欄位（lineTrace）");
                }
            }
            if (e.CatchUp is { } catchUp)
            {
                // 補連動（§4.14）：只在整合事件、效果全是 create；states 的狀態由安裝時的 EventValidator 驗（夥伴來源的狀態要夥伴對照）
                if (p.FormatVersion < PartnerEventFormatVersion) errors.Add($"{at}.catchUp: formatVersion {PartnerEventFormatVersion} 才支援 catchUp");
                else if (g is null) errors.Add($"{at}.catchUp: 只有整合事件可以補連動");
                else if (e.Effects.Count == 0 || e.Effects.Any(fx => fx is null || fx.Kind != "create")) errors.Add($"{at}.catchUp: 補連動的事件效果必須全是 create");
                else if (catchUp.States is { } states && (states.Count == 0 || states.Any(string.IsNullOrWhiteSpace)))
                    errors.Add($"{at}.catchUp.states: 至少一個狀態代號");
            }
            if (SplitPartner(e.Source) is null) continue;
            // 夥伴觸發事件（§4.10）：只在整合裡、只能 create 擁有者自己的模組
            if (p.FormatVersion < PartnerEventFormatVersion) { errors.Add($"{at}.source: formatVersion {PartnerEventFormatVersion} 才支援夥伴來源的事件"); continue; }
            if (g is null) { errors.Add($"{at}.source: 只有整合事件的來源可以是夥伴模組"); continue; }
            if (e.Effects.Any(fx => fx is null || !CreatesRows(fx.Kind) || SplitPartner(fx.Target) is not null))
                errors.Add($"{at}.effects: 夥伴觸發事件只能新增（create）擁有者自己的模組，不收 update、reverse、custom，也不能寫夥伴的模組");
        }
    }

    /// <summary>$row 的目的欄位：明細追溯欄位，指向 each 模組（each 寫夥伴符號時比 app 與 key）。</summary>
    private static bool RowTargetOk(string? to, string each, AppPackageData p, Dictionary<string, TemplateField> fields, AppIntegrationDecl? g)
    {
        JsonElement? config = to is not null && fields.TryGetValue(to, out var own) ? own.Config : null;
        if (config is null && g is not null && SplitQualified(to) is { } q)
            config = g.Fields.FirstOrDefault(f => f is not null && f.Module == q.Module && f.Code == q.Field)?.Config;
        if (config is not { ValueKind: JsonValueKind.Object } c || RelationOf(c) != ReferenceRelation.LineTrace || ConfigObject(c, "refTarget") is not { } rt)
            return false;
        var (app, key) = (ConfigString(rt, "app"), ConfigString(rt, "key"));
        return SplitPartner(each) is { } partner ? app == partner.App && key == partner.Remainder : app is null && key == each && p.Modules.Any(m => m?.Code == each);
    }

    /// <summary>新增記錄的效果：create，以及格式 21 佔用帳的 claim／release（s2g4 C-06，同樣只新增擁有者自己的佔用帳列）。</summary>
    private static bool CreatesRows(string? kind) => kind is "create" or Domain.Entities.Dynamic.EventEffect.ClaimKind or Domain.Entities.Dynamic.EventEffect.ReleaseKind;
}
