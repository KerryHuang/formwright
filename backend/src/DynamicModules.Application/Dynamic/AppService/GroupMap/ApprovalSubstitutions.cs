using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Domain.Approvals;

namespace DynamicModules.Application.Dynamic.AppService.GroupMap;

/// <summary>
/// 開啟時因群組略過而由備援頂替的簽核來源，現在還有哪些沒接回去（v4 修正輪主控裁決 7）。依據是目前生效的定義：
/// 開啟時寫下的對不上標記（UnmatchedGroups、CandidatesUnmatched）、整份拿掉的備援、少掉的通知收件人。
/// </summary>
internal static class ApprovalSubstitutions
{
    /// <param name="declared">套件裡引用這個群組的每一處（把這個群組當成略過算出來的）。</param>
    /// <param name="map">積木包群組目前的對應；只用來認出收件人裡哪些群組是別的代號帶來的。</param>
    public static IEnumerable<AppApprovalFlowCodec.Substitution> Unresolved(
        AppApprovalFlow package, ApprovalDefinition current, IReadOnlyList<AppApprovalFlowCodec.Substitution> declared, IReadOnlyDictionary<string, long?> map)
    {
        var graph = ApprovalGraphConversion.FromSequence(current);
        var nodes = (graph.Nodes ?? []).ToDictionary(n => n.Id, StringComparer.Ordinal);
        var original = (AppApprovalFlowCodec.AsGraph(package).Nodes ?? []).OfType<AppApprovalNode>().ToDictionary(n => n.Id, StringComparer.Ordinal);
        var by = graph.FallbackApprovers is not null ? AppApprovalFlowCodec.ByFlowFallback : AppApprovalFlowCodec.ByPolicyDefault;
        foreach (var s in declared)
        {
            var node = s.Stage is null ? null : nodes.GetValueOrDefault(s.Stage);
            var source = s.Stage is null ? null : original.GetValueOrDefault(s.Stage);
            var open = s.Kind switch
            {
                // 標記存的是開啟時那個語系的群組名稱
                AppApprovalFlowCodec.KindApprovers => node?.Approvers?.UnmatchedGroups is { } names
                    && names.Any(n => n == s.Group || s.GroupName.Values.Any(v => v.Value == n)),
                AppApprovalFlowCodec.KindCandidates => node?.Approvers is { CandidatesUnmatched: true } && Blamed(source?.Approvers?.CandidateGroups, s.Group, map),
                AppApprovalFlowCodec.KindFallback => graph.FallbackApprovers is null && Blamed(package.FallbackApprovers?.Groups, s.Group, map),
                _ => NotifyMissing(node, source, s.Group, map, nodes.Values)
            };
            if (open) yield return s with { ReplacedBy = s.Kind is AppApprovalFlowCodec.KindApprovers or AppApprovalFlowCodec.KindCandidates ? by : s.ReplacedBy };
        }
    }

    /// <summary>候選群組與備援只要有一個代號略過就整個來源失效：仍有沒對應的代號就算它的，全部都對應了才算到每一個代號（分不出當初是哪一個）。</summary>
    private static bool Blamed(IReadOnlyCollection<string>? codes, string code, IReadOnlyDictionary<string, long?> map) =>
        map.GetValueOrDefault(code) is null || (codes ?? []).All(c => map.GetValueOrDefault(c) is not null);

    /// <summary>通知節點沒有標記：收件人裡有這個群組，或有不是別的代號帶來的群組（管理員自己加的），就算接回去了。</summary>
    private static bool NotifyMissing(ApprovalNodeDef? node, AppApprovalNode? source, string code, IReadOnlyDictionary<string, long?> map, IEnumerable<ApprovalNodeDef> all)
    {
        static IEnumerable<long> Groups(ApprovalNodeDef n) => (n.Recipients ?? []).SelectMany(r => r.GroupIds ?? []);
        var mine = map.GetValueOrDefault(code);
        var others = (source?.Recipients ?? []).SelectMany(r => r?.Groups ?? []).Where(c => c != code).ToList();
        if (node is not null)
        {
            var fromOthers = others.Select(c => map.GetValueOrDefault(c)).OfType<long>().ToHashSet();
            return Groups(node).All(id => id != mine && fromOthers.Contains(id));
        }
        // 節點不在：收件人全是略過的群組時開啟才會拿掉它；還有別的收件人就是管理員自己刪的
        var dropped = others.Count == 0 && (source?.Recipients ?? []).All(r => r?.Groups is { Count: > 0 });
        return dropped && (mine is null || !all.Any(n => n.Kind == ApprovalNodeKinds.Notify && Groups(n).Contains(mine.Value)));
    }
}
