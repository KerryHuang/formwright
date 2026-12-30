using DynamicModules.Application.Common.Security;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.AppService.GroupMap;

/// <summary>
/// 開啟與更新積木包同時收緊好幾個群組的欄位時，成員會不會失去不該失去的（#570）。欄位例外取使用者所有群組最嚴，收緊一個群組會連帶收走成員從別處得到的；
/// 分開看每個群組會互相當成對方已經收走，所以對最後要寫入的完整組合一起判斷。
/// 可以失去的只有一種：某些要收緊的群組自己單獨就看得到（或改得了），收緊後它們自己也沒有了，而且拿掉這幾個群組，這個人本來就沒有——那是套件要對這些群組收緊，
/// 由開啟、更新的人決定。其他群組或個人授權給的、要幾個群組合起來才有的（讀取在一組、價格在另一組），都不能收走。
/// </summary>
internal sealed class GroupMapTogether(List<Module> family, IEnumerable<IReadOnlyDictionary<long, PermissionInputs>> members, FieldWritePaths paths)
{
    private readonly List<(Module Module, RollupSourceMask Mask)> _family = family.Select(m => (m, GroupMapImpact.AllVisible(m))).ToList();
    private readonly List<IReadOnlyDictionary<long, PermissionInputs>> _people = members.GroupBy(GroupMapImpact.Signature, StringComparer.Ordinal).Select(g => g.First()).ToList();

    private GroupMapImpact.Access Of(IReadOnlyDictionary<long, PermissionInputs> person, IEnumerable<long> groups, Func<long, IReadOnlyDictionary<long, TargetGrants>> grants) =>
        GroupMapImpact.Of(family.ToDictionary(m => m.Id, m => groups.Where(person[m.Id].GroupIds.Contains)
            .Aggregate(person[m.Id], (p, g) => GroupMapImpact.Overlay(p, m, g, grants(g)[m.Id]))), _family, paths);

    /// <param name="start">要決定的每個群組，整個動作之前的授權。</param>
    /// <param name="after">照目前的結論寫下去之後的授權：看哪些群組自己也會失去。</param>
    /// <param name="applied">要檢查的樣子；檢查完整組合時和 <paramref name="after"/> 相同，找出是哪一項造成時只含那一項收緊。</param>
    public bool Takes(IReadOnlyDictionary<long, IReadOnlyDictionary<long, TargetGrants>> start, IReadOnlyDictionary<long, IReadOnlyDictionary<long, TargetGrants>> after,
        IReadOnlyDictionary<long, IReadOnlyDictionary<long, TargetGrants>> applied)
    {
        var alone = start.Keys.ToDictionary(g => g, g => GroupMapImpact.OnlyIn(g, family));
        var own = start.Keys.ToDictionary(g => g, g => (Had: Of(alone[g], [g], x => start[x]), Keeps: Of(alone[g], [g], x => after[x])));
        return _people.Any(person => Takes(person, start, own, Of(person, start.Keys, g => applied[g])));
    }

    private bool Takes(IReadOnlyDictionary<long, PermissionInputs> person, IReadOnlyDictionary<long, IReadOnlyDictionary<long, TargetGrants>> start,
        IReadOnlyDictionary<long, (GroupMapImpact.Access Had, GroupMapImpact.Access Keeps)> own, GroupMapImpact.Access now)
    {
        var mine = own.Where(g => person[family[0].Id].GroupIds.Contains(g.Key)).ToList();
        var without = new Dictionary<string, GroupMapImpact.Access>(StringComparer.Ordinal);
        // 拿掉這幾個群組給的動作與可見列，現有的欄位限制留著
        GroupMapImpact.Access Without(IReadOnlyCollection<long> groups)
        {
            var key = string.Join(",", groups);
            return without.TryGetValue(key, out var known) ? known : without[key] = Of(person, start.Keys,
                g => groups.Contains(g) ? start[g].ToDictionary(x => x.Key, x => TargetGrants.None with { Fields = x.Value.Fields }) : start[g]);
        }
        bool Lost(Func<GroupMapImpact.Access, Dictionary<(PermissionAction, long), IReadOnlyList<DataScope>>> part) => part(Without([])).Any(had =>
        {
            var kept = part(now).GetValueOrDefault(had.Key) ?? [];
            if (DataScopeOrder.AllCovered(had.Value, kept)) return false;
            var givers = mine.Where(g => part(g.Value.Had).ContainsKey(had.Key) && !part(g.Value.Keeps).ContainsKey(had.Key)).ToList();
            return !DataScopeOrder.AllCovered(had.Value, [.. givers.SelectMany(g => part(g.Value.Had)[had.Key])])
                || !DataScopeOrder.AllCovered(part(Without([.. givers.Select(g => g.Key)])).GetValueOrDefault(had.Key) ?? [], kept);
        });
        // 簽核時改得了的欄位，只算本來就有讀取的人：沒有讀取的人簽核時用臨時讀取，不看是誰給的
        bool LostSigning() => Without([]).Signable.Where(f => !now.Signable.Contains(f)).Any(f =>
            Without([.. mine.Where(g => g.Value.Had.Signable.Contains(f) && !g.Value.Keeps.Signable.Contains(f)).Select(g => g.Key)]) is var others
            && others.Actions.ContainsKey((PermissionAction.Read, 0)) && others.Signable.Contains(f));
        return Lost(a => a.Seen) || Lost(a => a.Written) || LostSigning();
    }
}
