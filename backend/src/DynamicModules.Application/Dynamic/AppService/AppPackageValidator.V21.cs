using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 21（s2g4 預留與可用量）：分錄的 balance／allocation、效果 claim／release、檢查等級、整合事件的 activeIsPolicy；
// s2g4b 加觸發 action／schedule（at、orderBy）與 amend 的 mode、releaseSet。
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
        {
            for (var j = 0; j < (e?.Effects?.Count ?? 0); j++)
                if (e!.Effects[j] is { } fx) EffectShape(fx, $"{at}.effects[{j}]", errors);
            if (e?.Trigger is { } trigger) TriggerShape(p, e, trigger, at, errors);
            if (e?.Amend is { Mode: not null } amend) AmendModeShape(e, amend, at, errors);
        }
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

    /// <summary>
    /// 手動動作與排程觸發（s2g4 C-09、C-10）：都沒有 to、watch；排程要有 HH:mm 的 at，orderBy 是來源模組的欄位；
    /// 其他觸發不能寫 at、orderBy。from 是記錄目前的狀態，來源狀態機在本套件時檢查（夥伴的交安裝時的 EventValidator）。
    /// </summary>
    private static void TriggerShape(AppPackageData p, AppEvent e, AppEventTrigger t, string at, List<string> errors)
    {
        if (t.On is not (EventTrigger.ActionOn or EventTrigger.ScheduleOn))
        {
            if (t.At is not null || t.OrderBy is not null) errors.Add($"{at}.trigger: at、orderBy 只能用在 schedule");
            return;
        }
        if (t.To is not null || t.Watch is not null) errors.Add($"{at}.trigger: {t.On} 不能寫 to、watch");
        if (t.On == EventTrigger.ActionOn && (t.At is not null || t.OrderBy is not null)) errors.Add($"{at}.trigger: at、orderBy 只能用在 schedule");
        if (t.On == EventTrigger.ScheduleOn)
        {
            if (!EventService.EventSchedule.TryParseAt(t.At, out _)) errors.Add($"{at}.trigger.at: 要是 HH:mm（00:00 到 23:59）");
            foreach (var f in t.OrderBy ?? [])
                if (string.IsNullOrEmpty(f) || !f.StartsWith(e.Source + ".", StringComparison.Ordinal))
                    errors.Add($"{at}.trigger.orderBy: {f} 必須是來源模組 {e.Source} 的欄位");
        }
        if (p.Workflows.FirstOrDefault(w => w?.Module == e.Source) is { } wf)
            foreach (var s in (t.From ?? []).Where(s => !wf.States.Any(x => x?.Option == s)))
                errors.Add($"{at}.trigger: {s} 不是 {e.Source} 狀態機裡的狀態");
    }

    /// <summary>佔用效果的調和模式（s2g4 C-12）：resync 只能用在全是 claim 的事件、ignore 只能用在全是 release 的事件；有 mode 時不寫 s2f 的鍵。</summary>
    private static void AmendModeShape(AppEvent e, AppAmend amend, string at, List<string> errors)
    {
        if (amend.UpdateWhen is not null || amend.Set.Count > 0 || amend.CancelWhenZero is not null || amend.Notify is not null)
            errors.Add($"{at}.amend: 有 mode 時不能寫 updateWhen、set、cancelWhenZero、notify");
        switch (amend.Mode)
        {
            case EventAmend.ResyncMode:
                if (e.Effects.Count == 0 || e.Effects.Any(x => x?.Kind != EventEffect.ClaimKind)) errors.Add($"{at}.amend.mode: resync 只能用在效果全是 claim 的自動動作");
                // releaseSet 每項都是 to＋const（審查 B4）；to 要在每個 claim 的目標佔用帳上（設計器驗證再查欄位是否存在、啟用）
                for (var i = 0; i < (amend.ReleaseSet?.Count ?? 0); i++)
                {
                    var s = amend.ReleaseSet![i];
                    if (s is null) errors.Add($"{at}.amend.releaseSet[{i}]: 不能是 null");
                    else if (string.IsNullOrEmpty(s.To) || s.Const is null || s.From is not null || s.Formula is not null)
                        errors.Add($"{at}.amend.releaseSet[{i}]: 只能寫 to 與 const");
                    else if (e.Effects.Any(x => x is not null && !s.To.StartsWith(x.Target + ".", StringComparison.Ordinal)))
                        errors.Add($"{at}.amend.releaseSet[{i}].to: {s.To} 必須是佔用效果目標的欄位");
                }
                break;
            case EventAmend.IgnoreMode:
                if (e.Effects.Count == 0 || e.Effects.Any(x => x?.Kind != EventEffect.ReleaseKind)) errors.Add($"{at}.amend.mode: ignore 只能用在效果全是 release 的自動動作");
                if (amend.ReleaseSet is not null) errors.Add($"{at}.amend.releaseSet: 只能用在 resync");
                break;
            default:
                errors.Add($"{at}.amend.mode: 只能是 resync 或 ignore");
                break;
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
