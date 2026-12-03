using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.WorkflowService;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 18（s2f）：狀態的 amending（變更狀態，§4.1）。17 以下帶了整份拒絕（fail closed）；
// 結構規則與設計器存檔共用 WorkflowSaveValidator.AmendingRuleErrors。之後同版的新鍵（事件 amend、欄位 toleranceField、defaultChain）也加在這裡。
public static partial class AppPackageValidator
{
    public const int AmendFormatVersion = 18;

    private static void Format18Structure(AppPackageData p, List<string> errors, Dictionary<string, MessageRef> refs)
    {
        Format18Events(p, errors);
        foreach (var w in p.Workflows.Where(w => w is not null))
        {
            var wat = $"workflows[{w.Module}]";
            var states = w.States.Where(s => s is not null).ToList();
            var flagged = states.Where(s => s.Amending is not null).ToList();
            if (flagged.Count == 0) continue;
            if (p.FormatVersion < AmendFormatVersion)
            {
                foreach (var s in flagged)
                    errors.Add($"{wat}.states[{s.Option}].amending: formatVersion {AmendFormatVersion} 才支援 amending");
                continue;
            }
            var bad = flagged.Where(s => !s.AmendingFlagOf().Valid).ToList();
            foreach (var s in bad)
                errors.Add($"{wat}.states[{s.Option}].amending: 必須是 true 或 {{ \"reasonRequired\": true|false }}");
            if (bad.Count > 0) continue;

            // 以代號換成暫時 Id 跑共用規則
            var ids = states.Select((s, i) => (s.Option, Id: (long)i + 1)).GroupBy(x => x.Option).ToDictionary(g => g.Key, g => g.First().Id);
            var codes = ids.ToDictionary(x => x.Value, x => x.Key);
            var shapes = states.Select(s => new WorkflowState(ids[s.Option], s.ReadOnly, s.Editable ?? false, s.Cancelled ?? false,
                s.LocksDownstream ?? false, s.AmendingFlagOf().Flag)).ToList();
            var transitions = w.Transitions.Where(t => t is not null && ids.ContainsKey(t.From) && ids.ContainsKey(t.To))
                .Select(t => new WorkflowTransition(ids[t.From], ids[t.To], [], null, t.Auto is null ? null : AutoPlaceholder)).ToList();
            var initial = w.Initial is { } init && ids.TryGetValue(init, out var initId) ? initId : 0;
            foreach (var (key, id) in WorkflowSaveValidator.AmendingRuleErrors(shapes, transitions, initial))
                Keyed(errors, refs, key, codes[id]);
        }
    }

    /// <summary>事件的 amend（s2f §6.1）：17 以下帶了整份拒絕；形狀（只有一個 create＋each 效果、各鍵必填）在這裡，引用在安裝時由 EventValidator 驗。</summary>
    private static void Format18Events(AppPackageData p, List<string> errors)
    {
        var events = p.Events.Where(e => e is not null).Select(e => (Event: e, At: $"events[{e.Code}]"))
            .Concat(p.Integrations.Where(g => g is not null)
                .SelectMany(g => g.Events.Where(e => e is not null).Select(e => (Event: e, At: $"integrations[{g.Code}].events[{e.Code}]"))));
        foreach (var (e, at) in events)
        {
            if (e.Amend is not { } amend) continue;
            if (p.FormatVersion < AmendFormatVersion) { errors.Add($"{at}: formatVersion {AmendFormatVersion} 才支援 amend"); continue; }
            if (e.Effects.Count != 1 || e.Effects[0] is not { Kind: "create" } fx || string.IsNullOrEmpty(fx.Each))
                errors.Add($"{at}.amend: 只能用在只有一個逐列新增（create＋each）效果的事件");
            if (amend.UpdateWhen is null) errors.Add($"{at}.amend.updateWhen: 必填");
            else if (amend.UpdateWhen.States.Any(string.IsNullOrWhiteSpace)) errors.Add($"{at}.amend.updateWhen.states: 不能有空白");
            if (amend.Set.Any(string.IsNullOrWhiteSpace)) errors.Add($"{at}.amend.set: 不能有空白");
            if (amend.CancelWhenZero is { } c && (string.IsNullOrWhiteSpace(c.Field) || string.IsNullOrWhiteSpace(c.To)))
                errors.Add($"{at}.amend.cancelWhenZero: field 與 to 必填");
            if (amend.Notify is { } n && n.Groups.Any(g => string.IsNullOrWhiteSpace(g) || !p.Groups.Any(x => x?.Code == g)))
                errors.Add($"{at}.amend.notify.groups: 必須是 groups 裡的群組代號");
        }
    }

    /// <summary>只用來標示「這是自動轉移」，規則不讀內容。</summary>
    private static readonly AutoTransitionRule AutoPlaceholder = new(0, AutoTransitionRule.All, 0, AutoTransitionRule.Gte, CompareValue: 0);
}
