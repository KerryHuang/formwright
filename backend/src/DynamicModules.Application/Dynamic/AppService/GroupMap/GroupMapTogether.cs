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
/// <param name="start">要決定的每個群組，整個動作之前的授權；只看它的結果整次規劃都不變，各算一次。</param>
internal sealed class GroupMapTogether(List<Module> family, IEnumerable<IReadOnlyDictionary<long, PermissionInputs>> members,
    IReadOnlyDictionary<long, IReadOnlyDictionary<long, TargetGrants>> start, FieldWritePaths paths)
{
    private readonly List<(Module Module, RollupSourceMask Mask)> _family = family.Select(m => (m, GroupMapImpact.AllVisible(m))).ToList();
    /// <summary>權限來源一樣的人算一次就好；Without 是拿掉某幾個群組之後的樣子（鍵是群組 id）。</summary>
    private readonly List<(IReadOnlyDictionary<long, PermissionInputs> Person, Dictionary<string, GroupMapImpact.Access> Without)> _people =
        members.GroupBy(GroupMapImpact.Signature, StringComparer.Ordinal).Select(g => (g.First(), new Dictionary<string, GroupMapImpact.Access>(StringComparer.Ordinal))).ToList();
    private readonly Dictionary<long, GroupMapImpact.Access> _had = [];

    private GroupMapImpact.Access Of(IReadOnlyDictionary<long, PermissionInputs> person, IEnumerable<long> groups, Func<long, IReadOnlyDictionary<long, TargetGrants>> grants) =>
        GroupMapImpact.Of(family.ToDictionary(m => m.Id, m => groups.Where(person[m.Id].GroupIds.Contains)
            .Aggregate(person[m.Id], (p, g) => GroupMapImpact.Overlay(p, m, g, grants(g)[m.Id]))), _family, paths);

    /// <summary>
    /// 回傳的函式判斷一個樣子會不會收走不該收的：檢查完整組合時給 <paramref name="after"/>，找出是哪一項造成時給只含那一項收緊的。
    /// </summary>
    /// <param name="after">照目前的結論寫下去之後的授權：看哪些群組自己也會失去。同一輪不變，只算一次。</param>
    public Func<IReadOnlyDictionary<long, IReadOnlyDictionary<long, TargetGrants>>, bool> Against(IReadOnlyDictionary<long, IReadOnlyDictionary<long, TargetGrants>> after)
    {
        GroupMapImpact.Access Alone(long group, IReadOnlyDictionary<long, IReadOnlyDictionary<long, TargetGrants>> grants) => Of(GroupMapImpact.OnlyIn(group, family), [group], g => grants[g]);
        GroupMapImpact.Access Had(long group) => _had.TryGetValue(group, out var known) ? known : _had[group] = Alone(group, start);
        var own = start.Keys.ToDictionary(g => g, g => (Had: Had(g), Keeps: Alone(g, after)));
        return applied => _people.Any(p => Takes(p.Person, p.Without, own, Of(p.Person, start.Keys, g => applied[g])));
    }

    private bool Takes(IReadOnlyDictionary<long, PermissionInputs> person, Dictionary<string, GroupMapImpact.Access> without,
        IReadOnlyDictionary<long, (GroupMapImpact.Access Had, GroupMapImpact.Access Keeps)> own, GroupMapImpact.Access now)
    {
        var mine = own.Where(g => person[family[0].Id].GroupIds.Contains(g.Key)).ToList();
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
