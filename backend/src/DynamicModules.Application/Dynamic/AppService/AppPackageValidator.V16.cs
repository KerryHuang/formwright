using System.Text.Json;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Application.Dynamic.WorkflowService.Auto;
using DynamicModules.Domain.Entities.Dynamic;
using static DynamicModules.Application.Dynamic.TemplateService.TemplateGraph;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 16（s2e-b1）：轉移的 auto（自動轉移，§4.9）與整合 traceTotals[].where（來源適用條件，§4.12）。15 以下帶了整份拒絕（fail closed）。
// 驗證第 1、2 條與宣告形狀在這裡；第 3、4 條在本積木包內可判斷的部分也在這裡，跨積木包的由整合安裝時檢查（IntegrationAutoTransitionConflict）。
public static partial class AppPackageValidator
{
    private const int AutoFormatVersion = 16;

    private static void Format16Structure(AppPackageData p, Dictionary<string, TemplateField> fields, List<string> errors)
    {
        // 履約來源的適用條件（§4.12）：夥伴欄位在調和時才看得到，這裡只驗版本與形狀
        foreach (var g in p.Integrations.Where(g => g is not null))
            foreach (var (t, i) in (g.TraceTotals ?? []).Select((t, i) => (t, i)))
            {
                if (t?.Where is not { } w) continue;
                var at = $"integrations[{g.Code}].traceTotals[{i}].where";
                if (p.FormatVersion < AutoFormatVersion) errors.Add($"{at}: formatVersion {AutoFormatVersion} 才支援 where");
                else if (string.IsNullOrWhiteSpace(w.Field)) errors.Add($"{at}.field: 必填");
                else if (w.In is not { Count: > 0 } || w.In.Any(string.IsNullOrWhiteSpace) || w.In.Distinct().Count() != w.In.Count)
                    errors.Add($"{at}.in: 至少一個選項代號、不能重複");
            }
        foreach (var w in p.Workflows.Where(w => w is not null))
        {
            var autos = w.Transitions.Where(t => t?.Auto is not null).ToList();
            if (autos.Count == 0) continue;
            var wat = $"workflows[{w.Module}]";
            if (p.FormatVersion < AutoFormatVersion)
            {
                errors.Add($"{wat}.transitions: formatVersion {AutoFormatVersion} 才支援 auto");
                continue;
            }
            var states = w.States.Where(s => s is not null).GroupBy(s => s.Option).ToDictionary(g => g.Key, g => g.First());
            var used = new HashSet<string>();
            foreach (var t in autos)
            {
                var at = $"{wat}.transitions[{t.From}>{t.To}].auto";
                var a = t.Auto!;
                // 第 1 條：兩端
                if (t.From == t.To || !states.TryGetValue(t.From, out var from) || !states.TryGetValue(t.To, out var to))
                    errors.Add($"{at}: from、to 要是同一狀態流程的不同狀態");
                else if (from.ReadOnly || to.ReadOnly || from.Cancelled == true || to.Cancelled == true || from.LocksDownstream == true || to.LocksDownstream == true)
                    errors.Add($"{at}: from、to 不能是唯讀、取消類或鎖定下游的狀態");
                if (t.To == w.Initial) errors.Add($"{at}: to 不能是起始狀態");
                // 第 2 條：一個狀態只在一個自動轉移；沒有其他進入 to 的轉移、沒有 to → from
                if (!used.Add(t.From) | !used.Add(t.To)) errors.Add($"{at}: 一個狀態最多出現在一個自動轉移");
                if (w.Transitions.Any(x => x is not null && !ReferenceEquals(x, t) && x.To == t.To))
                    errors.Add($"{at}: 不能另有以 {t.To} 為目標的轉移");
                if (w.Transitions.Any(x => x is not null && x.From == t.To && x.To == t.From))
                    errors.Add($"{at}: 不能另有 {t.To} → {t.From} 的轉移");
                if (t.Groups.Count > 0 || t.Approval is not null) errors.Add($"{at}: 自動轉移不收 groups 與 approval");
                // 宣告形狀
                if (a.Op is not (AutoTransitionRule.Gte or AutoTransitionRule.Gt)) errors.Add($"{at}.op: 只能是 gte 或 gt");
                if (a.Lines is null)
                {
                    // 表頭條件（格式 32，s3c K-05）：field、compareTo.field 是本模組自己的數字欄位；不收 match（#207：形狀限制只放寬條件來源）
                    if (p.FormatVersion < CoreTwoFormatVersion) { errors.Add($"{at}.lines: formatVersion {CoreTwoFormatVersion} 才支援不寫 lines 的自動轉移（表頭條件）"); continue; }
                    if (a.Match is not null) errors.Add($"{at}.match: 表頭條件不收 match");
                    if (a.Field is null || !a.Field.StartsWith(w.Module + ".", StringComparison.Ordinal) || !fields.TryGetValue(a.Field, out var own) || !IsNumericField(own))
                        errors.Add($"{at}.field: 要是 {w.Module} 的數字欄位");
                    if (a.CompareTo is null || (a.CompareTo.Field is null) == (a.CompareTo.Value is null))
                        errors.Add($"{at}.compareTo: field 與 value 要二擇一");
                    else if (a.CompareTo.Field is { } hf && (!hf.StartsWith(w.Module + ".", StringComparison.Ordinal) || !fields.TryGetValue(hf, out var hc) || !IsNumericField(hc)))
                        errors.Add($"{at}.compareTo.field: 要是 {w.Module} 的數字欄位");
                    RulesThreeAndFour(t, at);
                    continue;
                }
                if (a.Match is not (AutoTransitionRule.All or AutoTransitionRule.Any)) errors.Add($"{at}.match: 只能是 all 或 any");
                var lines = p.Modules.FirstOrDefault(m => m?.Code == a.Lines);
                var parent = lines?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => RelationOf(f.Config) == ReferenceRelation.Detail);
                if (lines is null || parent is null || ConfigObject(parent.Config, "refTarget") is not { } pt || ConfigString(pt, "key") != w.Module)
                {
                    errors.Add($"{at}.lines: 要是 {w.Module} 的明細模組");
                    continue;
                }
                if (a.Field is null || !a.Field.StartsWith(a.Lines + ".", StringComparison.Ordinal) || !fields.TryGetValue(a.Field, out var field)
                    || ConfigObject(field.Config, "traceTotal") is null)
                    errors.Add($"{at}.field: 要是 {a.Lines} 宣告了 traceTotal 的欄位");
                if (a.CompareTo is null || (a.CompareTo.Field is null) == (a.CompareTo.Value is null))
                    errors.Add($"{at}.compareTo: field 與 value 要二擇一");
                else if (a.CompareTo.Field is { } cf && (!cf.StartsWith(a.Lines + ".", StringComparison.Ordinal) || !fields.TryGetValue(cf, out var c) || !IsNumericField(c)))
                    errors.Add($"{at}.compareTo.field: 要是 {a.Lines} 的數字欄位");
                RulesThreeAndFour(t, at);
            }

            // 第 3 條（本積木包內）：本模組不能是履約來源的狀態判斷模組——除非這個自動轉移的兩端對那個來源都算或都不算
            // （切換不改變累計，不會形成迴圈；s3c5 發票已開立 ⇄ 已結清，兩個狀態都算已開票量）；第 4 條：沒有事件以這一對的任一方向為觸發
            void RulesThreeAndFour(AppWorkflowTransition t, string at)
            {
                // states 省略表示非取消類都算；自動轉移的兩端不會是取消類（第 1 條），所以一律中立
                bool Neutral(AppTraceTotal tt) => tt.States is not { } s || s.Contains(t.From) == s.Contains(t.To);
                foreach (var g in p.Integrations.Where(g => g is not null))
                    foreach (var tt in g.TraceTotals ?? [])
                        if (tt is not null && StateModuleOf(p, tt.Module) == w.Module && !Neutral(tt))
                            errors.Add($"{at}: {w.Module} 是整合 {g.Code} 履約來源的狀態判斷模組，不能宣告改變累計的自動轉移");
                foreach (var tt in p.TraceTotals ?? [])
                    if (tt is not null && StateModuleOf(p, tt.Module) == w.Module && !Neutral(tt))
                        errors.Add($"{at}: {w.Module} 是頂層履約來源的狀態判斷模組，不能宣告改變累計的自動轉移");
                // 第 4 條（本積木包內）：沒有事件以這一對的任一方向為觸發
                foreach (var e in p.Events.Concat(p.Integrations.Where(g => g is not null).SelectMany(g => g.Events)).Where(e => e is not null))
                    if (e.Source == w.Module && e.Trigger is { On: "transition" } tr && AutoTransitionRules.TriggeredBy(t.From, t.To, tr.From, tr.To))
                        errors.Add($"{at}: 事件 {e.Code} 以這個自動轉移為觸發，系統依數量切換時不會觸發事件");
            }
        }
    }

    /// <summary>履約來源的狀態判斷模組：來源是明細時是它的表頭，否則是來源自己。</summary>
    private static string? StateModuleOf(AppPackageData p, string? module)
    {
        var m = p.Modules.FirstOrDefault(x => x?.Code == module);
        var parent = m?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => RelationOf(f.Config) == ReferenceRelation.Detail);
        return parent is not null && ConfigObject(parent.Config, "refTarget") is { } pt ? ConfigString(pt, "key") ?? module : module;
    }
}
