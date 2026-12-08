using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.ReportService;

/// <summary>報表可用的彙總欄位（txh）：來源是本模組明細的彙總（<c>relation: detail</c> 的參照欄位指回本模組）。</summary>
public static class ReportRollups
{
    /// <param name="sources">
    /// 同一個請求內共用的「來源欄位 Id → 所在模組」快取：主、子、每個帶出目標各算一次，同一個來源欄位只查一次資料庫。
    /// </param>
    public static async Task<IReadOnlySet<long>> DetailRollupsAsync(IModuleRepository modules, Module module, Dictionary<long, Module?> sources, CancellationToken ct)
    {
        var result = new HashSet<long>();
        foreach (var rollup in module.Blocks.SelectMany(b => b.Fields)
                     .Where(f => f is { Type: FieldType.Rollup, Status: FieldStatus.Active, Config.Rollup: not null }))
        {
            var sourceFieldId = rollup.Config.Rollup!.SourceFieldId;
            if (!sources.TryGetValue(sourceFieldId, out var sourceModule))
                sources[sourceFieldId] = sourceModule = await modules.GetByFieldIdAsync(sourceFieldId, ct);
            var source = sourceModule?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == sourceFieldId);
            if (source is { Config: { Relation: ReferenceRelation.Detail, RefTarget.Key: var key } } && key == module.Key) result.Add(rollup.Id);
        }
        return result;
    }
}
