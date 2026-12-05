using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 21（s2g4 預留與可用量）：分錄的 balance／allocation、效果 claim／release、檢查等級、整合事件的 activeIsPolicy。
// 20 以下帶了新鍵整份拒絕（AppJson.Format21KeysInOlderFormat）；欄位與模組的引用由安裝時的設計器驗證把關（LedgerValidator、EventValidator）。
public static partial class AppPackageValidator
{
    private static void Format21Structure(AppPackageData p, List<string> errors)
    {
        for (var i = 0; i < p.Events.Count; i++)
            if (p.Events[i]?.ActiveIsPolicy is not null) errors.Add($"events[{i}].activeIsPolicy: 只能用在整合裡的自動動作");
        var events = p.Events.Select((e, i) => (e, $"events[{i}]"))
            .Concat(p.Integrations.Where(g => g is not null).SelectMany(g => g.Events.Select((e, i) => (e, $"integrations[{g.Code}].events[{i}]"))));
        foreach (var (e, at) in events)
            for (var j = 0; j < (e?.Effects?.Count ?? 0); j++)
                if (e!.Effects[j] is { } fx) EffectShape(fx, $"{at}.effects[{j}]", errors);
        var checks = p.Checks.Select((c, i) => (c, $"checks[{i}]"))
            .Concat(p.Integrations.Where(g => g is not null).SelectMany(g => g.Checks.Select((c, i) => (c, $"integrations[{g.Code}].checks[{i}]"))));
        foreach (var (c, at) in checks)
            if (c?.Severity is not (null or CheckDefinition.SeverityWarn or CheckDefinition.SeverityBlock)) errors.Add($"{at}.severity: 只能是 warn 或 block");

        var balances = p.Ledgers.Where(l => l?.Balance is not null).Select(l => l.Module).ToHashSet();
        for (var i = 0; i < p.Ledgers.Count; i++)
        {
            if (p.Ledgers[i] is not { } l) continue;
            var at = $"ledgers[{i}]";
            if (l.Balance is not null && l.Allocation is not null) errors.Add($"{at}: balance 與 allocation 只能擇一");
            if (l.Balance is { } b)
            {
                if (string.IsNullOrEmpty(b.Qty) || b.Dims is not { Count: > 0 and <= LedgerService.LedgerValidator.MaxDims })
                    errors.Add($"{at}.balance: 要有 qty 與 1 到 {LedgerService.LedgerValidator.MaxDims} 個 dims");
                var codes = new HashSet<string>();
                foreach (var x in b.Exclude ?? [])
                    if (x is null || string.IsNullOrEmpty(x.Code) || !codes.Add(x.Code) || string.IsNullOrEmpty(x.Via) || string.IsNullOrEmpty(x.Field))
                        errors.Add($"{at}.balance.exclude: 每項要有不重複的 code、via、field");
            }
            if (l.Allocation is { } a)
            {
                if (string.IsNullOrEmpty(a.Of) || !balances.Contains(a.Of) || a.Of == l.Module)
                    errors.Add($"{at}.allocation.of: 要是本積木包另一本宣告了 balance 的分錄模組");
                if (string.IsNullOrEmpty(a.Qty) || a.Dims is not { Count: > 0 }) errors.Add($"{at}.allocation: 要有 qty 與 dims");
                if (a.Guard?.Severity is not (CheckDefinition.SeverityWarn or CheckDefinition.SeverityBlock))
                    errors.Add($"{at}.allocation.guard.severity: 只能是 warn 或 block");
            }
        }
    }

    private static void EffectShape(AppEffect fx, string at, List<string> errors)
    {
        var claim = fx.Kind == EventEffect.ClaimKind;
        var release = fx.Kind == EventEffect.ReleaseKind;
        if (!claim && !release)
        {
            if (fx.Key is not null || fx.KeyFrom is not null || fx.Amount is not null || fx.AltRatio is not null || fx.OnShort is not null)
                errors.Add($"{at}: key、keyFrom、amount、altRatio、onShort 只能用在 claim 或 release");
            return;
        }
        if (string.IsNullOrEmpty(fx.Key)) errors.Add($"{at}.key: claim 與 release 必須指定 key");
        if (claim && fx.Amount is null) errors.Add($"{at}.amount: claim 必須指定數量公式");
        if (release && (fx.OnShort is not null || fx.AltRatio is not null)) errors.Add($"{at}: onShort 與 altRatio 只能用在 claim");
        if (claim && fx.KeyFrom is not null) errors.Add($"{at}.keyFrom: 只能用在 release");
        if (fx.OnShort is not (null or EventEffect.OnShortPartial or EventEffect.OnShortReject)) errors.Add($"{at}.onShort: 只能是 partial 或 reject");
    }
}
