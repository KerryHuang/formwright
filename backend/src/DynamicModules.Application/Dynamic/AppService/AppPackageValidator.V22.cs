using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Domain.Text;
using static DynamicModules.Application.Dynamic.TemplateService.TemplateGraph;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 22（s2g5）：明細子表（C-05，明細的明細，最多兩層）、餘額的 suggest（C-06）、create 效果的 match 與 as（C-08）。
// 21 以下出現新鍵整份拒絕（AppJson.Format22KeysInOlderFormat）；子表關係不是新鍵（明細參照指向另一個明細模組），在這裡依結構判斷。
public static partial class AppPackageValidator
{
    public const int SubLineFormatVersion = 22;

    /// <summary>
    /// 明細模組代號 → 表頭模組代號（本積木包內）。子表：表頭本身也是明細；再往上一層還是明細就超過兩層（SubLineDepthExceeded）。
    /// </summary>
    private static void Format22Structure(AppPackageData p, List<string> errors)
    {
        var parents = TemplateService.TemplateInstantiator.DetailParentsOf(AppPackageAdapter.ToTemplate(p));
        foreach (var (child, parent) in parents)
        {
            if (!parents.TryGetValue(parent, out var grand)) continue;
            if (p.FormatVersion < SubLineFormatVersion)
                errors.Add($"{child}: formatVersion {SubLineFormatVersion} 才支援明細子表（明細的明細）");
            else if (parents.ContainsKey(grand) || grand == child)
                errors.Add($"{child}: {SubLineDepthText}");
        }
        // 進入狀態時檢查（D-105）：形狀在這裡，狀態欄位屬於哪個表頭、選項存不存在交安裝時的 CheckValidator
        var checks = p.Checks.Select((c, i) => (c, $"checks[{i}]"))
            .Concat(p.Integrations.Where(g => g is not null).SelectMany(g => g.Checks.Select((c, i) => (c, $"integrations[{g.Code}].checks[{i}]"))));
        foreach (var (c, at) in checks)
            if (c?.OnEnter is { } on && (string.IsNullOrEmpty(on.Status) || on.States is not { Count: > 0 } || on.States.Any(string.IsNullOrEmpty)))
                errors.Add($"{at}.onEnter: 要有 status 與至少一個 states");
        Format22Shapes(p, errors);
    }

    /// <summary>
    /// 格式 22 新結構在轉換（codec）前的形狀檢查（s2g5 審查 R13）：null 項目、必填、互斥鍵一律拒絕，不讓 codec 拋例外或靜默丟掉輸入。
    /// 引用的欄位存不存在交給既有的符號檢查與安裝時驗證。
    /// </summary>
    private static void Format22Shapes(AppPackageData p, List<string> errors)
    {
        for (var i = 0; i < p.Ledgers.Count; i++)
        {
            if (p.Ledgers[i]?.Balance is not { } b) continue;
            var at = $"ledgers[{i}].balance";
            if (b.Suggest is { } suggest
                && (suggest.Order is not { Count: > 0 and <= 5 } || suggest.Order.Any(k => k is null || string.IsNullOrEmpty(k.Via) || string.IsNullOrEmpty(k.Field))))
                errors.Add($"{at}.suggest.order: 要有 1 到 5 個排序鍵，每個都要有 via 與 field");
            // 成立前提（審查 R8）：ref、field 必填，eq 是布林或選項
            static bool BadOnlyIf(AppLedgerOnlyIf? o) => o is not null && (string.IsNullOrEmpty(o.Ref) || string.IsNullOrEmpty(o.Field)
                || o.Eq.ValueKind is not (System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False or System.Text.Json.JsonValueKind.String));
            // 自動分配（§10.4）：dim、qty、need 必填，dims 不能有空值，when 的 eq 是布林或選項
            foreach (var f in b.Suggest?.Fill ?? [])
            {
                if (f is null || string.IsNullOrEmpty(f.Dim) || string.IsNullOrEmpty(f.Qty) || string.IsNullOrEmpty(f.Need)
                    || f.Dims is not { Count: > 0 } || f.Dims.Any(string.IsNullOrEmpty))
                    errors.Add($"{at}.suggest.fill: 每項都要有 dim、qty、need 與至少一個 dims，且不能有空值");
                else if ((f.When ?? []).Any(w => w is null || string.IsNullOrEmpty(w.Field)
                             || w.Eq.ValueKind is not (System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False or System.Text.Json.JsonValueKind.String)))
                    errors.Add($"{at}.suggest.fill[{f.Dim}].when: 每個條件要有 field 與 eq（布林或選項）");
            }
            foreach (var k in b.Suggest?.Order ?? [])
                if (BadOnlyIf(k?.OnlyIf)) errors.Add($"{at}.suggest.order[{k!.Field}].onlyIf: 要有 ref、field 與 eq（布林或選項）");
            foreach (var x in b.Exclude ?? [])
                if (BadOnlyIf(x?.OnlyIf)) errors.Add($"{at}.exclude[{x!.Code}].onlyIf: 要有 ref、field 與 eq（布林或選項）");
            foreach (var x in b.Exclude ?? [])
            {
                if (x?.Before is not { } before) continue;
                if (before != LedgerExclude.BeforeToday) errors.Add($"{at}.exclude[{x.Code}].before: 只能是 \"{LedgerExclude.BeforeToday}\"");
                if (x.Eq.ValueKind != System.Text.Json.JsonValueKind.Undefined) errors.Add($"{at}.exclude[{x.Code}]: eq 與 before 只能擇一");
            }
            foreach (var x in b.Exclude ?? [])
                if (x?.SoonDays is { } sd && (x.Before is null || string.IsNullOrEmpty(sd.Ref) || string.IsNullOrEmpty(sd.Field)))
                    errors.Add($"{at}.exclude[{x.Code}].soonDays: 只配 before，要有 ref 與 field");
        }
        var events = p.Events.Select((e, i) => (e, $"events[{i}]"))
            .Concat(p.Integrations.Where(g => g is not null).SelectMany(g => g.Events.Select((e, i) => (e, $"integrations[{g.Code}].events[{i}]"))));
        foreach (var (e, eat) in events)
            foreach (var fx in e?.Effects ?? [])
            {
                if (fx is null) continue;
                var at = $"{eat}.effects[{fx.Code}]";
                if (fx.Match is { } match)
                {
                    if (match.Fields is not { Count: > 0 } || match.Fields.Any(string.IsNullOrEmpty))
                        errors.Add($"{at}.match.fields: 至少一個欄位，且不能有空值");
                    if (match.Mode is not (EventMatch.Use or EventMatch.Reject)) errors.Add($"{at}.match.mode: 只能是 use 或 reject");
                }
                if (fx.As is { } name && !System.Text.RegularExpressions.Regex.IsMatch(name, CodeFormats.ResultName))
                    errors.Add($"{at}.as: 要是小寫英文開頭的英數字，最多 40 字（同 schema）");
            }
        var conversions = p.Conversions.Select((c, i) => (c, $"conversions[{i}]"))
            .Concat(p.Integrations.Where(g => g is not null).SelectMany(g => (g.Conversions ?? []).Select((c, i) => (c, $"integrations[{g.Code}].conversions[{i}]"))));
        foreach (var (c, at) in conversions)
            if (c?.Lines?.SubLines is { } sl
                && (string.IsNullOrEmpty(sl.SourceModule) || string.IsNullOrEmpty(sl.TargetModule) || sl.Copy is null
                    || sl.Copy.Any(x => x is null || string.IsNullOrEmpty(x.From) || string.IsNullOrEmpty(x.To))))
                errors.Add($"{at}.lines.subLines: 要有 sourceModule、targetModule 與 copy（每項都要有 from、to）");
        foreach (var (c, at) in conversions)
            if (c?.Lines?.SubLines is { Quantity: { } q } qsl && (string.IsNullOrEmpty(q.From) || string.IsNullOrEmpty(q.To) || string.IsNullOrEmpty(qsl.SourceField)))
                errors.Add($"{at}.lines.subLines.quantity: 要有 from、to，且要宣告 sourceField（扣已轉量要靠追溯）");
    }

    /// <summary>套件驗證是靜態檢查，訊息用繁中固定句（同其他格式檢查）；執行期同一條規則的訊息鍵是 SubLineDepthExceeded。</summary>
    internal const string SubLineDepthText = "明細最多兩層（表頭 → 明細 → 子表），子表不能再有明細";
}
