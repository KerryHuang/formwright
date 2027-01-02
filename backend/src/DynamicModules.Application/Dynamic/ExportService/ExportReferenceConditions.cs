using DynamicModules.Application.Common.Visibility;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Conditions;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.ExportService;

/// <summary>
/// 匯出時拿參照欄位當條件（#635）：目標的範圍和匯出的標題相同（<see cref="References.ReferenceResolver"/>，讀取且列印匯出）。標題會寫「（無權限）」的目標，
/// 對任何運算子都不符合（和報表的條件同一個語意），否則篩選結果與筆數會透露哪幾筆記錄參照了它；
/// 已刪除、或明細追溯的上層鏈已失效的目標標題也帶不出來，範圍不限時一樣不符合。畫面清單照讀取範圍，不經這裡。
/// </summary>
internal static class ExportReferenceConditions
{
    public static async Task<ConditionNode?> LimitAsync(ConditionNode? filter, IModuleRepository modules, IRecordGate gate, CancellationToken ct)
    {
        var targets = new Dictionary<long, ConditionTarget>();
        return filter is null ? null : await WalkAsync(filter);

        async Task<ConditionNode> WalkAsync(ConditionNode node)
        {
            switch (node)
            {
                case ConditionGroup group:
                    var children = new List<ConditionNode>();
                    foreach (var child in group.Children) children.Add(await WalkAsync(child));
                    return group with { Children = children };
                case FieldCondition { Field: { Type: FieldType.Reference, Config.RefTarget: { Kind: ReferenceTarget.ModuleKind } target } field } condition:
                    if (!targets.TryGetValue(field.Id, out var limit))
                        targets[field.Id] = limit = await TargetAsync(target.Key, field.Config.Relation == ReferenceRelation.LineTrace);
                    return condition with { Target = limit };
                default:
                    return node;
            }
        }

        // 範圍不限也要限定：目標可能已刪除，明細的範圍含上層鏈（未刪除、模組相符）。模組讀不到、標題看不到是一筆都沒有。明細追溯的標題含來源表頭，所以上一層的標題也要看得到
        async Task<ConditionTarget> TargetAsync(string moduleKey, bool lineTrace)
        {
            if (await modules.GetByKeyAsync(moduleKey, includeChildren: true, ct) is not { } target) return new ConditionTarget(0, RecordScope.None);
            if (await gate.OpenReferencedAsync(target, lineTrace, forExport: true, ct) is not ModuleView { TitleVisible: true } view
                || lineTrace && view.Parent is not { TitleVisible: true }) return new ConditionTarget(target.Id, RecordScope.None);
            return new ConditionTarget(target.Id, view.Scope);
        }
    }
}
